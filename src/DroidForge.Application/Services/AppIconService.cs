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
public interface IAppIconService
{
    Task<Result<byte[]>> GetPackageIconBytesAsync(
        string serial,
        AndroidPackageName packageName,
        string? baseApkPath,
        CancellationToken cancellationToken = default);
}

public sealed class AppIconService(
    IAdbSyncClient syncClient,
    IDeviceRegistry deviceRegistry,
    ILogger<AppIconService> logger,
    string? cacheRootOverride = null) : IAppIconService
{
    /// <summary>Maximum APK size pulled automatically for background icon extraction (80 MiB).</summary>
    public const long MaxApkBytesForIconExtraction = 80L * 1024 * 1024;
    public const int MaxInMemoryIcons = 250;

    private readonly string _iconCacheDir = string.IsNullOrWhiteSpace(cacheRootOverride)
        ? Path.Combine(Path.GetTempPath(), "DroidForge", "app-icons")
        : cacheRootOverride;

    private readonly SemaphoreSlim _extractGate = new(2, 2);
    private readonly ConcurrentDictionary<string, byte[]> _memoryCache = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _memoryOrder = new();
    private readonly ConcurrentDictionary<string, byte> _negativeCache = new(StringComparer.Ordinal);

    public async Task<Result<byte[]>> GetPackageIconBytesAsync(
        string serial,
        AndroidPackageName packageName,
        string? baseApkPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(baseApkPath) || !RemotePath.TryCreate(baseApkPath, out var remoteApk))
        {
            return Result<byte[]>.Failure(ErrorCode.ValidationFailed, "Package APK path is unavailable.");
        }

        var device = deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, serial, StringComparison.Ordinal));
        if (device is null || device.Engine != DeviceEngine.Adb || device.Status != DeviceStatus.Online || device.Mode != DeviceMode.System)
        {
            return Result<byte[]>.Failure(ErrorCode.DeviceOffline, "Device is not online in ADB System mode.");
        }

        if (!DeviceSerial.TryCreate(serial, out var validatedSerial))
        {
            return Result<byte[]>.Failure(ErrorCode.InvalidArgument, "Invalid device serial.");
        }

        var cacheKey = $"{serial}|{packageName.Value}|{baseApkPath}";
        if (_memoryCache.TryGetValue(cacheKey, out var memBytes))
        {
            return Result<byte[]>.Success(memBytes);
        }

        if (_negativeCache.ContainsKey(cacheKey))
        {
            return Result<byte[]>.Failure(ErrorCode.CommandFailed, "No raster launcher icon found in APK.");
        }

        Directory.CreateDirectory(_iconCacheDir);
        var hash = ComputeShortHash(cacheKey);
        var diskCachePath = Path.Combine(_iconCacheDir, $"{packageName.Value}_{hash}.img");
        if (File.Exists(diskCachePath))
        {
            try
            {
                var diskBytes = await File.ReadAllBytesAsync(diskCachePath, cancellationToken).ConfigureAwait(false);
                if (diskBytes.Length > 0)
                {
                    CacheInMemory(cacheKey, diskBytes);
                    return Result<byte[]>.Success(diskBytes);
                }
            }
            catch
            {
            }
        }

        await _extractGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var tempApkPath = Path.Combine(_iconCacheDir, $"{Guid.NewGuid():N}.apk.part");
        try
        {
            if (_memoryCache.TryGetValue(cacheKey, out memBytes))
            {
                return Result<byte[]>.Success(memBytes);
            }

            var stat = await syncClient.StatAsync(validatedSerial.Value, remoteApk.Value, followSymlinks: true, cancellationToken).ConfigureAwait(false);
            if (!stat.IsSuccess || !stat.Value.Exists || !stat.Value.IsRegularFile)
            {
                _negativeCache.TryAdd(cacheKey, 1);
                return Result<byte[]>.Failure(ErrorCode.PermissionDenied, "APK is not readable over ADB Sync.");
            }

            if (stat.Value.Size <= 0 || stat.Value.Size > MaxApkBytesForIconExtraction)
            {
                _negativeCache.TryAdd(cacheKey, 1);
                return Result<byte[]>.Failure(ErrorCode.ValidationFailed, "APK size exceeds automatic icon extraction cap.");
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
                    return Result<byte[]>.Failure(recv.IsSuccess ? ErrorCode.CommandFailed : recv.Error.Code, "Failed to read APK.");
                }

                await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
                fs.Position = 0;

                var iconBytes = ExtractBestIconFromApkStream(fs);
                if (iconBytes is null || iconBytes.Length == 0)
                {
                    _negativeCache.TryAdd(cacheKey, 1);
                    return Result<byte[]>.Failure(ErrorCode.CommandFailed, "No raster launcher icon found in APK.");
                }

                try
                {
                    await File.WriteAllBytesAsync(diskCachePath, iconBytes, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                }

                CacheInMemory(cacheKey, iconBytes);
                return Result<byte[]>.Success(iconBytes);
            }
        }
        catch (OperationCanceledException)
        {
            return Result<byte[]>.Failure(ErrorCode.Cancelled, "App icon extraction cancelled.");
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "App icon extraction skipped for {Package}.", packageName.Value);
            _negativeCache.TryAdd(cacheKey, 1);
            return Result<byte[]>.Failure(ErrorCode.CommandFailed, ex.Message);
        }
        finally
        {
            TryDeleteQuietly(tempApkPath);
            _extractGate.Release();
        }
    }

    /// <summary>Extracts the highest-resolution raster launcher icon (.png/.webp) from an APK stream.</summary>
    public static byte[]? ExtractBestIconFromApkStream(Stream apkStream)
    {
        try
        {
            using var zip = new ZipArchive(apkStream, ZipArchiveMode.Read, leaveOpen: true);
            ZipArchiveEntry? bestEntry = null;
            var bestScore = int.MinValue;

            foreach (var entry in zip.Entries)
            {
                if (entry.Length <= 0 || entry.Length > 2 * 1024 * 1024)
                {
                    continue;
                }

                var name = entry.FullName;
                if (!name.StartsWith("res/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var isPng = name.EndsWith(".png", StringComparison.OrdinalIgnoreCase);
                var isWebp = name.EndsWith(".webp", StringComparison.OrdinalIgnoreCase);
                if (!isPng && !isWebp)
                {
                    continue;
                }

                var lower = name.ToLowerInvariant();
                if (!lower.Contains("mipmap") && !lower.Contains("launcher") && !lower.Contains("ic_app") && !lower.Contains("app_icon"))
                {
                    continue;
                }

                // Skip monochrome/notification/foreground-only shadows unless nothing better exists
                var score = 0;
                if (lower.Contains("ic_launcher_round")) score += 500;
                else if (lower.Contains("ic_launcher.")) score += 480;
                else if (lower.Contains("ic_launcher_foreground")) score += 320;
                else if (lower.Contains("ic_launcher")) score += 420;
                else if (lower.Contains("launcher")) score += 360;
                else if (lower.Contains("app_icon") || lower.Contains("ic_app")) score += 340;
                else if (lower.Contains("icon")) score += 220;
                else score += 100;

                if (lower.Contains("xxxhdpi")) score += 90;
                else if (lower.Contains("xxhdpi")) score += 80;
                else if (lower.Contains("xhdpi")) score += 65;
                else if (lower.Contains("hdpi")) score += 50;
                else if (lower.Contains("mdpi")) score += 30;

                if (lower.Contains("mipmap")) score += 40;
                if (isPng) score += 10;
                if (lower.Contains("background") || lower.Contains("monochrome")) score -= 200;

                if (score > bestScore)
                {
                    bestScore = score;
                    bestEntry = entry;
                }
            }

            if (bestEntry is null)
            {
                return null;
            }

            using var entryStream = bestEntry.Open();
            using var ms = new MemoryStream((int)bestEntry.Length);
            entryStream.CopyTo(ms);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private void CacheInMemory(string key, byte[] bytes)
    {
        if (_memoryCache.TryAdd(key, bytes))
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
