using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using DroidForge.Core.Models;

namespace DroidForge.Application.Services;

/// <summary>
/// Pure-.NET local firmware archive inspector and streaming SHA-256 verifier with strict
/// ZIP path-traversal and decompression-bomb safeguards.
/// Inspects <c>android-info.txt</c>, <c>META-INF/com/android/metadata</c>, <c>payload.bin</c>,
/// and <c>.img</c> partition entries without executing any embedded scripts.
/// </summary>
public static class FirmwareArchiveInspector
{
    public const int MaxZipEntries = 20_000;
    public const long MaxTotalUncompressedBytes = 32L * 1024 * 1024 * 1024; // 32 GiB
    public const int MaxMetadataTextBytes = 512 * 1024; // 512 KiB
    public const long BombRatioMinBytes = 10L * 1024 * 1024; // 10 MiB
    public const double MaxSafeCompressionRatio = 100.0;

    private static readonly HashSet<string> AllowlistedPartitions = new(StringComparer.OrdinalIgnoreCase)
    {
        "boot", "init_boot", "vendor_boot", "dtbo", "recovery", "vbmeta", "super", "system", "vendor", "product"
    };

    public static bool IsAllowlistedPartitionName(string? partitionName)
    {
        if (string.IsNullOrWhiteSpace(partitionName))
        {
            return false;
        }

        var trimmed = partitionName.Trim();
        if (AllowlistedPartitions.Contains(trimmed))
        {
            return true;
        }

        if ((trimmed.EndsWith("_a", StringComparison.OrdinalIgnoreCase)
             || trimmed.EndsWith("_b", StringComparison.OrdinalIgnoreCase))
            && trimmed.Length > 2)
        {
            return AllowlistedPartitions.Contains(trimmed[..^2]);
        }

        return false;
    }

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
        var hasUnsafeEntries = false;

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
                Notes: notes,
                HasUnsafeArchiveEntries: !allowed);
        }

        if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            using var zip = ZipFile.OpenRead(archivePath);
            if (zip.Entries.Count > MaxZipEntries)
            {
                hasUnsafeEntries = true;
                notes.Add($"Blocked archive: entry count ({zip.Entries.Count:N0}) exceeds safety limit ({MaxZipEntries:N0}).");
            }
            else
            {
                long totalUncompressed = 0;
                foreach (var entry in zip.Entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var rawName = entry.FullName;

                    if (IsUnsafeZipEntryName(rawName))
                    {
                        hasUnsafeEntries = true;
                        notes.Add($"Blocked unsafe ZIP path-traversal entry: '{rawName}'.");
                        continue;
                    }

                    if (entry.Length < 0 || totalUncompressed > MaxTotalUncompressedBytes - entry.Length)
                    {
                        hasUnsafeEntries = true;
                        notes.Add("Blocked archive: declared uncompressed size exceeds safety ceiling (potential decompression bomb).");
                        break;
                    }

                    totalUncompressed += entry.Length;

                    if (entry.Length >= BombRatioMinBytes && entry.CompressedLength > 0)
                    {
                        var ratio = (double)entry.Length / entry.CompressedLength;
                        if (ratio > MaxSafeCompressionRatio)
                        {
                            hasUnsafeEntries = true;
                            notes.Add($"Blocked potential decompression bomb entry '{rawName}' (compression ratio {ratio:F0}:1).");
                            continue;
                        }
                    }

                    var name = rawName.Replace('\\', '/');
                    if (name.Equals("android-info.txt", StringComparison.OrdinalIgnoreCase)
                        || name.EndsWith("/android-info.txt", StringComparison.OrdinalIgnoreCase))
                    {
                        hasAndroidInfo = true;
                        var (content, exceeded) = await ReadBoundedUtf8StrictAsync(entry, MaxMetadataTextBytes, cancellationToken).ConfigureAwait(false);
                        if (exceeded)
                        {
                            hasUnsafeEntries = true;
                            notes.Add($"Blocked archive: '{rawName}' decompressed past actual-byte limit ({MaxMetadataTextBytes:N0} B).");
                        }
                        else if (!ParseAndroidInfoStrict(content, ref detectedBoard, ref requiredBootloader, notes))
                        {
                            hasUnsafeEntries = true;
                        }
                    }
                    else if (name.Equals("META-INF/com/android/metadata", StringComparison.OrdinalIgnoreCase))
                    {
                        var (content, exceeded) = await ReadBoundedUtf8StrictAsync(entry, MaxMetadataTextBytes, cancellationToken).ConfigureAwait(false);
                        if (exceeded)
                        {
                            hasUnsafeEntries = true;
                            notes.Add($"Blocked archive: '{rawName}' decompressed past actual-byte limit ({MaxMetadataTextBytes:N0} B).");
                        }
                        else
                        {
                            ParseOtaMetadata(content, ref detectedBoard, ref detectedBuild, ref detectedPatch);
                        }
                    }
                    else if (name.Equals("payload.bin", StringComparison.OrdinalIgnoreCase))
                    {
                        hasPayloadBin = true;
                        try
                        {
                            await using var payloadStream = entry.Open();
                            var manifest = await PayloadBinExtractor.ParseManifestAsync(payloadStream, cancellationToken).ConfigureAwait(false);
                            foreach (var p in manifest.Partitions)
                            {
                                var len = p.NewSizeBytes <= long.MaxValue ? (long)p.NewSizeBytes : long.MaxValue;
                                partitions.Add(new FirmwarePartitionEntry(
                                    $"payload.bin/{p.PartitionName}.img",
                                    p.PartitionName,
                                    len,
                                    AllowlistedPartitions.Contains(p.PartitionName)));
                            }

                            var kindLabel = manifest.MinorVersion == 0 ? "Full OTA" : $"Incremental Delta (v{manifest.MinorVersion})";
                            notes.Add($"Parsed CrAU v{manifest.FormatVersion} manifest ({kindLabel}, block {manifest.BlockSize} B, {manifest.Partitions.Count} partition(s)).");
                        }
                        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or EndOfStreamException)
                        {
                            notes.Add($"payload.bin CrAU manifest not parsed: {ex.Message}");
                        }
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
            }

            var kind = hasUnsafeEntries
                ? FirmwareArchiveKind.Unknown
                : hasPayloadBin
                    ? FirmwareArchiveKind.OtaPayloadZip
                    : (hasAndroidInfo || partitions.Count > 0)
                        ? FirmwareArchiveKind.FastbootUpdateZip
                        : FirmwareArchiveKind.Unknown;

            if (!hasUnsafeEntries)
            {
                if (hasPayloadBin) notes.Add("Detected A/B OTA payload.bin package (suitable for authorized ADB Sideload in Recovery Center).");
                if (hasAndroidInfo) notes.Add("Detected Fastboot android-info.txt board/bootloader constraints.");
                if (partitions.Count > 0) notes.Add($"Found {partitions.Count} partition image(s) inside archive.");
                if (kind == FirmwareArchiveKind.Unknown) notes.Add("Archive does not contain android-info.txt, payload.bin, or partition .img files.");
            }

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
                Notes: notes,
                HasUnsafeArchiveEntries: hasUnsafeEntries);
        }

        if (archivePath.EndsWith(".tar.md5", StringComparison.OrdinalIgnoreCase)
            || archivePath.EndsWith(".tar", StringComparison.OrdinalIgnoreCase)
            || archivePath.EndsWith(".pit", StringComparison.OrdinalIgnoreCase))
        {
            var slot = SamsungTarMd5Inspector.ClassifySlotByFileName(archivePath);
            var odinPkg = await SamsungTarMd5Inspector.InspectAsync(slot, archivePath, cancellationToken).ConfigureAwait(false);
            var odinKind = archivePath.EndsWith(".pit", StringComparison.OrdinalIgnoreCase)
                ? FirmwareArchiveKind.SamsungPit
                : odinPkg.HasEmbeddedMd5
                    ? FirmwareArchiveKind.SamsungOdinTarMd5
                    : FirmwareArchiveKind.SamsungOdinTar;
            var mappedPartitions = odinPkg.Entries
                .Select(e => new FirmwarePartitionEntry(e.EntryName, e.PartitionName, e.SizeBytes, e.IsAllowlistedForHeimdall))
                .ToList();
            return new FirmwareArchiveInspection(
                ArchivePath: archivePath,
                Kind: odinKind,
                SizeBytes: fi.Length,
                ComputedSha256: sha256,
                DetectedBoard: null,
                DetectedBuild: null,
                DetectedSecurityPatch: null,
                RequiredBootloaderVersion: null,
                HasAndroidInfo: false,
                HasPayloadBin: false,
                Partitions: mappedPartitions,
                Notes: odinPkg.Notes,
                HasUnsafeArchiveEntries: odinPkg.HasUnsafeEntries || odinPkg.Md5Verified == false);
        }

        if (archivePath.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var manifest = await PayloadBinExtractor.InspectManifestAsync(archivePath, cancellationToken).ConfigureAwait(false);
                foreach (var p in manifest.Partitions)
                {
                    var len = p.NewSizeBytes <= long.MaxValue ? (long)p.NewSizeBytes : long.MaxValue;
                    partitions.Add(new FirmwarePartitionEntry(
                        $"payload.bin/{p.PartitionName}.img",
                        p.PartitionName,
                        len,
                        AllowlistedPartitions.Contains(p.PartitionName)));
                }

                var kindLabel = manifest.MinorVersion == 0 ? "Full OTA" : $"Incremental Delta (v{manifest.MinorVersion})";
                notes.Add($"Parsed standalone CrAU v{manifest.FormatVersion} payload.bin ({kindLabel}, block {manifest.BlockSize} B, {manifest.Partitions.Count} partition(s)).");
                return new FirmwareArchiveInspection(
                    ArchivePath: archivePath,
                    Kind: FirmwareArchiveKind.OtaPayloadBin,
                    SizeBytes: fi.Length,
                    ComputedSha256: sha256,
                    DetectedBoard: null,
                    DetectedBuild: null,
                    DetectedSecurityPatch: null,
                    RequiredBootloaderVersion: null,
                    HasAndroidInfo: false,
                    HasPayloadBin: true,
                    Partitions: partitions,
                    Notes: notes,
                    HasUnsafeArchiveEntries: false);
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or EndOfStreamException)
            {
                notes.Add($"Invalid AOSP payload.bin: {ex.Message}");
                return new FirmwareArchiveInspection(
                    archivePath, FirmwareArchiveKind.Unknown, fi.Length, sha256,
                    null, null, null, null, false, false, [], notes, HasUnsafeArchiveEntries: true);
            }
        }

        notes.Add("Unsupported archive extension. Expected .zip, .img, .bin (payload.bin), .tar, .tar.md5, or .pit.");
        return new FirmwareArchiveInspection(
            archivePath, FirmwareArchiveKind.Unknown, fi.Length, sha256,
            null, null, null, null, false, false, [], notes, HasUnsafeArchiveEntries: true);
    }

    public static bool IsUnsafeZipEntryName(string rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName) || rawName.Contains('\0') || rawName.Contains(':'))
        {
            return true;
        }

        var normalized = rawName.Replace('\\', '/');
        if (normalized.StartsWith('/'))
        {
            return true;
        }

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Any(s => s is "." or "..");
    }

    public static async Task<string> ReadBoundedUtf8Async(ZipArchiveEntry entry, int maxBytes, CancellationToken ct)
    {
        var (text, _) = await ReadBoundedUtf8StrictAsync(entry, maxBytes, ct).ConfigureAwait(false);
        return text;
    }

    /// <summary>
    /// Reads actual decompressed bytes up to <paramref name="maxBytes"/> without trusting ZIP header declared length.
    /// Reports <c>ExceededLimit = true</c> if the stream yields more than <paramref name="maxBytes"/> actual bytes.
    /// </summary>
    public static async Task<(string Text, bool ExceededLimit)> ReadBoundedUtf8StrictAsync(ZipArchiveEntry entry, int maxBytes, CancellationToken ct)
    {
        await using var stream = entry.Open();
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        var totalRead = 0;
        while (true)
        {
            var toRead = Math.Min(buffer.Length, (maxBytes - totalRead) + 1);
            var read = await stream.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
            if (read <= 0) break;
            if (totalRead + read > maxBytes)
            {
                return (string.Empty, true);
            }

            ms.Write(buffer, 0, read);
            totalRead += read;
        }

        return (Encoding.UTF8.GetString(ms.ToArray()), false);
    }

    private static bool ParseAndroidInfoStrict(string content, ref string? board, ref string? bootloader, List<string> notes)
    {
        var boards = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(board))
        {
            boards.Add(board);
        }

        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.Trim();
            string? candidateBoard = null;
            if (line.StartsWith("require board=", StringComparison.OrdinalIgnoreCase))
            {
                candidateBoard = line["require board=".Length..].Trim();
            }
            else if (line.StartsWith("require product=", StringComparison.OrdinalIgnoreCase))
            {
                candidateBoard = line["require product=".Length..].Trim();
            }
            else if (line.StartsWith("require version-bootloader=", StringComparison.OrdinalIgnoreCase))
            {
                bootloader ??= line["require version-bootloader=".Length..].Trim();
            }

            if (candidateBoard is not null)
            {
                if (string.IsNullOrWhiteSpace(candidateBoard)
                    || candidateBoard.Contains('*')
                    || candidateBoard.Contains('|')
                    || candidateBoard.Contains(',')
                    || candidateBoard.Contains(' '))
                {
                    notes.Add($"Rejected ambiguous or wildcard board constraint in android-info.txt: '{candidateBoard}'.");
                    return false;
                }

                boards.Add(candidateBoard);
            }
        }

        if (boards.Count > 1)
        {
            notes.Add($"Rejected conflicting multi-device board constraints in android-info.txt ({string.Join(", ", boards)}).");
            return false;
        }

        if (boards.Count == 1)
        {
            board = boards.First();
        }

        return true;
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
