using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using Microsoft.Extensions.Logging;

namespace DroidForge.Application.Services;

/// <summary>
/// Extracts and caches launcher icon images from installed Android APKs over <see cref="IAdbSyncClient"/>
/// using built-in <see cref="ZipArchive"/> archive inspection (no external tools required).
/// </summary>
public sealed record PackageVisualMetadata(byte[] IconBytes, string? AppLabel);

public interface IAppIconService
{
    Task<Result<byte[]>> GetPackageIconBytesAsync(
        string serial,
        AndroidPackageName packageName,
        string? baseApkPath,
        CancellationToken cancellationToken = default);

    async Task<Result<PackageVisualMetadata>> GetPackageIconAndLabelAsync(
        string serial,
        AndroidPackageName packageName,
        string? baseApkPath,
        CancellationToken cancellationToken = default,
        bool highPriority = false)
    {
        var bytesResult = await GetPackageIconBytesAsync(serial, packageName, baseApkPath, cancellationToken)
            .ConfigureAwait(false);
        return bytesResult.IsSuccess
            ? Result<PackageVisualMetadata>.Success(new PackageVisualMetadata(bytesResult.Value, null))
            : Result<PackageVisualMetadata>.Failure(bytesResult.Error);
    }
}

public sealed class AppIconService(
    IAdbSyncClient syncClient,
    IDeviceRegistry deviceRegistry,
    ILogger<AppIconService> logger,
    string? cacheRootOverride = null,
    long? maxDiskCacheBytes = null) : IAppIconService
{
    /// <summary>Maximum APK size pulled automatically during background list scanning (240 MiB).</summary>
    public const long MaxApkBytesForIconExtraction = 240L * 1024 * 1024;
    /// <summary>Maximum APK size pulled on demand when an app is explicitly selected (600 MiB).</summary>
    public const long MaxSelectedApkBytesForIconExtraction = 600L * 1024 * 1024;
    public const int MaxInMemoryIcons = 400;
    public const long DefaultMaxDiskCacheBytes = 48L * 1024 * 1024;

    private readonly long _maxDiskCacheBytes = maxDiskCacheBytes ?? DefaultMaxDiskCacheBytes;

    private static readonly string[] SplitDensityCandidates =
    [
        "split_config.xxxhdpi.apk",
        "split_config.xxhdpi.apk",
        "split_config.xhdpi.apk",
        "split_config.hdpi.apk",
        "split_config.mdpi.apk",
        "split_config.tvdpi.apk"
    ];

    private readonly string _iconCacheDir = string.IsNullOrWhiteSpace(cacheRootOverride)
        ? Path.Combine(Path.GetTempPath(), "DroidForge", "app-icons")
        : cacheRootOverride;

    private readonly SemaphoreSlim _backgroundGate = new(2, 2);
    private readonly SemaphoreSlim _priorityGate = new(2, 2);
    private readonly ConcurrentDictionary<string, PackageVisualMetadata> _memoryCache = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _memoryOrder = new();
    private readonly ConcurrentDictionary<string, byte> _negativeCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _highPriorityNegativeCache = new(StringComparer.Ordinal);

    public async Task<Result<byte[]>> GetPackageIconBytesAsync(
        string serial,
        AndroidPackageName packageName,
        string? baseApkPath,
        CancellationToken cancellationToken = default)
    {
        var res = await GetPackageIconAndLabelAsync(serial, packageName, baseApkPath, cancellationToken, highPriority: false)
            .ConfigureAwait(false);
        return res.IsSuccess && res.Value.IconBytes.Length > 0
            ? Result<byte[]>.Success(res.Value.IconBytes)
            : Result<byte[]>.Failure(res.IsSuccess ? new ErrorInfo(ErrorCode.CommandFailed, "No raster launcher icon found in APK.") : res.Error);
    }

    public async Task<Result<PackageVisualMetadata>> GetPackageIconAndLabelAsync(
        string serial,
        AndroidPackageName packageName,
        string? baseApkPath,
        CancellationToken cancellationToken = default,
        bool highPriority = false)
    {
        if (string.IsNullOrWhiteSpace(baseApkPath) || !RemotePath.TryCreate(baseApkPath, out var remoteApk))
        {
            return Result<PackageVisualMetadata>.Failure(ErrorCode.ValidationFailed, "Package APK path is unavailable.");
        }

        var device = deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, serial, StringComparison.Ordinal));
        if (device is null || device.Engine != DeviceEngine.Adb || device.Status != DeviceStatus.Online || device.Mode != DeviceMode.System)
        {
            return Result<PackageVisualMetadata>.Failure(ErrorCode.DeviceOffline, "Device is not online in ADB System mode.");
        }

        if (!DeviceSerial.TryCreate(serial, out var validatedSerial))
        {
            return Result<PackageVisualMetadata>.Failure(ErrorCode.InvalidArgument, "Invalid device serial.");
        }

        var cacheKey = $"{serial}|{packageName.Value}|{baseApkPath}";
        if (_memoryCache.TryGetValue(cacheKey, out var memMeta)
            && (memMeta.IconBytes.Length > 0 || !highPriority || _highPriorityNegativeCache.ContainsKey(cacheKey)))
        {
            return Result<PackageVisualMetadata>.Success(memMeta);
        }

        if (highPriority ? _highPriorityNegativeCache.ContainsKey(cacheKey) : _negativeCache.ContainsKey(cacheKey))
        {
            return Result<PackageVisualMetadata>.Failure(ErrorCode.CommandFailed, "No launcher icon found in APK.");
        }

        Directory.CreateDirectory(_iconCacheDir);
        var hash = ComputeShortHash(cacheKey);
        var diskCachePath = Path.Combine(_iconCacheDir, $"{packageName.Value}_{hash}_v3.img");
        var labelCachePath = Path.Combine(_iconCacheDir, $"{packageName.Value}_{hash}_v3.lbl");
        if (File.Exists(diskCachePath))
        {
            try
            {
                var diskBytes = await File.ReadAllBytesAsync(diskCachePath, cancellationToken).ConfigureAwait(false);
                if (diskBytes.Length > 0)
                {
                    string? cachedLabel = null;
                    if (File.Exists(labelCachePath))
                    {
                        var lbl = (await File.ReadAllTextAsync(labelCachePath, cancellationToken).ConfigureAwait(false)).Trim();
                        if (!string.IsNullOrWhiteSpace(lbl))
                        {
                            cachedLabel = lbl;
                        }
                    }

                    var cachedMeta = new PackageVisualMetadata(diskBytes, cachedLabel);
                    DiskCacheEvictor.TouchLastAccessQuietly(diskCachePath);
                    CacheInMemory(cacheKey, cachedMeta);
                    return Result<PackageVisualMetadata>.Success(cachedMeta);
                }
            }
            catch
            {
            }
        }

        var gate = highPriority ? _priorityGate : _backgroundGate;
        var maxBytes = highPriority ? MaxSelectedApkBytesForIconExtraction : MaxApkBytesForIconExtraction;
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var tempApkPath = Path.Combine(_iconCacheDir, $"{Guid.NewGuid():N}.apk.part");
        try
        {
            if (_memoryCache.TryGetValue(cacheKey, out memMeta) && memMeta.IconBytes.Length > 0)
            {
                return Result<PackageVisualMetadata>.Success(memMeta);
            }

            var stat = await syncClient.StatAsync(validatedSerial.Value, remoteApk.Value, followSymlinks: true, cancellationToken).ConfigureAwait(false);
            if (!stat.IsSuccess || !stat.Value.Exists || !stat.Value.IsRegularFile)
            {
                RecordNegativeCache(cacheKey, highPriority);
                return Result<PackageVisualMetadata>.Failure(ErrorCode.PermissionDenied, "APK is not readable over ADB Sync.");
            }

            if (stat.Value.Size <= 0 || stat.Value.Size > maxBytes)
            {
                if (highPriority)
                {
                    RecordNegativeCache(cacheKey, highPriority: true);
                }

                return Result<PackageVisualMetadata>.Failure(ErrorCode.ValidationFailed, "APK size exceeds automatic icon extraction cap.");
            }

            await using (var fs = new FileStream(tempApkPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 65536, useAsync: true))
            {
                var recv = await syncClient.ReceiveFileAsync(
                    validatedSerial.Value,
                    remoteApk.Value,
                    fs,
                    expectedTotalBytes: stat.Value.Size,
                    progress: null,
                    cancellationToken).ConfigureAwait(false);

                if (!recv.IsSuccess || recv.Value <= 0)
                {
                    return Result<PackageVisualMetadata>.Failure(recv.IsSuccess ? ErrorCode.CommandFailed : recv.Error.Code, "Failed to read APK.");
                }

                await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
                fs.Position = 0;

                var resolved = ApkResourceResolver.ExtractIconAndLabel(fs);
                var iconBytes = resolved.IconBytes;
                if (iconBytes is null || iconBytes.Length == 0)
                {
                    iconBytes = await TryExtractIconFromSiblingSplitsAsync(
                        validatedSerial.Value,
                        remoteApk.Value,
                        resolved.CandidateIconPaths,
                        cancellationToken).ConfigureAwait(false);
                }

                var hasIcon = iconBytes is { Length: > 0 };
                var hasLabel = !string.IsNullOrWhiteSpace(resolved.AppLabel);
                if (!hasIcon && !hasLabel)
                {
                    RecordNegativeCache(cacheKey, highPriority);
                    return Result<PackageVisualMetadata>.Failure(ErrorCode.CommandFailed, "No launcher icon or label found in APK.");
                }

                if (!hasIcon && highPriority)
                {
                    _highPriorityNegativeCache.TryAdd(cacheKey, 1);
                }

                try
                {
                    if (hasIcon)
                    {
                        await File.WriteAllBytesAsync(diskCachePath, iconBytes!, cancellationToken).ConfigureAwait(false);
                    }

                    if (hasLabel)
                    {
                        await File.WriteAllTextAsync(labelCachePath, resolved.AppLabel!, cancellationToken).ConfigureAwait(false);
                    }

                    DiskCacheEvictor.EnforceMaxSize(_iconCacheDir, _maxDiskCacheBytes, keepFilePath: hasIcon ? diskCachePath : labelCachePath);
                }
                catch
                {
                }

                var meta = new PackageVisualMetadata(iconBytes ?? [], resolved.AppLabel);
                CacheInMemory(cacheKey, meta);
                return Result<PackageVisualMetadata>.Success(meta);
            }
        }
        catch (OperationCanceledException)
        {
            return Result<PackageVisualMetadata>.Failure(ErrorCode.Cancelled, "App icon extraction cancelled.");
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "App icon extraction skipped for {Package}.", packageName.Value);
            RecordNegativeCache(cacheKey, highPriority);
            return Result<PackageVisualMetadata>.Failure(ErrorCode.CommandFailed, ex.Message);
        }
        finally
        {
            TryDeleteQuietly(tempApkPath);
            gate.Release();
        }
    }

    private async Task<byte[]?> TryExtractIconFromSiblingSplitsAsync(
        DeviceSerial serial,
        RemotePath baseApkRemote,
        IReadOnlyList<string> candidateIconPaths,
        CancellationToken cancellationToken)
    {
        var baseApkRemotePath = baseApkRemote.Value;
        var lastSlash = baseApkRemotePath.LastIndexOf('/');
        if (lastSlash <= 0)
        {
            return null;
        }

        var parentDir = baseApkRemotePath[..lastSlash];
        foreach (var splitFile in SplitDensityCandidates)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            if (!RemotePath.TryCreate($"{parentDir}/{splitFile}", out var splitRemote))
            {
                continue;
            }

            var splitStat = await syncClient.StatAsync(serial, splitRemote.Value, followSymlinks: true, cancellationToken).ConfigureAwait(false);
            if (!splitStat.IsSuccess || !splitStat.Value.Exists || !splitStat.Value.IsRegularFile || splitStat.Value.Size <= 0 || splitStat.Value.Size > 48L * 1024 * 1024)
            {
                continue;
            }

            var tempSplitPath = Path.Combine(_iconCacheDir, $"{Guid.NewGuid():N}.split.part");
            try
            {
                await using var splitFs = new FileStream(tempSplitPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 65536, useAsync: true);
                var recv = await syncClient.ReceiveFileAsync(serial, splitRemote.Value, splitFs, splitStat.Value.Size, null, cancellationToken).ConfigureAwait(false);
                if (!recv.IsSuccess || recv.Value <= 0)
                {
                    continue;
                }

                await splitFs.FlushAsync(cancellationToken).ConfigureAwait(false);
                splitFs.Position = 0;

                using var zip = new ZipArchive(splitFs, ZipArchiveMode.Read, leaveOpen: true);
                var bytes = candidateIconPaths.Count > 0
                    ? ApkResourceResolver.ReadBestRasterFromZip(zip, candidateIconPaths)
                    : null;
                bytes ??= ApkResourceResolver.HeuristicScanRasterIcon(zip);
                if (bytes is not null && bytes.Length > 0)
                {
                    return bytes;
                }
            }
            catch
            {
            }
            finally
            {
                TryDeleteQuietly(tempSplitPath);
            }
        }

        return null;
    }

    /// <summary>Extracts the highest-resolution raster launcher icon (.png/.webp) from an APK stream.</summary>
    public static byte[]? ExtractBestIconFromApkStream(Stream apkStream) =>
        ApkResourceResolver.ExtractIconAndLabel(apkStream).IconBytes;

    private void RecordNegativeCache(string key, bool highPriority)
    {
        _negativeCache.TryAdd(key, 1);
        if (highPriority)
        {
            _highPriorityNegativeCache.TryAdd(key, 1);
        }
    }

    private void CacheInMemory(string key, PackageVisualMetadata meta)
    {
        var added = !_memoryCache.ContainsKey(key);
        _memoryCache[key] = meta;
        if (added)
        {
            _memoryOrder.Enqueue(key);
            while (_memoryCache.Count > MaxInMemoryIcons && _memoryOrder.TryDequeue(out var oldest))
            {
                _memoryCache.TryRemove(oldest, out _);
            }
        }
    }

    private static string ComputeShortHash(string input) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)))[..12];

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }
}
