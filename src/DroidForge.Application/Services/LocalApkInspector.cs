using System.Buffers.Binary;
using System.Formats.Asn1;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using DroidForge.Core.Results;

namespace DroidForge.Application.Services;

public interface ILocalApkInspector
{
    Task<Result<LocalApkInspection>> InspectAsync(
        IReadOnlyList<string> sourcePaths,
        string? targetDeviceAbi = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Pure-.NET local Android package inspector and secure split-bundle extractor supporting
/// <c>.apk</c>, split <c>.apk</c> sets, <c>.apks</c>, <c>.xapk</c>, and <c>.apkm</c> archives
/// with ZIP-slip, decompression-bomb, and PKCS#7 / APK Sig Block v2/v3 inspection.
/// </summary>
public sealed class LocalApkInspector : ILocalApkInspector
{
    public const int MaxBundleEntries = 512;
    public const long MaxTotalApkPayloadBytes = 2L * 1024 * 1024 * 1024; // 2 GiB
    public const long MaxSingleApkBytes = 1024L * 1024 * 1024; // 1 GiB
    public const long MaxInspectBaseApkBytes = 512L * 1024 * 1024; // 512 MiB
    public const long BombRatioMinBytes = FirmwareArchiveInspector.BombRatioMinBytes;
    public const double MaxSafeCompressionRatio = FirmwareArchiveInspector.MaxSafeCompressionRatio;

    private static readonly string[] BundleExtensions = [".apks", ".xapk", ".apkm"];

    public static bool IsBundleArchivePath(string path) =>
        BundleExtensions.Any(ext => path.EndsWith(ext, StringComparison.OrdinalIgnoreCase));

    public static bool IsSupportedPackagePath(string path) =>
        path.EndsWith(".apk", StringComparison.OrdinalIgnoreCase) || IsBundleArchivePath(path);

    public async Task<Result<LocalApkInspection>> InspectAsync(
        IReadOnlyList<string> sourcePaths,
        string? targetDeviceAbi = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourcePaths);
        var paths = sourcePaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (paths.Length == 0)
        {
            return Result<LocalApkInspection>.Failure(ErrorCode.ValidationFailed, "Select at least one .apk, .apks, .xapk, or .apkm file.");
        }

        foreach (var path in paths)
        {
            if (!File.Exists(path))
            {
                return Result<LocalApkInspection>.Failure(ErrorCode.ValidationFailed, $"Local package file does not exist: '{path}'.");
            }

            if (!IsSupportedPackagePath(path))
            {
                return Result<LocalApkInspection>.Failure(
                    ErrorCode.ValidationFailed,
                    $"'{Path.GetFileName(path)}' is not a supported package (.apk, .apks, .xapk, or .apkm).");
            }

            if (new FileInfo(path).Length <= 0)
            {
                return Result<LocalApkInspection>.Failure(ErrorCode.ValidationFailed, $"'{Path.GetFileName(path)}' is empty (0 bytes).");
            }
        }

        var bundlePaths = paths.Where(IsBundleArchivePath).ToArray();
        if (bundlePaths.Length > 1 || (bundlePaths.Length == 1 && paths.Length > 1))
        {
            return Result<LocalApkInspection>.Failure(
                ErrorCode.ValidationFailed,
                "Select either one packed bundle (.apks/.xapk/.apkm) OR one or more .apk files, not a mix.");
        }

        try
        {
            if (bundlePaths.Length == 1)
            {
                return await InspectPackedBundleAsync(bundlePaths[0], targetDeviceAbi, cancellationToken).ConfigureAwait(false);
            }

            return await InspectLooseApksAsync(paths, targetDeviceAbi, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidDataException ex)
        {
            return Result<LocalApkInspection>.Failure(ErrorCode.ValidationFailed, $"Invalid or corrupted Android archive: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Result<LocalApkInspection>.Failure(ErrorCode.CommandFailed, $"Could not read package archive: {ex.Message}");
        }
    }

    /// <summary>
    /// Validates a packed <c>.apks</c>/<c>.xapk</c>/<c>.apkm</c> ZIP archive and safely extracts its
    /// APK components into <paramref name="stagingDirectory"/>, ordered with the base APK first.
    /// </summary>
    public static async Task<Result<IReadOnlyList<string>>> ExtractBundleToStagingAsync(
        string bundlePath,
        string stagingDirectory,
        string? targetDeviceAbi = null,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(bundlePath))
        {
            return Result<IReadOnlyList<string>>.Failure(ErrorCode.ValidationFailed, $"Bundle file does not exist: '{bundlePath}'.");
        }

        if (!IsBundleArchivePath(bundlePath))
        {
            return Result<IReadOnlyList<string>>.Failure(ErrorCode.ValidationFailed, $"'{Path.GetFileName(bundlePath)}' is not a .apks/.xapk/.apkm bundle.");
        }

        Directory.CreateDirectory(stagingDirectory);

        using var zip = ZipFile.OpenRead(bundlePath);
        var scanRes = ScanBundleArchive(zip);
        if (!scanRes.IsSuccess)
        {
            return Result<IReadOnlyList<string>>.Failure(scanRes.Error);
        }

        var apkEntries = scanRes.Value.ApkEntries;
        var selectedEntries = FilterAndOrderBundleEntries(apkEntries, scanRes.Value.PreferredBaseEntryPath, targetDeviceAbi);
        var extractedPaths = new List<string>(selectedEntries.Count);
        long extractedTotal = 0;

        for (var i = 0; i < selectedEntries.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = selectedEntries[i];
            var safeLeaf = SanitizeLeafApkName(Path.GetFileName(entry.FullName.Replace('\\', '/')), i);
            var destPath = Path.Combine(stagingDirectory, $"{i:D3}_{safeLeaf}");

            await CopyEntryBoundedAsync(
                entry,
                destPath,
                MaxSingleApkBytes,
                remainingTotalBudget: MaxTotalApkPayloadBytes - extractedTotal,
                cancellationToken).ConfigureAwait(false);

            var written = new FileInfo(destPath).Length;
            if (written <= 0)
            {
                return Result<IReadOnlyList<string>>.Failure(ErrorCode.ValidationFailed, $"Contained split APK '{entry.FullName}' is empty.");
            }

            extractedTotal += written;
            extractedPaths.Add(destPath);
        }

        return Result<IReadOnlyList<string>>.Success(extractedPaths);
    }

    private static async Task<Result<LocalApkInspection>> InspectLooseApksAsync(
        string[] paths,
        string? targetDeviceAbi,
        CancellationToken ct)
    {
        var splits = new List<LocalApkSplitEntry>(paths.Length);
        var detectedAbis = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var warnings = new List<string>();
        long totalBytes = 0;

        string? basePath = null;
        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            var fileName = Path.GetFileName(path);
            var size = new FileInfo(path).Length;
            totalBytes += size;

            using var apkZip = ZipFile.OpenRead(path);
            var abis = ExtractInternalAbis(apkZip);
            foreach (var abi in abis)
            {
                detectedAbis.Add(abi);
            }

            var fileAbi = abis.FirstOrDefault() ?? DetectAbiFromName(fileName);
            var hasManifest = apkZip.GetEntry("AndroidManifest.xml") is not null;
            var isBase = paths.Length == 1
                || fileName.Equals("base.apk", StringComparison.OrdinalIgnoreCase)
                || (basePath is null && hasManifest && !IsLikelySplitConfigName(fileName));

            if (isBase && basePath is null)
            {
                basePath = path;
            }

            splits.Add(new LocalApkSplitEntry(
                FileName: fileName,
                EntryPath: path,
                SizeBytes: size,
                DetectedAbi: fileAbi,
                IsBase: isBase,
                MatchesTargetDevice: MatchesTargetAbi(fileAbi, targetDeviceAbi)));
        }

        basePath ??= paths[0];

        var details = await InspectSingleApkFileAsync(basePath, ct).ConfigureAwait(false);
        AppendCommonWarnings(warnings, details.Manifest, details.Signing, detectedAbis, targetDeviceAbi, splitCount: paths.Length, hasObbExpansions: false);

        return Result<LocalApkInspection>.Success(new LocalApkInspection
        {
            SourcePaths = paths,
            Kind = paths.Length > 1 ? LocalApkPackageKind.SplitApkSet : LocalApkPackageKind.SingleApk,
            DisplayTitle = details.Visual.AppLabel ?? details.Manifest.PackageName ?? Path.GetFileNameWithoutExtension(basePath),
            PackageName = details.Manifest.PackageName,
            VersionName = details.Manifest.VersionName,
            VersionCode = details.Manifest.VersionCode,
            MinSdk = details.Manifest.MinSdk,
            TargetSdk = details.Manifest.TargetSdk,
            IsDebuggable = details.Manifest.IsDebuggable,
            IsTestOnly = details.Manifest.IsTestOnly,
            TotalSizeBytes = totalBytes,
            IconBytes = details.Visual.IconBytes,
            DetectedAbis = detectedAbis.OrderBy(a => a, StringComparer.OrdinalIgnoreCase).ToArray(),
            RequestedPermissions = details.Manifest.RequestedPermissions,
            Splits = splits,
            Signing = details.Signing,
            Warnings = warnings,
        });
    }

    private static async Task<Result<LocalApkInspection>> InspectPackedBundleAsync(
        string bundlePath,
        string? targetDeviceAbi,
        CancellationToken ct)
    {
        var ext = Path.GetExtension(bundlePath).ToLowerInvariant();
        var kind = ext switch
        {
            ".apks" => LocalApkPackageKind.ApksBundle,
            ".xapk" => LocalApkPackageKind.XapkBundle,
            ".apkm" => LocalApkPackageKind.ApkmBundle,
            _ => LocalApkPackageKind.ApksBundle,
        };

        using var zip = ZipFile.OpenRead(bundlePath);
        var scanRes = ScanBundleArchive(zip);
        if (!scanRes.IsSuccess)
        {
            return Result<LocalApkInspection>.Failure(scanRes.Error);
        }

        var meta = await ReadBundleJsonMetadataAsync(zip, ct).ConfigureAwait(false);
        var orderedEntries = FilterAndOrderBundleEntries(scanRes.Value.ApkEntries, scanRes.Value.PreferredBaseEntryPath ?? meta.BaseEntryPath, targetDeviceAbi: null);
        var baseEntry = orderedEntries[0];

        var splits = new List<LocalApkSplitEntry>(orderedEntries.Count);
        var detectedAbis = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long totalBytes = 0;

        foreach (var entry in orderedEntries)
        {
            var entryAbi = DetectAbiFromName(entry.FullName);
            if (!string.IsNullOrWhiteSpace(entryAbi))
            {
                detectedAbis.Add(entryAbi);
            }

            totalBytes += Math.Max(0, entry.Length);
            splits.Add(new LocalApkSplitEntry(
                FileName: Path.GetFileName(entry.FullName.Replace('\\', '/')),
                EntryPath: entry.FullName,
                SizeBytes: entry.Length,
                DetectedAbi: entryAbi,
                IsBase: ReferenceEquals(entry, baseEntry),
                MatchesTargetDevice: MatchesTargetAbi(entryAbi, targetDeviceAbi)));
        }

        ApkDetailsSnapshot? baseSnapshot = null;
        if (baseEntry.Length <= MaxInspectBaseApkBytes)
        {
            var tempInspectPath = Path.Combine(Path.GetTempPath(), $"droidforge-inspect-{Guid.NewGuid():N}.apk");
            try
            {
                await CopyEntryBoundedAsync(baseEntry, tempInspectPath, MaxInspectBaseApkBytes, MaxInspectBaseApkBytes, ct).ConfigureAwait(false);
                baseSnapshot = await InspectSingleApkFileAsync(tempInspectPath, ct).ConfigureAwait(false);
                foreach (var abi in baseSnapshot.InternalAbis)
                {
                    detectedAbis.Add(abi);
                }
            }
            finally
            {
                try { if (File.Exists(tempInspectPath)) File.Delete(tempInspectPath); } catch { }
            }
        }

        var manifest = baseSnapshot?.Manifest ?? new ApkResourceResolver.ApkManifestDetails(meta.PackageName, meta.VersionName, meta.VersionCode, meta.MinSdk, null, false, false, meta.Permissions);
        var signing = baseSnapshot?.Signing;
        var label = baseSnapshot?.Visual.AppLabel ?? meta.AppName ?? manifest.PackageName ?? Path.GetFileNameWithoutExtension(bundlePath);
        var warnings = new List<string>();
        AppendCommonWarnings(warnings, manifest, signing, detectedAbis, targetDeviceAbi, splits.Count, scanRes.Value.HasObbExpansions);

        return Result<LocalApkInspection>.Success(new LocalApkInspection
        {
            SourcePaths = [bundlePath],
            Kind = kind,
            DisplayTitle = label,
            PackageName = manifest.PackageName ?? meta.PackageName,
            VersionName = manifest.VersionName ?? meta.VersionName,
            VersionCode = manifest.VersionCode ?? meta.VersionCode,
            MinSdk = manifest.MinSdk ?? meta.MinSdk,
            TargetSdk = manifest.TargetSdk,
            IsDebuggable = manifest.IsDebuggable,
            IsTestOnly = manifest.IsTestOnly,
            TotalSizeBytes = totalBytes > 0 ? totalBytes : new FileInfo(bundlePath).Length,
            IconBytes = baseSnapshot?.Visual.IconBytes,
            DetectedAbis = detectedAbis.OrderBy(a => a, StringComparer.OrdinalIgnoreCase).ToArray(),
            RequestedPermissions = manifest.RequestedPermissions.Count > 0 ? manifest.RequestedPermissions : meta.Permissions,
            Splits = splits,
            Signing = signing,
            Warnings = warnings,
        });
    }

    private sealed record BundleScanResult(
        IReadOnlyList<ZipArchiveEntry> ApkEntries,
        string? PreferredBaseEntryPath,
        bool HasObbExpansions);

    private static Result<BundleScanResult> ScanBundleArchive(ZipArchive zip)
    {
        if (zip.Entries.Count > MaxBundleEntries)
        {
            return Result<BundleScanResult>.Failure(
                ErrorCode.ValidationFailed,
                $"Blocked bundle archive: entry count ({zip.Entries.Count:N0}) exceeds safety ceiling ({MaxBundleEntries:N0}).");
        }

        var apkEntries = new List<ZipArchiveEntry>();
        long totalUncompressed = 0;
        var hasObb = false;
        string? basePath = null;

        foreach (var entry in zip.Entries)
        {
            var rawName = entry.FullName;
            if (FirmwareArchiveInspector.IsUnsafeZipEntryName(rawName))
            {
                return Result<BundleScanResult>.Failure(
                    ErrorCode.ValidationFailed,
                    $"Blocked bundle archive containing unsafe ZIP path-traversal entry: '{rawName}'.");
            }

            if (entry.Length < 0 || totalUncompressed > MaxTotalApkPayloadBytes - entry.Length)
            {
                return Result<BundleScanResult>.Failure(
                    ErrorCode.ValidationFailed,
                    "Blocked bundle archive: declared uncompressed size exceeds safety ceiling (potential decompression bomb).");
            }

            if (entry.Length >= BombRatioMinBytes && entry.CompressedLength > 0)
            {
                var ratio = (double)entry.Length / entry.CompressedLength;
                if (ratio > MaxSafeCompressionRatio)
                {
                    return Result<BundleScanResult>.Failure(
                        ErrorCode.ValidationFailed,
                        $"Blocked potential decompression bomb entry '{rawName}' (compression ratio {ratio:F0}:1).");
                }
            }

            totalUncompressed += entry.Length;

            var normalized = rawName.Replace('\\', '/');
            if (normalized.EndsWith('/'))
            {
                continue;
            }

            if (normalized.EndsWith(".obb", StringComparison.OrdinalIgnoreCase)
                || normalized.StartsWith("Android/obb/", StringComparison.OrdinalIgnoreCase))
            {
                hasObb = true;
            }

            if (normalized.EndsWith(".apk", StringComparison.OrdinalIgnoreCase) && entry.Length > 0)
            {
                apkEntries.Add(entry);
                var leaf = Path.GetFileName(normalized);
                if (leaf.Equals("base.apk", StringComparison.OrdinalIgnoreCase))
                {
                    basePath = rawName;
                }
            }
        }

        if (apkEntries.Count == 0)
        {
            return Result<BundleScanResult>.Failure(
                ErrorCode.ValidationFailed,
                "The selected bundle archive does not contain any .apk files.");
        }

        return Result<BundleScanResult>.Success(new BundleScanResult(apkEntries, basePath, hasObb));
    }

    private static List<ZipArchiveEntry> FilterAndOrderBundleEntries(
        IReadOnlyList<ZipArchiveEntry> entries,
        string? preferredBasePath,
        string? targetDeviceAbi)
    {
        var baseEntry = entries.FirstOrDefault(e =>
                !string.IsNullOrWhiteSpace(preferredBasePath)
                && string.Equals(e.FullName.Replace('\\', '/'), preferredBasePath.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase))
            ?? entries.FirstOrDefault(e => Path.GetFileName(e.FullName.Replace('\\', '/')).Equals("base.apk", StringComparison.OrdinalIgnoreCase))
            ?? entries.FirstOrDefault(e => !IsLikelySplitConfigName(Path.GetFileName(e.FullName.Replace('\\', '/'))))
            ?? entries.OrderByDescending(e => e.Length).First();

        var ordered = new List<ZipArchiveEntry>(entries.Count) { baseEntry };
        var rest = entries.Where(e => !ReferenceEquals(e, baseEntry)).ToList();

        if (!string.IsNullOrWhiteSpace(targetDeviceAbi))
        {
            var abiTagged = rest.Where(e => DetectAbiFromName(e.FullName) is not null).ToList();
            if (abiTagged.Count > 1 && abiTagged.Any(e => MatchesTargetAbi(DetectAbiFromName(e.FullName), targetDeviceAbi)))
            {
                rest = rest.Where(e =>
                {
                    var abi = DetectAbiFromName(e.FullName);
                    return abi is null || MatchesTargetAbi(abi, targetDeviceAbi);
                }).ToList();
            }
        }

        ordered.AddRange(rest);
        return ordered;
    }

    private static async Task CopyEntryBoundedAsync(
        ZipArchiveEntry entry,
        string destinationPath,
        long maxEntryBytes,
        long remainingTotalBudget,
        CancellationToken ct)
    {
        await using var source = entry.Open();
        await using var target = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true);
        var limit = Math.Min(maxEntryBytes, Math.Max(0, remainingTotalBudget));
        var buffer = new byte[65536];
        long written = 0;

        while (true)
        {
            var read = await source.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            if (written + read > limit)
            {
                throw new InvalidDataException($"Entry '{entry.FullName}' exceeds uncompressed size limit.");
            }

            await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            written += read;
        }
    }

