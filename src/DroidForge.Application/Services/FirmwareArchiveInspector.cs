using System.IO.Compression;
using System.Security.Cryptography;
using DroidForge.Core.Models;

namespace DroidForge.Application.Services;

/// <summary>
/// Pure-.NET local firmware archive inspector and streaming SHA-256 verifier.
/// Inspects <c>android-info.txt</c>, <c>META-INF/com/android/metadata</c>, <c>payload.bin</c>,
/// and <c>.img</c> partition entries without executing any embedded scripts.
/// </summary>
public static class FirmwareArchiveInspector
{
    private static readonly HashSet<string> AllowlistedPartitions = new(StringComparer.OrdinalIgnoreCase)
    {
        "boot", "init_boot", "vendor_boot", "dtbo", "recovery", "vbmeta", "super", "system", "vendor", "product"
    };

    public static async Task<FirmwareArchiveInspection> InspectAsync(string archivePath, CancellationToken cancellationToken = default)
    {
        var fi = new FileInfo(archivePath);
        if (!fi.Exists)
        {
            throw new FileNotFoundException("Firmware archive not found on disk.", archivePath);
        }

        string sha256;
        await using (var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true))
        {
            sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(fs, cancellationToken).ConfigureAwait(false));
        }

        var notes = new List<string>();
        var partitions = new List<FirmwarePartitionEntry>();
        string? detectedBoard = null;
        string? detectedBuild = null;
        string? detectedPatch = null;
        string? requiredBootloader = null;
        var hasAndroidInfo = false;
        var hasPayloadBin = false;

        if (archivePath.EndsWith(".img", StringComparison.OrdinalIgnoreCase))
        {
            var partName = Path.GetFileNameWithoutExtension(archivePath).ToLowerInvariant();
            var allowed = AllowlistedPartitions.Contains(partName);
            partitions.Add(new FirmwarePartitionEntry(fi.Name, partName, fi.Length, allowed));
            notes.Add(allowed
                ? $"Single allowlisted partition image detected ({partName})."
                : $"Partition image '{partName}' is outside the safe flash allowlist.");

            return new FirmwareArchiveInspection(
                ArchivePath: archivePath,
                Kind: FirmwareArchiveKind.SinglePartitionImage,
                SizeBytes: fi.Length,
                ComputedSha256: sha256,
                DetectedBoard: null,
                DetectedBuild: null,
                DetectedSecurityPatch: null,
                RequiredBootloaderVersion: null,
                HasAndroidInfo: false,
                HasPayloadBin: false,
                Partitions: partitions,
                Notes: notes);
        }

        if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            using var zip = ZipFile.OpenRead(archivePath);
            foreach (var entry in zip.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = entry.FullName.Replace('\\', '/');

                if (name.Equals("android-info.txt", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith("/android-info.txt", StringComparison.OrdinalIgnoreCase))
                {
                    hasAndroidInfo = true;
                    using var sr = new StreamReader(entry.Open());
                    var content = await sr.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
                    ParseAndroidInfo(content, ref detectedBoard, ref requiredBootloader);
                }
                else if (name.Equals("META-INF/com/android/metadata", StringComparison.OrdinalIgnoreCase))
                {
                    using var sr = new StreamReader(entry.Open());
                    var content = await sr.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
                    ParseOtaMetadata(content, ref detectedBoard, ref detectedBuild, ref detectedPatch);
                }
                else if (name.Equals("payload.bin", StringComparison.OrdinalIgnoreCase))
                {
                    hasPayloadBin = true;
                }
                else if (name.EndsWith(".img", StringComparison.OrdinalIgnoreCase))
                {
                    var imgFile = Path.GetFileName(name);
                    var partName = Path.GetFileNameWithoutExtension(imgFile).ToLowerInvariant();
                    partitions.Add(new FirmwarePartitionEntry(
                        name,
                        partName,
                        entry.Length,
                        AllowlistedPartitions.Contains(partName)));
                }
            }

            var kind = hasPayloadBin
                ? FirmwareArchiveKind.OtaPayloadZip
                : (hasAndroidInfo || partitions.Count > 0)
                    ? FirmwareArchiveKind.FastbootUpdateZip
                    : FirmwareArchiveKind.Unknown;

            if (hasPayloadBin) notes.Add("Detected A/B OTA payload.bin package (suitable for authorized ADB Sideload in Recovery Center).");
            if (hasAndroidInfo) notes.Add("Detected Fastboot android-info.txt board/bootloader constraints.");
            if (partitions.Count > 0) notes.Add($"Found {partitions.Count} partition image(s) inside archive.");
            if (kind == FirmwareArchiveKind.Unknown) notes.Add("Archive does not contain android-info.txt, payload.bin, or partition .img files.");

            return new FirmwareArchiveInspection(
                ArchivePath: archivePath,
                Kind: kind,
                SizeBytes: fi.Length,
                ComputedSha256: sha256,
                DetectedBoard: detectedBoard,
                DetectedBuild: detectedBuild,
                DetectedSecurityPatch: detectedPatch,
                RequiredBootloaderVersion: requiredBootloader,
                HasAndroidInfo: hasAndroidInfo,
                HasPayloadBin: hasPayloadBin,
                Partitions: partitions,
                Notes: notes);
        }

        notes.Add("Unsupported archive extension. Expected .zip or .img.");
        return new FirmwareArchiveInspection(
            archivePath, FirmwareArchiveKind.Unknown, fi.Length, sha256,
            null, null, null, null, false, false, [], notes);
    }

    private static void ParseAndroidInfo(string content, ref string? board, ref string? bootloader)
    {
        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("require board=", StringComparison.OrdinalIgnoreCase))
            {
                board ??= line["require board=".Length..].Trim();
            }
            else if (line.StartsWith("require product=", StringComparison.OrdinalIgnoreCase))
            {
                board ??= line["require product=".Length..].Trim();
            }
            else if (line.StartsWith("require version-bootloader=", StringComparison.OrdinalIgnoreCase))
            {
                bootloader ??= line["require version-bootloader=".Length..].Trim();
            }
        }
    }

    private static void ParseOtaMetadata(string content, ref string? board, ref string? build, ref string? patch)
    {
        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.Trim();
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim();
            var val = line[(eq + 1)..].Trim();

            if (key.Equals("pre-device", StringComparison.OrdinalIgnoreCase)) board ??= val;
            else if (key.Equals("post-build", StringComparison.OrdinalIgnoreCase)) build ??= val;
            else if (key.Equals("post-security-patch-level", StringComparison.OrdinalIgnoreCase)) patch ??= val;
        }
    }
}
