using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using DroidForge.Core.Models;

namespace DroidForge.Application.Services;

/// <summary>
/// Pure-.NET inspector for Android <c>boot.img</c>, <c>init_boot.img</c>, and <c>vendor_boot.img</c>
/// binary headers (<c>ANDROID!</c> v0–v4 and <c>VNDRBOOT</c>) plus Magisk/KernelSU/APatch marker hints.
/// </summary>
public static class BootImageInspector
{
    private static ReadOnlySpan<byte> AndroidBootMagic => "ANDROID!"u8;
    private static ReadOnlySpan<byte> VendorBootMagic => "VNDRBOOT"u8;

    private static readonly string[] RootPatchMarkers =
    [
        "MAGISK",
        "KERNELSU",
        "APATCH",
        "KSU_HOOK",
    ];

    /// <summary>Inspects an <c>.img</c> file on disk: validates magic header, extracts header version, computes SHA-256, and scans for root-manager markers.</summary>
    public static async Task<BootImageInspection> InspectBootImageAsync(
        string imagePath,
        CancellationToken cancellationToken = default)
    {
        var fi = new FileInfo(imagePath);
        if (!fi.Exists)
        {
            throw new FileNotFoundException("Boot image file not found on disk.", imagePath);
        }

        var headBuffer = new byte[(int)Math.Min(64 * 1024, fi.Length)];
        string sha256;
        await using (var fs = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true))
        {
            if (headBuffer.Length > 0)
            {
                var read = await fs.ReadAsync(headBuffer.AsMemory(0, headBuffer.Length), cancellationToken).ConfigureAwait(false);
                if (read < headBuffer.Length)
                {
                    headBuffer = headBuffer[..read];
                }
            }

            fs.Seek(0, SeekOrigin.Begin);
            sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(fs, cancellationToken).ConfigureAwait(false));
        }

        var notes = new List<string>();
        var formatKind = "Unrecognized Image";
        uint headerVersion = 0;

        if (headBuffer.Length >= 44 && headBuffer.AsSpan(0, 8).SequenceEqual(AndroidBootMagic))
        {
            var rawHeaderVer = BinaryPrimitives.ReadUInt32LittleEndian(headBuffer.AsSpan(40, 4));
            headerVersion = rawHeaderVer <= 10 ? rawHeaderVer : 0;
            formatKind = $"Android Boot/InitBoot (ANDROID! v{headerVersion})";
            notes.Add($"Valid AOSP ANDROID! magic detected (header v{headerVersion}).");
        }
        else if (headBuffer.Length >= 16 && headBuffer.AsSpan(0, 8).SequenceEqual(VendorBootMagic))
        {
            headerVersion = BinaryPrimitives.ReadUInt32LittleEndian(headBuffer.AsSpan(8, 4));
            formatKind = $"Android Vendor Boot (VNDRBOOT v{headerVersion})";
            notes.Add($"Valid AOSP VNDRBOOT magic detected (header v{headerVersion}).");
        }
        else
        {
            notes.Add("WARNING: File does not start with ANDROID! or VNDRBOOT magic header. Confirm image integrity before flashing.");
        }

        var tailBuffer = await ReadTailChunkAsync(imagePath, fi.Length, 128 * 1024, cancellationToken).ConfigureAwait(false);
        var detectedMarker = DetectRootPatchMarker(fi.Name, headBuffer, tailBuffer);
        var looksPatched = detectedMarker is not null;
        if (looksPatched)
        {
            notes.Add($"Patched marker hint detected ({detectedMarker}).");
        }

        var targetPartition = InferTargetPartitionName(fi.Name);
        return new BootImageInspection(
            FilePath: imagePath,
            FileName: fi.Name,
            SizeBytes: fi.Length,
            Sha256: sha256,
            FormatKind: formatKind,
            HeaderVersion: headerVersion,
            LooksPatchedByRootManager: looksPatched,
            PatchMarker: detectedMarker,
            TargetPartitionName: targetPartition,
            Notes: notes);
    }

    /// <summary>Determines the recommended partition (<c>init_boot</c> vs <c>boot</c>) and safe flash syntax for a device.</summary>
    public static BootPatchGuidance RecommendPartitionTarget(
        int? sdkInt,
        string? manufacturer,
        bool? supportsAbSlots,
        string? activeSlotSuffix,
        bool isDynamicPartitions)
    {
        var isSamsung = !string.IsNullOrWhiteSpace(manufacturer)
            && manufacturer.Contains("samsung", StringComparison.OrdinalIgnoreCase);
        var ab = supportsAbSlots == true;
        var normalizedSlot = !string.IsNullOrWhiteSpace(activeSlotSuffix) ? activeSlotSuffix.Trim() : string.Empty;

        // Modern GKI Android 13+ (API 33+) devices with dynamic partitions typically place ramdisk in init_boot.
        var recommended = (sdkInt >= 33 && !isSamsung) || (sdkInt >= 33 && isSamsung && ab)
            ? "init_boot"
            : sdkInt >= 33 && isSamsung
                ? "init_boot (or boot if present in AP)"
                : "boot";

        var fastbootTarget = recommended.StartsWith("init_boot", StringComparison.Ordinal) ? "init_boot" : "boot";
        var summary = isSamsung
            ? $"Samsung device detected (API {sdkInt?.ToString() ?? "?"}): extract '{fastbootTarget}.img' (or 'boot.img') from stock AP_*.tar.md5, patch via Magisk/KernelSU on phone, wrap as AP_PATCHED.tar.md5, and validate in Firmware Center -> Samsung Odin."
            : $"Target '{fastbootTarget}'{(ab ? $" (A/B active slot '{(string.IsNullOrEmpty(normalizedSlot) ? "_a/_b" : normalizedSlot)}')" : string.Empty)}: after patching on phone, pull patched .img and import into Firmware Center -> Fastboot ('fastboot flash {fastbootTarget}{normalizedSlot} <patched.img>').";

        return new BootPatchGuidance(
            RecommendedPartition: recommended,
            SupportsAbSlots: ab,
            ActiveSlotSuffix: string.IsNullOrEmpty(normalizedSlot) ? null : normalizedSlot,
            IsDynamicPartitions: isDynamicPartitions,
            IsSamsungDevice: isSamsung,
            ApiLevel: sdkInt,
            FlashGuidanceSummary: summary);
    }

    public static string InferTargetPartitionName(string fileName)
    {
        var lower = fileName.ToLowerInvariant();
        if (lower.Contains("vendor_boot", StringComparison.Ordinal)) return "vendor_boot";
        if (lower.Contains("init_boot", StringComparison.Ordinal)) return "init_boot";
        if (lower.Contains("recovery", StringComparison.Ordinal)) return "recovery";
        return "boot";
    }

    private static async Task<byte[]> ReadTailChunkAsync(string path, long fileLen, int maxBytes, CancellationToken ct)
    {
        if (fileLen <= 0) return [];
        var len = (int)Math.Min(maxBytes, fileLen);
        var buf = new byte[len];
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
        fs.Seek(fileLen - len, SeekOrigin.Begin);
        var offset = 0;
        while (offset < len)
        {
            var r = await fs.ReadAsync(buf.AsMemory(offset, len - offset), ct).ConfigureAwait(false);
            if (r == 0) break;
            offset += r;
        }

        return offset == len ? buf : buf[..offset];
    }

    private static string? DetectRootPatchMarker(string fileName, ReadOnlySpan<byte> head, ReadOnlySpan<byte> tail)
    {
        if (fileName.Contains("magisk_patched", StringComparison.OrdinalIgnoreCase)) return "magisk_patched filename";
        if (fileName.Contains("kernelsu_patched", StringComparison.OrdinalIgnoreCase)) return "kernelsu_patched filename";
        if (fileName.Contains("apatch_patched", StringComparison.OrdinalIgnoreCase)) return "apatch_patched filename";

        foreach (var marker in RootPatchMarkers)
        {
            var ascii = Encoding.ASCII.GetBytes(marker);
            if (head.IndexOf(ascii) >= 0 || tail.IndexOf(ascii) >= 0)
            {
                return marker;
            }
        }

        return null;
    }
}