    private sealed record ApkDetailsSnapshot(
        ApkResourceResolver.ApkMetadata Visual,
        ApkResourceResolver.ApkManifestDetails Manifest,
        LocalApkSigningSummary? Signing,
        IReadOnlyList<string> InternalAbis);

    private static async Task<ApkDetailsSnapshot> InspectSingleApkFileAsync(string apkPath, CancellationToken ct)
    {
        await using var fs = new FileStream(apkPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: true);

        ct.ThrowIfCancellationRequested();
        var (visual, manifest) = ApkResourceResolver.ExtractFullInspection(zip);
        var abis = ExtractInternalAbis(zip);
        var signing = await InspectApkSigningAsync(fs, zip, ct).ConfigureAwait(false);

        return new ApkDetailsSnapshot(visual, manifest, signing, abis);
    }

    private static IReadOnlyList<string> ExtractInternalAbis(ZipArchive zip)
    {
        var abis = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            var name = entry.FullName.Replace('\\', '/');
            if (!name.StartsWith("lib/", StringComparison.OrdinalIgnoreCase)
                || !name.EndsWith(".so", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var rest = name["lib/".Length..];
            var slash = rest.IndexOf('/');
            if (slash > 0)
            {
                abis.Add(rest[..slash]);
            }
        }

        return abis.OrderBy(a => a, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private sealed record BundleJsonMetadata(
        string? PackageName,
        string? AppName,
        string? VersionName,
        long? VersionCode,
        int? MinSdk,
        string? BaseEntryPath,
        IReadOnlyList<string> Permissions);

    private static async Task<BundleJsonMetadata> ReadBundleJsonMetadataAsync(ZipArchive zip, CancellationToken ct)
    {
        var manifestEntry = zip.GetEntry("manifest.json");
        if (manifestEntry is not null)
        {
            var (json, exceeded) = await FirmwareArchiveInspector.ReadBoundedUtf8StrictAsync(manifestEntry, FirmwareArchiveInspector.MaxMetadataTextBytes, ct).ConfigureAwait(false);
            if (!exceeded && !string.IsNullOrWhiteSpace(json))
            {
                return ParseXapkManifestJson(json);
            }
        }

        var apkmInfo = zip.GetEntry("info.json");
        if (apkmInfo is not null)
        {
            var (json, exceeded) = await FirmwareArchiveInspector.ReadBoundedUtf8StrictAsync(apkmInfo, FirmwareArchiveInspector.MaxMetadataTextBytes, ct).ConfigureAwait(false);
            if (!exceeded && !string.IsNullOrWhiteSpace(json))
            {
                return ParseApkmInfoJson(json);
            }
        }

        return new BundleJsonMetadata(null, null, null, null, null, null, []);
    }

    private static BundleJsonMetadata ParseXapkManifestJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string? pkg = root.TryGetProperty("package_name", out var p) ? p.GetString() : null;
            string? name = root.TryGetProperty("name", out var n) ? n.GetString() : null;
            string? ver = root.TryGetProperty("version_name", out var vn) ? vn.GetString() : null;
            long? verCode = root.TryGetProperty("version_code", out var vc) && long.TryParse(vc.ToString(), out var parsedVc) ? parsedVc : null;
            int? minSdk = root.TryGetProperty("min_sdk_version", out var ms) && int.TryParse(ms.ToString(), out var parsedMin) ? parsedMin : null;

            string? baseEntry = null;
            if (root.TryGetProperty("split_apks", out var splits) && splits.ValueKind == JsonValueKind.Array)
            {
                foreach (var split in splits.EnumerateArray())
                {
                    var id = split.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                    var file = split.TryGetProperty("file", out var fEl) ? fEl.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(file) && string.Equals(id, "base", StringComparison.OrdinalIgnoreCase))
                    {
                        baseEntry = file;
                        break;
                    }
                }
            }

            var perms = new List<string>();
            if (root.TryGetProperty("permissions", out var permArr) && permArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in permArr.EnumerateArray())
                {
                    var pv = item.GetString();
                    if (!string.IsNullOrWhiteSpace(pv))
                    {
                        perms.Add(pv);
                    }
                }
            }

            return new BundleJsonMetadata(pkg, name, ver, verCode, minSdk, baseEntry, perms);
        }
        catch
        {
            return new BundleJsonMetadata(null, null, null, null, null, null, []);
        }
    }

    private static BundleJsonMetadata ParseApkmInfoJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string? pkg = root.TryGetProperty("pname", out var p) ? p.GetString() : null;
            string? name = root.TryGetProperty("app_name", out var n) ? n.GetString() : null;
            string? ver = root.TryGetProperty("release_version", out var vn) ? vn.GetString() : null;
            long? verCode = root.TryGetProperty("versioncode", out var vc) && long.TryParse(vc.ToString(), out var parsedVc) ? parsedVc : null;
            int? minSdk = root.TryGetProperty("min_api", out var ms) && int.TryParse(ms.ToString(), out var parsedMin) ? parsedMin : null;
            return new BundleJsonMetadata(pkg, name, ver, verCode, minSdk, null, []);
        }
        catch
        {
            return new BundleJsonMetadata(null, null, null, null, null, null, []);
        }
    }

    private static async Task<LocalApkSigningSummary?> InspectApkSigningAsync(Stream apkStream, ZipArchive zip, CancellationToken ct)
    {
        var schemes = new List<string>();
        X509Certificate2? cert = null;

        // 1. Check APK Signature Scheme v2 / v3 ("APK Sig Block 42")
        var (v2Present, v3Present, blockCert) = await TryInspectApkSigBlockAsync(apkStream, ct).ConfigureAwait(false);
        if (v2Present) schemes.Add("v2");
        if (v3Present) schemes.Add("v3");
        cert = blockCert;

        // 2. Check APK Signature Scheme v1 (META-INF/*.RSA | *.DSA | *.EC)
        var v1Entry = zip.Entries.FirstOrDefault(e =>
        {
            var n = e.FullName.Replace('\\', '/');
            return n.StartsWith("META-INF/", StringComparison.OrdinalIgnoreCase)
                && (n.EndsWith(".RSA", StringComparison.OrdinalIgnoreCase)
                    || n.EndsWith(".DSA", StringComparison.OrdinalIgnoreCase)
                    || n.EndsWith(".EC", StringComparison.OrdinalIgnoreCase))
                && e.Length is > 0 and <= 1024 * 1024;
        });

        if (v1Entry is not null)
        {
            schemes.Insert(0, "v1 (JAR)");
            cert ??= await TryExtractCertificateFromPkcs7EntryAsync(v1Entry, ct).ConfigureAwait(false);
        }

        if (schemes.Count == 0 && cert is null)
        {
            return null;
        }

        try
        {
            var fingerprint = cert is not null
                ? Convert.ToHexString(SHA256.HashData(cert.RawData))
                : null;

            return new LocalApkSigningSummary(
                SchemeSummary: schemes.Count > 0 ? string.Join(" + ", schemes) : "Signed",
                Subject: cert?.Subject,
                Issuer: cert?.Issuer,
                Sha256Fingerprint: fingerprint,
                NotBefore: cert is not null ? new DateTimeOffset(cert.NotBefore.ToUniversalTime(), TimeSpan.Zero) : null,
                NotAfter: cert is not null ? new DateTimeOffset(cert.NotAfter.ToUniversalTime(), TimeSpan.Zero) : null);
        }
        finally
        {
            cert?.Dispose();
        }
    }

    private static async Task<(bool HasV2, bool HasV3, X509Certificate2? Certificate)> TryInspectApkSigBlockAsync(Stream stream, CancellationToken ct)
    {
        try
        {
            if (!stream.CanSeek || stream.Length < 48)
            {
                return (false, false, null);
            }

            // Locate ZIP End of Central Directory (EOCD) in the last <= 64 KiB
            var tailSize = (int)Math.Min(stream.Length, 65_557);
            var tail = new byte[tailSize];
            stream.Position = stream.Length - tailSize;
            await stream.ReadExactlyAsync(tail, ct).ConfigureAwait(false);

            long cdOffset = -1;
            for (var i = tailSize - 22; i >= 0; i--)
            {
                if (tail[i] == 0x50 && tail[i + 1] == 0x4B && tail[i + 2] == 0x05 && tail[i + 3] == 0x06)
                {
                    var commentLen = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(i + 20, 2));
                    if (i + 22 + commentLen == tailSize)
                    {
                        cdOffset = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i + 16, 4));
                        break;
                    }
                }
            }

            if (cdOffset < 32 || cdOffset > stream.Length)
            {
                return (false, false, null);
            }

            // Check trailing APK Signing Block header (8B size + 16B "APK Sig Block 42")
            var footer = new byte[24];
            stream.Position = cdOffset - 24;
            await stream.ReadExactlyAsync(footer, ct).ConfigureAwait(false);

            if (!footer.AsSpan(8, 16).SequenceEqual("APK Sig Block 42"u8))
            {
                return (false, false, null);
            }

            var blockSize = BinaryPrimitives.ReadUInt64LittleEndian(footer.AsSpan(0, 8));
            if (blockSize < 24 || blockSize > 4 * 1024 * 1024 || (long)blockSize + 8 > cdOffset)
            {
                return (false, false, null);
            }

            var pairsSize = (int)blockSize - 24;
            var blockData = new byte[pairsSize];
            stream.Position = cdOffset - (long)blockSize;
            await stream.ReadExactlyAsync(blockData, ct).ConfigureAwait(false);

            var hasV2 = false;
            var hasV3 = false;
            X509Certificate2? cert = null;

            var pos = 0;
            while (pos + 12 <= blockData.Length)
            {
                var pairLen = BinaryPrimitives.ReadUInt64LittleEndian(blockData.AsSpan(pos, 8));
                pos += 8;
                if (pairLen < 4 || pairLen > (ulong)(blockData.Length - pos))
                {
                    break;
                }

                var id = BinaryPrimitives.ReadUInt32LittleEndian(blockData.AsSpan(pos, 4));
                var value = blockData.AsSpan(pos + 4, (int)pairLen - 4);
                if (id == 0x7109871Au)
                {
                    hasV2 = true;
                    cert ??= TryReadFirstSignerCertificateFromV2V3(value);
                }
                else if (id is 0xF05368C0u or 0x1B93AD61u)
                {
                    hasV3 = true;
                    cert ??= TryReadFirstSignerCertificateFromV2V3(value);
                }

                pos += (int)pairLen;
            }

            return (hasV2, hasV3, cert);
        }
        catch
        {
            return (false, false, null);
        }
    }

    private static X509Certificate2? TryReadFirstSignerCertificateFromV2V3(ReadOnlySpan<byte> schemeValue)
    {
        try
        {
            // Layout: uint32 signersLen | signer0: uint32 signerLen | uint32 signedDataLen | signedData:
            //         uint32 digestsLen | [digests] | uint32 certsLen | uint32 cert0Len | byte[] cert0Der
            if (schemeValue.Length < 20) return null;
            var offset = 4; // skip signersLen
            offset += 4; // skip first signerLen
            var signedDataLen = BinaryPrimitives.ReadInt32LittleEndian(schemeValue.Slice(offset, 4));
            offset += 4;
            if (signedDataLen <= 8 || offset + signedDataLen > schemeValue.Length) return null;

            var signedData = schemeValue.Slice(offset, signedDataLen);
            var digestsLen = BinaryPrimitives.ReadInt32LittleEndian(signedData[..4]);
            var certsPos = 4 + digestsLen;
            if (digestsLen < 0 || certsPos + 8 > signedData.Length) return null;

            var certsSeqLen = BinaryPrimitives.ReadInt32LittleEndian(signedData.Slice(certsPos, 4));
            certsPos += 4;
            if (certsSeqLen <= 4 || certsPos + 4 > signedData.Length) return null;

            var firstCertLen = BinaryPrimitives.ReadInt32LittleEndian(signedData.Slice(certsPos, 4));
            certsPos += 4;
            if (firstCertLen <= 0 || certsPos + firstCertLen > signedData.Length) return null;

            return X509CertificateLoader.LoadCertificate(signedData.Slice(certsPos, firstCertLen));
        }
        catch
        {
            return null;
        }
    }

    private static async Task<X509Certificate2?> TryExtractCertificateFromPkcs7EntryAsync(ZipArchiveEntry entry, CancellationToken ct)
    {
        try
        {
            await using var s = entry.Open();
            using var ms = new MemoryStream();
            var buf = new byte[8192];
            var total = 0;
            while (true)
            {
                var n = await s.ReadAsync(buf, ct).ConfigureAwait(false);
                if (n <= 0) break;
                if (total + n > 1024 * 1024) return null;
                ms.Write(buf, 0, n);
                total += n;
            }

            var reader = new AsnReader(ms.ToArray(), AsnEncodingRules.BER);
            var contentInfo = reader.ReadSequence();
            _ = contentInfo.ReadObjectIdentifier();
            var contentWrapper = contentInfo.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true));
            var signedData = contentWrapper.ReadSequence();
            _ = signedData.ReadInteger(); // version
            _ = signedData.ReadSetOf(); // digestAlgorithms
            _ = signedData.ReadSequence(); // encapContentInfo

            var certsTag = new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true);
            if (signedData.HasData && signedData.PeekTag().HasSameClassAndValue(certsTag))
            {
                var certs = signedData.ReadSetOf(certsTag);
                if (certs.HasData)
                {
                    var certEncoded = certs.ReadEncodedValue();
                    return X509CertificateLoader.LoadCertificate(certEncoded.Span);
                }
            }
        }
        catch
        {
        }

        return null;
    }

    private static void AppendCommonWarnings(
        List<string> warnings,
        ApkResourceResolver.ApkManifestDetails manifest,
        LocalApkSigningSummary? signing,
        IReadOnlySet<string> detectedAbis,
        string? targetDeviceAbi,
        int splitCount,
        bool hasObbExpansions)
    {
        if (signing is null)
        {
            warnings.Add("No APK v1/v2/v3 signature detected. Unsigned packages will be rejected by Android.");
        }

        if (manifest.IsTestOnly)
        {
            warnings.Add("APK has android:testOnly=\"true\". Enable 'Allow test APKs (-t)' to install.");
        }

        if (manifest.IsDebuggable)
        {
            warnings.Add("APK is marked android:debuggable=\"true\".");
        }

        if (manifest.TargetSdk is > 0 and < 24)
        {
            warnings.Add($"APK targets legacy API {manifest.TargetSdk} (< 24). Android 14/15+ blocks low-targetSdk installs by default unless '--bypass-low-target-sdk-block' is explicitly enabled in Advanced Mode.");
        }

        if (splitCount > 1 && detectedAbis.Count > 1 && !string.IsNullOrWhiteSpace(targetDeviceAbi))
        {
            if (detectedAbis.Any(a => MatchesTargetAbi(a, targetDeviceAbi)))
            {
                warnings.Add($"Multi-ABI bundle detected ({string.Join(", ", detectedAbis)}). DroidForge will install splits matching device ABI '{targetDeviceAbi}'.");
            }
            else
            {
                warnings.Add($"Detected native ABIs ({string.Join(", ", detectedAbis)}) may not match connected device ABI '{targetDeviceAbi}'.");
            }
        }

        if (hasObbExpansions)
        {
            warnings.Add("Bundle contains .obb expansion files; DroidForge installs APK splits automatically (copy .obb folders separately via File Manager if needed).");
        }
    }

    private static bool IsLikelySplitConfigName(string fileName) =>
        fileName.StartsWith("split_", StringComparison.OrdinalIgnoreCase)
        || fileName.StartsWith("config.", StringComparison.OrdinalIgnoreCase);

    internal static string? DetectAbiFromName(string? nameOrPath)
    {
        if (string.IsNullOrWhiteSpace(nameOrPath))
        {
            return null;
        }

        var lower = nameOrPath.ToLowerInvariant();
        if (lower.Contains("arm64_v8a") || lower.Contains("arm64-v8a") || lower.Contains("arm64"))
        {
            return "arm64-v8a";
        }

        if (lower.Contains("armeabi_v7a") || lower.Contains("armeabi-v7a"))
        {
            return "armeabi-v7a";
        }

        if (lower.Contains("x86_64"))
        {
            return "x86_64";
        }

        if (lower.Contains("x86"))
        {
            return "x86";
        }

        return null;
    }

    private static bool MatchesTargetAbi(string? splitAbi, string? deviceAbi)
    {
        if (string.IsNullOrWhiteSpace(splitAbi) || string.IsNullOrWhiteSpace(deviceAbi))
        {
            return true;
        }

        return string.Equals(splitAbi, deviceAbi, StringComparison.OrdinalIgnoreCase);
    }

    private static string SanitizeLeafApkName(string rawLeaf, int index)
    {
        var baseName = string.IsNullOrWhiteSpace(rawLeaf) ? $"split_{index}.apk" : rawLeaf;
        var sb = new StringBuilder(baseName.Length);
        foreach (var ch in baseName)
        {
            sb.Append(char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-' ? ch : '_');
        }

        var clean = sb.ToString();
        return clean.EndsWith(".apk", StringComparison.OrdinalIgnoreCase) ? clean : $"{clean}.apk";
    }
}
