using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using DroidForge.Core.Results;

namespace DroidForge.Infrastructure.Adb;

/// <summary>
/// Pure, deterministic parsers for official ADB and Fastboot command outputs.
/// Never fabricates missing fields and treats unexpected formats conservatively.
/// </summary>
public static partial class AdbParsers
{
    public static (string Version, string? ProtocolVersion)? ParseAdbVersion(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        string? protocol = null;
        string? release = null;

        foreach (var rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var protoMatch = AdbProtocolLinePattern().Match(rawLine);
            if (protoMatch.Success)
            {
                protocol = protoMatch.Groups[1].Value;
                continue;
            }

            var verMatch = AdbReleaseLinePattern().Match(rawLine);
            if (verMatch.Success)
            {
                release = verMatch.Groups[1].Value;
            }
        }

        if (protocol is null && release is null)
        {
            return null;
        }

        return (release ?? protocol!, protocol);
    }

    public static string? ParseFastbootVersion(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        foreach (var rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var match = FastbootVersionPattern().Match(rawLine);
            if (match.Success)
            {
                return match.Groups[1].Value;
            }
        }

        return null;
    }

    public static string? ParseScrcpyVersion(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        foreach (var rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var match = ScrcpyVersionPattern().Match(rawLine);
            if (match.Success)
            {
                return match.Groups[1].Value;
            }
        }

        return null;
    }

    public static string? ParseHeimdallVersion(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        foreach (var rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var match = HeimdallVersionPattern().Match(rawLine);
            if (match.Success)
            {
                return match.Groups[1].Value;
            }
        }

        return null;
    }

    public static Result<IReadOnlyList<DeviceListEntry>> ParseDeviceList(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return Result<IReadOnlyList<DeviceListEntry>>.Failure(
                ErrorCode.MalformedOutput,
                "ADB returned empty output when enumerating devices.");
        }

