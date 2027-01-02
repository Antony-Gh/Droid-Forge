using System.Globalization;
using System.Text.RegularExpressions;
using DroidForge.Core.Models;

namespace DroidForge.Application.Services;

/// <summary>
/// Pure-.NET parser and advisory helper for Samsung Odin bootloader <c>SW REV</c> anti-rollback
/// revision bits, <c>heimdall print-pit</c> partition tables, and OS-specific Heimdall/WinUSB readiness.
/// </summary>
public static partial class SamsungFirmwareSafetyParser
{
    // Matches official Samsung AP/BL/CP/CSC build IDs (e.g. S928BXXU3AXE1, G998BXXSAHVK1, CSC multi-CSC S928BOXM3AXE1, US carrier S928UOYN4BXK2)
    [GeneratedRegex(@"(?:^|[_\-\s/\\])(?=[A-Z0-9]{4,}(?:[A-Z]{2}[US]|O[A-Z]{2}|VF[A-Z])[0-9A-Z])[A-Z0-9]{4,}?(?:[A-Z]{2}[US]|O[A-Z]{2}|VF[A-Z])([0-9A-Z])(?:[A-Z0-9]{2,4})?(?=$|[_\-\.\s])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SwRevBuildRegex();

    // Matches either explicit SM-<MODEL> (with optional /DS) or Samsung build prefix (e.g. S928B in S928BXXU3AXE1 / S928BOXM3AXE1)
    [GeneratedRegex(@"(?:^|[_\-\s/\\])(?:SM-([A-Z0-9]{4,10})(?:/[A-Z0-9]+)?|([A-Z][0-9]{3}[A-Z0-9]{1,3})(?:[A-Z]{2}[US]|O[A-Z]{2}|VF[A-Z])[0-9A-Z](?:[A-Z0-9]{2,4})?)(?=$|[_\-\.\s/\\])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OdinFilenameModelRegex();

    [GeneratedRegex(@"^Partition\s+Name:\s*(.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PitNameRegex();

    [GeneratedRegex(@"^Identifier:\s*(-?\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PitIdRegex();

    [GeneratedRegex(@"^Flash\s+Filename:\s*(.*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PitFlashFileRegex();

    [GeneratedRegex(@"^Partition\s+Block\s+Count:\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PitBlockCountRegex();

    /// <summary>
    /// Extracts the Samsung <c>SW REV</c> bootloader revision bit (<c>0..9</c> or <c>A..Z</c> -> <c>10..35</c>)
    /// from a bootloader build string (e.g. <c>S928BXXU3AXE1</c> -> <c>3</c>, <c>G998BXXSAHVK1</c> -> <c>10</c>).
    /// </summary>
    public static bool TryParseSwRevBinaryBit(string? buildOrFilename, out int binaryBit)
    {
        binaryBit = 0;
        if (string.IsNullOrWhiteSpace(buildOrFilename))
        {
            return false;
        }

        var match = SwRevBuildRegex().Match(buildOrFilename.Trim());
        if (!match.Success || match.Groups[1].Value.Length != 1)
        {
            return false;
        }

        var ch = char.ToUpperInvariant(match.Groups[1].Value[0]);
        if (ch is >= '0' and <= '9')
        {
            binaryBit = ch - '0';
            return true;
        }

        if (ch is >= 'A' and <= 'Z')
        {
            binaryBit = 10 + (ch - 'A');
            return true;
        }

        return false;
    }

    /// <summary>
    /// Extracts a normalized Samsung hardware model code (e.g. <c>S928B</c> from <c>SM-S928B</c>,
    /// <c>AP_S928BXXU4BXK2_...</c>, or <c>CSC_OXM_S928BOXM3AXE1_...</c>) for cross-device mismatch validation.
    /// </summary>
    public static bool TryExtractModelCode(string? rawText, out string normalizedModel)
    {
        normalizedModel = string.Empty;
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return false;
        }

        var match = OdinFilenameModelRegex().Match(rawText.Trim());
        if (!match.Success)
        {
            return false;
        }

        var extracted = !string.IsNullOrWhiteSpace(match.Groups[1].Value)
            ? match.Groups[1].Value
            : match.Groups[2].Value;
        if (string.IsNullOrWhiteSpace(extracted))
        {
            return false;
        }

        normalizedModel = extracted.Trim().ToUpperInvariant();
        return true;
    }

    /// <summary>
    /// Checks whether a Samsung Odin archive filename is compatible with an authoritative device model
    /// (e.g. <c>SM-S928B</c>), blocking cross-device mismatches even when <c>SM-</c> is omitted.
    /// Returns <see langword="false"/> if the filename embeds a different Samsung model code.
    /// </summary>
    public static bool IsFilenameCompatibleWithModel(string? archivePathOrName, string? deviceModel, out string? detectedArchiveModel)
    {
        detectedArchiveModel = null;
        if (string.IsNullOrWhiteSpace(deviceModel) || string.IsNullOrWhiteSpace(archivePathOrName))
        {
            return true;
        }

        var cleanDevice = deviceModel.Trim();
        var slashIdx = cleanDevice.IndexOf('/');
        if (slashIdx > 0)
        {
            cleanDevice = cleanDevice[..slashIdx];
        }

        var bareDevice = cleanDevice.StartsWith("SM-", StringComparison.OrdinalIgnoreCase)
            ? cleanDevice[3..]
            : cleanDevice;

        var fname = Path.GetFileName(archivePathOrName.Trim());
        if (!TryExtractModelCode(fname, out var parsedModel))
        {
            // Fallback: explicit raw device substring without SM-/build pattern
            return !fname.Contains("SM-", StringComparison.OrdinalIgnoreCase)
                || fname.Contains(cleanDevice, StringComparison.OrdinalIgnoreCase);
        }

        detectedArchiveModel = parsedModel;
        return string.Equals(parsedModel, bareDevice, StringComparison.OrdinalIgnoreCase)
            || fname.Contains(cleanDevice, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Formats an integer Samsung SW REV binary bit back to Samsung's canonical single character (<c>0..9</c>, <c>A..Z</c>).</summary>
    public static string FormatSwRevChar(int binaryBit) => binaryBit switch
    {
        >= 0 and <= 9 => binaryBit.ToString(CultureInfo.InvariantCulture),
        >= 10 and <= 35 => ((char)('A' + (binaryBit - 10))).ToString(),
        _ => binaryBit.ToString(CultureInfo.InvariantCulture),
    };

    /// <summary>Parses structured <c>heimdall print-pit</c> output blocks into typed partition entries.</summary>
    public static IReadOnlyList<SamsungPitPartitionEntry> ParsePitEntries(string? rawPitOutput)
    {
        if (string.IsNullOrWhiteSpace(rawPitOutput))
        {
            return [];
        }

        var entries = new List<SamsungPitPartitionEntry>();
        string? name = null;
        int? id = null;
        string? flashFile = null;
        long? blockCount = null;

        void FlushCurrent()
        {
            if (!string.IsNullOrWhiteSpace(name))
            {
                entries.Add(new SamsungPitPartitionEntry(
                    PartitionName: name.Trim(),
                    Identifier: id,
                    FlashFileName: string.IsNullOrWhiteSpace(flashFile) ? null : flashFile.Trim(),
                    BlockSizeOrCount: blockCount));
            }

            name = null;
            id = null;
            flashFile = null;
            blockCount = null;
        }

        using var reader = new StringReader(rawPitOutput);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("--- Entry", StringComparison.OrdinalIgnoreCase))
            {
                FlushCurrent();
                continue;
            }

            var idMatch = PitIdRegex().Match(trimmed);
            if (idMatch.Success && int.TryParse(idMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedId))
            {
                id = parsedId;
                continue;
            }

            var blkMatch = PitBlockCountRegex().Match(trimmed);
            if (blkMatch.Success && long.TryParse(blkMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedBlk))
            {
                blockCount = parsedBlk;
                continue;
            }

            var nameMatch = PitNameRegex().Match(trimmed);
            if (nameMatch.Success)
            {
                name = nameMatch.Groups[1].Value;
                continue;
            }

            var fileMatch = PitFlashFileRegex().Match(trimmed);
            if (fileMatch.Success)
            {
                flashFile = fileMatch.Groups[1].Value;
            }
        }

        FlushCurrent();
        return entries;
    }

    /// <summary>Produces actionable cross-platform setup guidance for Heimdall and Samsung Download Mode USB drivers.</summary>
    public static string BuildReadinessGuidance(
        bool isWindows,
        bool isMacOs,
        bool isLinux,
        bool heimdallAvailable,
        bool downloadDeviceDetected,
        string? usbVidPid = null)
    {
        if (heimdallAvailable && downloadDeviceDetected)
        {
            return "Heimdall and Samsung Download Mode USB interface are ready. Click 'Print PIT' to cross-check live partitions before flashing.";
        }

        if (isWindows)
        {
            if (!heimdallAvailable)
            {
                return "Windows Setup: Place heimdall.exe in tools/ or configure its path in Settings. In Download Mode (VID_04E8), use Zadig -> Options -> List All Devices -> replace SAMSUNG Mobile USB driver with WinUSB.";
            }

            return !string.IsNullOrWhiteSpace(usbVidPid)
                ? $"Samsung USB device ({usbVidPid}) seen, but Heimdall cannot open it yet. On Windows, run Zadig and replace the Download Mode USB interface driver with WinUSB, then re-detect."
                : "Windows Hint: Boot phone into Download Mode (VID_04E8), bind the WinUSB driver via Zadig if not recognized, and click 'Detect Download Mode'.";
        }

        if (isMacOs)
        {
            return heimdallAvailable
                ? "macOS Hint: Connect phone in Download Mode over direct USB-C/USB-A, allow USB accessory access if prompted, and click 'Detect Download Mode'."
                : "macOS Setup: Native Loke USB uses libusb-1.0 ('brew install libusb'), or install Heimdall ('brew install heimdall') and configure it in Settings.";
        }

        if (isLinux)
        {
            return heimdallAvailable
                ? "Linux Hint: Ensure udev rule SUBSYSTEM==\"usb\", ATTR{idVendor}==\"04e8\", MODE=\"0666\" is active, connect Download Mode, and click 'Detect Download Mode'."
                : "Linux Setup: Native Loke USB uses libusb-1.0 ('libusb-1.0-0' package) or install 'heimdall-flash', plus udev rule SUBSYSTEM==\"usb\", ATTR{idVendor}==\"04e8\", MODE=\"0666\".";
        }

        return heimdallAvailable
            ? "Connect Samsung device in Download Mode and click 'Detect Download Mode'."
            : "Install Heimdall CLI or configure its executable path in Settings.";
    }
}
