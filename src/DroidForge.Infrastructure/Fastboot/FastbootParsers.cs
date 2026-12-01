using System.Globalization;
using System.Text.RegularExpressions;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using DroidForge.Core.Results;

namespace DroidForge.Infrastructure.Fastboot;

/// <summary>
/// Pure, deterministic parsers for official <c>fastboot</c> outputs.
/// Handles empty <c>fastboot devices -l</c> output (standard when zero devices are in bootloader)
/// and <c>stderr</c>-emitted <c>(bootloader) key: value</c> lines from <c>fastboot getvar</c>.
/// </summary>
public static partial class FastbootParsers
{
    public static Result<IReadOnlyList<FastbootDeviceEntry>> ParseDeviceList(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return Result<IReadOnlyList<FastbootDeviceEntry>>.Success([]);
        }

        var entries = new List<FastbootDeviceEntry>();
        foreach (var rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var parsed = ParseDeviceLine(line);
            if (parsed is not null)
            {
                entries.Add(parsed);
            }
        }

        return Result<IReadOnlyList<FastbootDeviceEntry>>.Success(entries);
    }

    public static IReadOnlyList<DeviceProperty> ParseGetVarAll(string? combinedOutput)
    {
        if (string.IsNullOrWhiteSpace(combinedOutput))
        {
            return [];
        }

        var list = new List<DeviceProperty>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawLine in combinedOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (rawLine.StartsWith("Finished.", StringComparison.OrdinalIgnoreCase)
                || rawLine.StartsWith("all:", StringComparison.OrdinalIgnoreCase)
                || rawLine.Contains("FAILED (", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var text = rawLine;
            if (text.StartsWith("(bootloader)", StringComparison.OrdinalIgnoreCase))
            {
                text = text["(bootloader)".Length..].Trim();
            }

            var colon = text.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            var key = text[..colon].Trim();
            var val = text[(colon + 1)..].Trim();
            if (key.Length > 0 && seen.Add(key))
            {
                list.Add(new DeviceProperty(key, val));
            }
        }

        return list;
    }

    public static string? ParseSingleGetVar(string? combinedOutput, string variableName)
    {
        if (string.IsNullOrWhiteSpace(combinedOutput) || string.IsNullOrWhiteSpace(variableName))
        {
            return null;
        }

        foreach (var rawLine in combinedOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (rawLine.StartsWith("Finished.", StringComparison.OrdinalIgnoreCase)
                || rawLine.Contains("FAILED (", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var text = rawLine.StartsWith("(bootloader)", StringComparison.OrdinalIgnoreCase)
                ? rawLine["(bootloader)".Length..].Trim()
                : rawLine;

            var prefix = variableName + ":";
            if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var value = text[prefix.Length..].Trim();
                return value.Length == 0 ? null : value;
            }
        }

        return null;
    }

    public static FastbootDeviceInfo MapBootloaderInfo(
        IReadOnlyList<DeviceProperty> variables,
        DateTimeOffset retrievedAt)
    {
        ArgumentNullException.ThrowIfNull(variables);

        var lookup = new Dictionary<string, string>(variables.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var item in variables)
        {
            lookup[item.Key] = item.Value;
        }

        var lockState = ParseYesNo(Pick(lookup, "unlocked")) switch
        {
            true => BootloaderLockState.Unlocked,
            false => BootloaderLockState.Locked,
            null => BootloaderLockState.Unknown,
        };

        int? slotCount = null;
        if (int.TryParse(Pick(lookup, "slot-count"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedSlots)
            && parsedSlots > 0)
        {
            slotCount = parsedSlots;
        }

        var slotRaw = Pick(lookup, "current-slot")?.TrimStart('_');

        return new FastbootDeviceInfo
        {
            Product = Pick(lookup, "product"),
            Variant = Pick(lookup, "variant", "sku"),
            BootloaderVersion = Pick(lookup, "version-bootloader"),
            BasebandVersion = Pick(lookup, "version-baseband"),
            HardwareRevision = Pick(lookup, "hw-revision"),
            LockState = lockState,
            SecureBoot = ParseYesNo(Pick(lookup, "secure")),
            CurrentSlot = string.IsNullOrWhiteSpace(slotRaw) ? null : slotRaw,
            SlotCount = slotCount,
            IsUserspaceFastbootd = ParseYesNo(Pick(lookup, "is-userspace")),
            ReportedSerial = Pick(lookup, "serialno"),
            Variables = variables,
            RetrievedAt = retrievedAt,
        };
    }

    private static FastbootDeviceEntry? ParseDeviceLine(string line)
    {
        var attrs = new Dictionary<string, string>(StringComparer.Ordinal);

        if (line.StartsWith("no permissions", StringComparison.OrdinalIgnoreCase))
        {
            ExtractAttributes(line, attrs);
            var fallbackSerial = attrs.TryGetValue("usb", out var usb) ? $"fastboot-{usb}" : "fastboot-no-permissions";
            return new FastbootDeviceEntry
            {
                Serial = fallbackSerial,
                RawMode = "no permissions",
                Status = DeviceStatus.NoPermissions,
                Mode = DeviceMode.Bootloader,
                Attributes = attrs,
            };
        }

        var match = DeviceLinePattern().Match(line);
        if (!match.Success)
        {
            return null;
        }

        var serial = match.Groups[1].Value.Trim();
        var rest = match.Groups[2].Value.Trim();
        ExtractAttributes(rest, attrs);

        var modeToken = rest.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "fastboot";
        if (serial.All(c => c == '?') || rest.Contains("no permissions", StringComparison.OrdinalIgnoreCase))
        {
            var safeSerial = serial.All(c => c == '?')
                ? (attrs.TryGetValue("usb", out var usb) ? $"fastboot-{usb}" : "fastboot-unidentified")
                : serial;
            return new FastbootDeviceEntry
            {
                Serial = safeSerial,
                RawMode = rest,
                Status = DeviceStatus.NoPermissions,
                Mode = DeviceMode.Bootloader,
                Attributes = attrs,
            };
        }

        var mode = string.Equals(modeToken, "fastbootd", StringComparison.OrdinalIgnoreCase)
            ? DeviceMode.Fastbootd
            : DeviceMode.Bootloader;

        return new FastbootDeviceEntry
        {
            Serial = serial,
            RawMode = modeToken,
            Status = DeviceStatus.Online,
            Mode = mode,
            Attributes = attrs,
        };
    }

    private static void ExtractAttributes(string text, Dictionary<string, string> target)
    {
        foreach (var token in text.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.StartsWith('[') || token.Contains("//", StringComparison.Ordinal))
            {
                continue;
            }

            var colon = token.IndexOf(':');
            if (colon > 0 && colon < token.Length - 1)
            {
                target[token[..colon]] = token[(colon + 1)..];
            }
        }
    }

    private static string? Pick(Dictionary<string, string> lookup, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (lookup.TryGetValue(key, out var raw)
                && !string.IsNullOrWhiteSpace(raw)
                && !string.Equals(raw.Trim(), "unknown", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(raw.Trim(), "n/a", StringComparison.OrdinalIgnoreCase))
            {
                return raw.Trim();
            }
        }

        return null;
    }

    private static bool? ParseYesNo(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "yes" or "true" or "1" => true,
            "no" or "false" or "0" => false,
            _ => null,
        };
    }

    [GeneratedRegex(@"^(\S+)\s+(.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex DeviceLinePattern();
}