        var lines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var sawHeader = false;
        var entries = new List<DeviceListEntry>();

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('*'))
            {
                continue;
            }

            if (line.StartsWith("List of devices attached", StringComparison.OrdinalIgnoreCase))
            {
                sawHeader = true;
                continue;
            }

            if (!sawHeader)
            {
                continue;
            }

            var parsed = ParseDeviceLine(line);
            if (parsed is not null)
            {
                entries.Add(parsed);
            }
        }

        if (!sawHeader)
        {
            return Result<IReadOnlyList<DeviceListEntry>>.Failure(
                ErrorCode.MalformedOutput,
                "ADB output did not contain the expected 'List of devices attached' header.",
                output.Length > 512 ? output[..512] : output);
        }

        return Result<IReadOnlyList<DeviceListEntry>>.Success(entries);
    }

    /// <summary>
    /// Parses a raw payload pushed by the ADB daemon over <c>host:track-devices-l</c>.
    /// Unlike <c>adb devices -l</c>, daemon tracking omits the header line and sends an empty string when zero devices remain.
    /// </summary>
    public static Result<IReadOnlyList<DeviceListEntry>> ParseTrackDevicesPayload(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return Result<IReadOnlyList<DeviceListEntry>>.Success([]);
        }

        var entries = new List<DeviceListEntry>();
        foreach (var rawLine in payload.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('*') || line.StartsWith("List of devices attached", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var parsed = ParseDeviceLine(line);
            if (parsed is not null)
            {
                entries.Add(parsed);
            }
        }

        return Result<IReadOnlyList<DeviceListEntry>>.Success(entries);
    }

    public static string? ParseTopResumedActivity(string? dumpsysOutput)
    {
        if (string.IsNullOrWhiteSpace(dumpsysOutput))
        {
            return null;
        }

        foreach (var rawLine in dumpsysOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (rawLine.Contains("topResumedActivity", StringComparison.OrdinalIgnoreCase)
                || rawLine.Contains("mResumedActivity", StringComparison.OrdinalIgnoreCase)
                || rawLine.Contains("mFocusedApp", StringComparison.OrdinalIgnoreCase)
                || rawLine.Contains("mCurrentFocus", StringComparison.OrdinalIgnoreCase))
            {
                return rawLine;
            }
        }

        return null;
    }

    public static string? ParseDisplayGeometry(string? wmSizeOutput, string? wmDensityOutput)
    {
        var sizePart = ExtractWmSummary(wmSizeOutput);
        var densityPart = ExtractWmSummary(wmDensityOutput);
        return (sizePart, densityPart) switch
        {
            (not null, not null) => $"{sizePart} @ {densityPart} dpi",
            (not null, null) => sizePart,
            (null, not null) => $"{densityPart} dpi",
            _ => null,
        };
    }

    private static string? ExtractWmSummary(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        string? physical = null;
        string? over = null;
        foreach (var line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var colonIdx = line.IndexOf(':');
            if (colonIdx < 0 || colonIdx + 1 >= line.Length)
            {
                continue;
            }

            var val = line[(colonIdx + 1)..].Trim();
            if (line.StartsWith("Override", StringComparison.OrdinalIgnoreCase))
            {
                over = $"{val} (override)";
            }
            else if (line.StartsWith("Physical", StringComparison.OrdinalIgnoreCase))
            {
                physical = val;
            }
        }

        return over ?? physical;
    }

    public static IReadOnlyList<DeviceProperty> ParseProperties(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return [];
        }

        var results = new List<DeviceProperty>();
        var matches = GetPropPattern().Matches(output);
        foreach (Match match in matches)
        {
            var key = match.Groups[1].Value.Trim();
            var val = match.Groups[2].Value.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
            if (key.Length > 0)
            {
                results.Add(new DeviceProperty(key, val));
            }
        }

        return results;
    }

    public static Result<BatteryInfo> ParseBattery(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return Result<BatteryInfo>.Failure(ErrorCode.MalformedOutput, "Battery output was empty.");
        }

        int? level = null;
        int? scale = null;
        var chargingStatus = BatteryChargingStatus.Unknown;
        bool? ac = null;
        bool? usb = null;
        bool? wireless = null;
        double? tempCelsius = null;
        int? voltageMv = null;
        string? technology = null;
        var recognizedAny = false;

        foreach (var rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var colonIdx = rawLine.IndexOf(':');
            if (colonIdx <= 0)
            {
                continue;
            }

            var key = rawLine[..colonIdx].Trim();
            var val = rawLine[(colonIdx + 1)..].Trim();

            switch (key)
            {
                case "level" when int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var lv):
                    level = lv;
                    recognizedAny = true;
                    break;
                case "scale" when int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sc):
                    scale = sc;
                    recognizedAny = true;
                    break;
                case "status" when int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var st):
                    chargingStatus = st switch
                    {
                        2 => BatteryChargingStatus.Charging,
                        3 => BatteryChargingStatus.Discharging,
                        4 => BatteryChargingStatus.NotCharging,
                        5 => BatteryChargingStatus.Full,
                        _ => BatteryChargingStatus.Unknown,
                    };
                    recognizedAny = true;
                    break;
                case "AC powered" when bool.TryParse(val, out var acVal):
                    ac = acVal;
                    recognizedAny = true;
                    break;
                case "USB powered" when bool.TryParse(val, out var usbVal):
                    usb = usbVal;
                    recognizedAny = true;
                    break;
                case "Wireless powered" when bool.TryParse(val, out var wlVal):
                    wireless = wlVal;
                    recognizedAny = true;
                    break;
                case "temperature" when int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var tenths):
                    tempCelsius = Math.Round(tenths / 10.0, 1);
                    recognizedAny = true;
                    break;
                case "voltage" when int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var mv):
                    voltageMv = mv;
                    recognizedAny = true;
                    break;
                case "technology" when val.Length > 0:
                    technology = val;
                    recognizedAny = true;
                    break;
            }
        }

        if (!recognizedAny)
        {
            return Result<BatteryInfo>.Failure(ErrorCode.MalformedOutput, "Could not parse battery fields from dumpsys output.");
        }

        return Result<BatteryInfo>.Success(new BatteryInfo
        {
            Level = level,
            Scale = scale,
            Status = chargingStatus,
            AcPowered = ac,
            UsbPowered = usb,
            WirelessPowered = wireless,
            TemperatureCelsius = tempCelsius,
            VoltageMillivolts = voltageMv,
            Technology = technology,
        });
    }

    public static Result<StorageInfo> ParseStorage(string? output, string fallbackMount = "/data")
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return Result<StorageInfo>.Failure(ErrorCode.MalformedOutput, "Storage output was empty.");
        }

        var lines = output
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => !l.StartsWith("Filesystem", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (lines.Length == 0)
        {
            return Result<StorageInfo>.Failure(ErrorCode.MalformedOutput, "Storage output contained no filesystem rows.");
        }

        // Join wrapped lines (when long filesystem path wraps onto a second line).
        var joined = lines.Length >= 2 && !lines[0].Contains(' ', StringComparison.Ordinal)
            ? $"{lines[0]} {lines[1]}"
            : lines[^1];

        var tokens = joined.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 5)
        {
            return Result<StorageInfo>.Failure(ErrorCode.MalformedOutput, "Unexpected df column layout.");
        }

        if (!long.TryParse(tokens[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var totalKb)
            || !long.TryParse(tokens[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var usedKb)
            || !long.TryParse(tokens[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var availKb)
            || totalKb <= 0)
        {
            return Result<StorageInfo>.Failure(ErrorCode.MalformedOutput, "Could not parse numeric storage block counts.");
        }

        var mount = tokens.Length >= 6 ? tokens[^1] : fallbackMount;
        return Result<StorageInfo>.Success(new StorageInfo
        {
            Filesystem = tokens[0],
            MountPoint = mount,
            TotalBytes = totalKb * 1024L,
            UsedBytes = usedKb * 1024L,
            AvailableBytes = availKb * 1024L,
        });
    }

    public static Result<TimeSpan> ParseUptime(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return Result<TimeSpan>.Failure(ErrorCode.MalformedOutput, "Uptime output was empty.");
        }

        var firstToken = output
            .Trim()
            .Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault();

        if (firstToken is null
            || !double.TryParse(firstToken, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            || seconds < 0)
        {
            return Result<TimeSpan>.Failure(ErrorCode.MalformedOutput, "Could not parse /proc/uptime value.");
        }

        return Result<TimeSpan>.Success(TimeSpan.FromSeconds(seconds));
    }

    public static Result<string> ParseMdnsCheck(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return Result<string>.Failure(ErrorCode.MalformedOutput, "ADB mDNS check returned empty output.");
        }

        foreach (var rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (rawLine.StartsWith('*'))
            {
                continue;
            }

            if (rawLine.Contains("mdns daemon version", StringComparison.OrdinalIgnoreCase))
            {
                return Result<string>.Success(rawLine);
            }

            if (rawLine.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase))
            {
                return Result<string>.Failure(ErrorCode.CommandFailed, rawLine);
            }
        }

        return Result<string>.Failure(ErrorCode.MalformedOutput, "Unrecognized adb mdns check output.");
    }

    public static Result<IReadOnlyList<MdnsWirelessService>> ParseMdnsServices(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return Result<IReadOnlyList<MdnsWirelessService>>.Failure(
                ErrorCode.MalformedOutput,
                "ADB mDNS services output was empty.");
        }

        var sawHeader = false;
        var services = new List<MdnsWirelessService>();

        foreach (var rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (rawLine.StartsWith('*'))
            {
                continue;
            }

            if (rawLine.StartsWith("List of discovered mdns services", StringComparison.OrdinalIgnoreCase))
            {
                sawHeader = true;
                continue;
            }

            if (!sawHeader)
            {
                continue;
            }

            var parts = rawLine.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3)
            {
                continue;
            }

            var instance = parts[0];
            var serviceType = parts[1];
            var endpoint = parts[2];
            var kind = serviceType.Contains("_adb-tls-pairing._tcp", StringComparison.OrdinalIgnoreCase)
                ? WirelessServiceKind.TlsPairing
                : serviceType.Contains("_adb-tls-connect._tcp", StringComparison.OrdinalIgnoreCase)
                    ? WirelessServiceKind.TlsConnect
                    : WirelessServiceKind.Unknown;

            services.Add(new MdnsWirelessService
            {
                InstanceName = instance,
                ServiceType = serviceType,
                Kind = kind,
                Endpoint = endpoint,
            });
        }

        if (!sawHeader)
        {
            return Result<IReadOnlyList<MdnsWirelessService>>.Failure(
                ErrorCode.MalformedOutput,
                "ADB mDNS output did not contain 'List of discovered mdns services'.");
        }

        return Result<IReadOnlyList<MdnsWirelessService>>.Success(services);
    }

    public static Result<string> EvaluateWirelessPairOutput(string? combinedOutput)
    {
        var text = (combinedOutput ?? string.Empty).Trim();
        var successIdx = text.IndexOf("Successfully paired to", StringComparison.OrdinalIgnoreCase);
        if (successIdx >= 0)
        {
            var summaryLine = text[successIdx..]
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault()
                ?? "Successfully paired.";
            return Result<string>.Success(summaryLine);
        }

        return Result<string>.Failure(
            ErrorCode.PairingFailed,
            "Wireless Debugging pairing failed. Verify the IP:port and 6-digit pairing code shown on the device.",
            text.Length > 0 ? text : null);
    }

    public static Result<string> EvaluateWirelessConnectOutput(string? combinedOutput)
    {
        var text = (combinedOutput ?? string.Empty).Trim();
        var hasFailureKeyword = text.Contains("failed to", StringComparison.OrdinalIgnoreCase)
            || text.Contains("cannot connect", StringComparison.OrdinalIgnoreCase)
            || text.Contains("unable to connect", StringComparison.OrdinalIgnoreCase)
            || text.Contains("bad port", StringComparison.OrdinalIgnoreCase);

        if (!hasFailureKeyword
            && (text.Contains("connected to ", StringComparison.OrdinalIgnoreCase)
                || text.Contains("already connected to ", StringComparison.OrdinalIgnoreCase)))
        {
            var summaryLine = text
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .LastOrDefault(l => !l.StartsWith('*'))
                ?? "Connected.";
            return Result<string>.Success(summaryLine);
        }

        return Result<string>.Failure(
            ErrorCode.ConnectionRefused,
            string.IsNullOrWhiteSpace(text)
                ? "Wireless ADB connection did not succeed."
                : text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Last(),
            text.Length > 0 ? text : null);
    }

    private static DeviceListEntry? ParseDeviceLine(string line)
    {
        var firstWs = FindFirstWhitespace(line);
        if (firstWs <= 0)
        {
            return null;
        }

        var serial = line[..firstWs].Trim();
        var remainder = line[firstWs..].Trim();
        if (serial.Length == 0 || remainder.Length == 0)
        {
            return null;
        }

        var attributes = new Dictionary<string, string>(StringComparer.Ordinal);

        if (remainder.StartsWith("no permissions", StringComparison.OrdinalIgnoreCase))
        {
            var (message, attrs) = ExtractTrailingAttributes(remainder["no permissions".Length..].Trim());
            foreach (var kv in attrs)
            {
                attributes[kv.Key] = kv.Value;
            }

            return new DeviceListEntry
            {
                Serial = serial,
                RawState = "no permissions",
                Status = DeviceStatus.NoPermissions,
                Mode = DeviceMode.Unknown,
                StateMessage = string.IsNullOrWhiteSpace(message) ? null : message,
                Attributes = attributes,
            };
        }

        var stateEnd = FindFirstWhitespace(remainder);
        var rawState = stateEnd < 0 ? remainder : remainder[..stateEnd];
        var attrPart = stateEnd < 0 ? string.Empty : remainder[stateEnd..].Trim();

        if (attrPart.Length > 0)
        {
            foreach (var token in attrPart.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
            {
                var colon = token.IndexOf(':');
                if (colon > 0 && colon < token.Length - 1)
                {
                    attributes[token[..colon]] = token[(colon + 1)..];
                }
            }
        }

        var (status, mode) = ClassifyState(rawState);
        return new DeviceListEntry
        {
            Serial = serial,
            RawState = rawState,
            Status = status,
            Mode = mode,
            Attributes = attributes,
        };
    }

    private static (string Message, Dictionary<string, string> Attributes) ExtractTrailingAttributes(string text)
    {
        var attrs = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(text))
        {
            return (string.Empty, attrs);
        }

        var tokens = text.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        var msgBuilder = new StringBuilder();

        foreach (var token in tokens)
        {
            // Avoid treating "[http://...]" hint URLs as key:value attributes.
            if (!token.StartsWith('[') && !token.Contains("//", StringComparison.Ordinal))
            {
                var colon = token.IndexOf(':');
                if (colon > 0 && colon < token.Length - 1 && IsAttributeKey(token[..colon]))
                {
                    attrs[token[..colon]] = token[(colon + 1)..];
                    continue;
                }
            }

            if (msgBuilder.Length > 0)
            {
                msgBuilder.Append(' ');
            }

            msgBuilder.Append(token);
        }

        return (msgBuilder.ToString(), attrs);
    }

    private static bool IsAttributeKey(string candidate) =>
        candidate is "usb" or "product" or "model" or "device" or "transport_id" or "devpath";

    private static (DeviceStatus Status, DeviceMode Mode) ClassifyState(string rawState) =>
        rawState.ToLowerInvariant() switch
        {
            "device" => (DeviceStatus.Online, DeviceMode.System),
            "recovery" => (DeviceStatus.Online, DeviceMode.Recovery),
            "sideload" => (DeviceStatus.Online, DeviceMode.Sideload),
            "bootloader" => (DeviceStatus.Online, DeviceMode.Bootloader),
            "rescue" => (DeviceStatus.Online, DeviceMode.Rescue),
            "unauthorized" => (DeviceStatus.Unauthorized, DeviceMode.Unknown),
            "authorizing" => (DeviceStatus.Authorizing, DeviceMode.Unknown),
            "connecting" => (DeviceStatus.Connecting, DeviceMode.Unknown),
            "offline" => (DeviceStatus.Offline, DeviceMode.Unknown),
            _ => (DeviceStatus.Unknown, DeviceMode.Unknown),
        };

    private static int FindFirstWhitespace(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                return i;
            }
        }

        return -1;
    }

    [GeneratedRegex(@"^Android Debug Bridge version\s+([0-9A-Za-z.\-_]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AdbProtocolLinePattern();

    [GeneratedRegex(@"^Version\s+([0-9A-Za-z.\-_]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AdbReleaseLinePattern();

    [GeneratedRegex(@"^fastboot version\s+([0-9A-Za-z.\-_]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FastbootVersionPattern();

    [GeneratedRegex(@"^scrcpy\s+([0-9A-Za-z.\-_]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ScrcpyVersionPattern();

    [GeneratedRegex(@"^(?:Heimdall\s+)?v?([0-9]+\.[0-9]+(?:\.[0-9]+)?[A-Za-z0-9.\-_]*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HeimdallVersionPattern();

    [GeneratedRegex(@"\[([^\[\]\r\n]+)\]:\s*\[((?:[^\[\]]|\r|\n)*?)\]", RegexOptions.CultureInvariant)]
    private static partial Regex GetPropPattern();
}
