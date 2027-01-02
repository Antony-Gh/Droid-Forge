using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using Microsoft.Extensions.Logging;

namespace DroidForge.Application.Services;

/// <summary>
/// Application-layer service that safely stages remote Android files into a local preview cache
/// for opening with the host OS default viewer, and fetches bounded image bytes for UI thumbnails
/// over <see cref="IAdbSyncClient"/> without blocking directory navigation.
/// </summary>
public interface IRemoteFilePreviewService
{
    /// <summary>
    /// Downloads (or reuses a fresh cached copy of) a regular remote file into DroidForge's local preview cache
    /// so the host shell can open it cleanly.
    /// </summary>
    Task<Result<string>> StageFileForOpenAsync(
        string serial,
        RemotePath remotePath,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Fetches raw image bytes for thumbnail decoding with strict size caps, bounded concurrency,
    /// and in-memory caching.
    /// </summary>
    Task<Result<byte[]>> GetImageThumbnailBytesAsync(
        string serial,
        RemotePath remotePath,
        long knownSizeBytes,
        DateTimeOffset? modifiedAt,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Stages a bounded remote video file into the local preview cache so the host thumbnail extractor
    /// can decode a video frame without blocking directory navigation.
    /// </summary>
    Task<Result<string>> StageVideoForThumbnailAsync(
        string serial,
        RemotePath remotePath,
        long knownSizeBytes,
        DateTimeOffset? modifiedAt,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<string>.Failure(ErrorCode.CommandFailed, "Video thumbnail staging is not supported by this preview service."));
}

public sealed class RemoteFilePreviewService(
    IAdbSyncClient syncClient,
    IDeviceRegistry deviceRegistry,
    ILogger<RemoteFilePreviewService> logger,
    string? cacheRootOverride = null,
    long? maxDiskCacheBytes = null) : IRemoteFilePreviewService
{
    /// <summary>Maximum remote file size allowed for one-click preview/open staging (256 MiB).</summary>
    public const long MaxOpenFileBytes = 256L * 1024 * 1024;

    /// <summary>Maximum image file size fetched automatically for inline row thumbnails (16 MiB).</summary>
    public const long MaxThumbnailSourceBytes = 16L * 1024 * 1024;

    /// <summary>Maximum video file size fetched automatically for inline row thumbnails (64 MiB).</summary>
    public const long MaxVideoThumbnailSourceBytes = 64L * 1024 * 1024;

    /// <summary>Maximum cached thumbnail payloads retained in memory.</summary>
    public const int MaxCachedThumbnails = 180;

    /// <summary>Default maximum total disk bytes across open &amp; video-thumb preview caches (100 MiB).</summary>
    public const long DefaultMaxDiskCacheBytes = 100L * 1024 * 1024;

    private readonly string _cacheRoot = string.IsNullOrWhiteSpace(cacheRootOverride)
        ? Path.Combine(Path.GetTempPath(), "DroidForge", "preview-cache")
        : cacheRootOverride;

    private readonly long _maxDiskCacheBytes = maxDiskCacheBytes ?? DefaultMaxDiskCacheBytes;

    private readonly SemaphoreSlim _thumbnailGate = new(2, 2);
    private readonly ConcurrentDictionary<string, byte[]> _thumbnailCache = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _thumbnailOrder = new();

    public async Task<Result<string>> StageFileForOpenAsync(
        string serial,
        RemotePath remotePath,
        CancellationToken cancellationToken = default)
    {
        var ready = ValidateOnlineDevice(serial, out var validatedSerial);
        if (!ready.IsSuccess)
        {
            return Result<string>.Failure(ready.Error);
        }

        var statRes = await syncClient.StatAsync(validatedSerial, remotePath, followSymlinks: true, cancellationToken)
            .ConfigureAwait(false);
        if (!statRes.IsSuccess)
        {
            return Result<string>.Failure(statRes.Error);
        }

        var entry = statRes.Value;
        if (!entry.Exists)
        {
            return Result<string>.Failure(ErrorCode.CommandFailed, $"Remote file '{remotePath.Value}' no longer exists on the device.");
        }

        if (!entry.IsRegularFile)
        {
            return Result<string>.Failure(ErrorCode.ValidationFailed, $"'{remotePath.FileName}' is not a regular file and cannot be opened directly.");
        }

        if (entry.Size > MaxOpenFileBytes)
        {
            return Result<string>.Failure(
                ErrorCode.ValidationFailed,
                $"'{remotePath.FileName}' exceeds the 256 MiB direct-open limit. Use Download to save it to your computer first.");
        }

        var openCacheDir = Path.Combine(_cacheRoot, "open");
        Directory.CreateDirectory(openCacheDir);

        var keyHash = ComputeShortHash($"{serial}|{remotePath.Value}");
        var safeFileName = SanitizeHostFileName(remotePath.FileName);
        var targetPath = Path.Combine(openCacheDir, $"{keyHash}_{safeFileName}");

        if (File.Exists(targetPath))
        {
            try
            {
                var info = new FileInfo(targetPath);
                var freshEnough = entry.ModifiedAt is null
                    || info.LastWriteTimeUtc >= entry.ModifiedAt.Value.UtcDateTime.AddSeconds(-2);
                if (info.Length == entry.Size && freshEnough)
                {
                    DiskCacheEvictor.TouchLastAccessQuietly(targetPath);
                    return Result<string>.Success(targetPath);
                }
            }
            catch
            {
                // Fall through and restage cleanly.
            }
        }

        var partPath = $"{targetPath}.{Guid.NewGuid():N}.droidforge.part";
        try
        {
            await using (var fs = new FileStream(partPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                var recvRes = await syncClient.ReceiveFileAsync(
                    validatedSerial,
                    remotePath,
                    fs,
                    expectedTotalBytes: entry.Size,
                    progress: null,
                    cancellationToken).ConfigureAwait(false);

                if (!recvRes.IsSuccess)
                {
                    return Result<string>.Failure(recvRes.Error);
                }

                await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
                if (recvRes.Value != entry.Size)
                {
                    return Result<string>.Failure(
                        ErrorCode.VerificationFailed,
                        $"Preview transfer size mismatch for '{remotePath.FileName}' (received {recvRes.Value} of {entry.Size} bytes).");
                }
            }

            File.Move(partPath, targetPath, overwrite: true);
            if (entry.ModifiedAt is { } mtime)
            {
                try
                {
                    File.SetLastWriteTimeUtc(targetPath, mtime.UtcDateTime);
                }
                catch
                {
                    // Non-fatal timestamp preservation failure.
                }
            }

            DiskCacheEvictor.TouchLastAccessQuietly(targetPath);
            DiskCacheEvictor.EnforceMaxSize(_cacheRoot, _maxDiskCacheBytes, keepFilePath: targetPath);
            return Result<string>.Success(targetPath);
        }
        catch (OperationCanceledException)
        {
            return Result<string>.Failure(ErrorCode.Cancelled, "File open was cancelled.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to stage remote file {RemotePath} for preview.", remotePath.Value);
            return Result<string>.Failure(ErrorCode.CommandFailed, $"Could not stage '{remotePath.FileName}' for opening: {ex.Message}");
        }
        finally
        {
            TryDeleteQuietly(partPath);
        }
    }

    public async Task<Result<byte[]>> GetImageThumbnailBytesAsync(
        string serial,
        RemotePath remotePath,
        long knownSizeBytes,
        DateTimeOffset? modifiedAt,
        CancellationToken cancellationToken = default)
    {
        if (knownSizeBytes <= 0 || knownSizeBytes > MaxThumbnailSourceBytes)
        {
            return Result<byte[]>.Failure(ErrorCode.ValidationFailed, "Image size outside inline thumbnail bounds.");
        }

        var ready = ValidateOnlineDevice(serial, out var validatedSerial);
        if (!ready.IsSuccess)
        {
            return Result<byte[]>.Failure(ready.Error);
        }

        var cacheKey = $"{serial}|{remotePath.Value}|{knownSizeBytes}|{modifiedAt?.ToUnixTimeSeconds() ?? 0}";
        if (_thumbnailCache.TryGetValue(cacheKey, out var cached))
        {
            return Result<byte[]>.Success(cached);
        }

        await _thumbnailGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_thumbnailCache.TryGetValue(cacheKey, out cached))
            {
                return Result<byte[]>.Success(cached);
            }

            using var ms = new MemoryStream((int)Math.Min(knownSizeBytes, 512 * 1024));
            var recvRes = await syncClient.ReceiveFileAsync(
                validatedSerial,
                remotePath,
                ms,
                expectedTotalBytes: knownSizeBytes,
                progress: null,
                cancellationToken).ConfigureAwait(false);

            if (!recvRes.IsSuccess)
            {
                return Result<byte[]>.Failure(recvRes.Error);
            }

            if (ms.Length == 0 || ms.Length > MaxThumbnailSourceBytes)
            {
                return Result<byte[]>.Failure(ErrorCode.ValidationFailed, "Downloaded thumbnail payload out of bounds.");
            }

            var bytes = ms.ToArray();
            if (_thumbnailCache.TryAdd(cacheKey, bytes))
            {
                _thumbnailOrder.Enqueue(cacheKey);
                while (_thumbnailCache.Count > MaxCachedThumbnails && _thumbnailOrder.TryDequeue(out var oldest))
                {
                    _thumbnailCache.TryRemove(oldest, out _);
                }
            }

            return Result<byte[]>.Success(bytes);
        }
        catch (OperationCanceledException)
        {
            return Result<byte[]>.Failure(ErrorCode.Cancelled, "Thumbnail load cancelled.");
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Thumbnail fetch skipped for {RemotePath}.", remotePath.Value);
            return Result<byte[]>.Failure(ErrorCode.CommandFailed, ex.Message);
        }
        finally
        {
            _thumbnailGate.Release();
        }
    }

    public async Task<Result<string>> StageVideoForThumbnailAsync(
        string serial,
        RemotePath remotePath,
        long knownSizeBytes,
        DateTimeOffset? modifiedAt,
        CancellationToken cancellationToken = default)
    {
        if (knownSizeBytes <= 0 || knownSizeBytes > MaxVideoThumbnailSourceBytes)
        {
            return Result<string>.Failure(ErrorCode.ValidationFailed, "Video size outside inline thumbnail bounds.");
        }

        var ready = ValidateOnlineDevice(serial, out var validatedSerial);
        if (!ready.IsSuccess)
        {
            return Result<string>.Failure(ready.Error);
        }

        var cacheDir = Path.Combine(_cacheRoot, "video-thumbs");
        Directory.CreateDirectory(cacheDir);

        var keyHash = ComputeShortHash($"{serial}|{remotePath.Value}");
        var safeFileName = SanitizeHostFileName(remotePath.FileName);
        var targetPath = Path.Combine(cacheDir, $"{keyHash}_{safeFileName}");

        if (File.Exists(targetPath))
        {
            try
            {
                var info = new FileInfo(targetPath);
                var freshEnough = modifiedAt is null
                    || info.LastWriteTimeUtc >= modifiedAt.Value.UtcDateTime.AddSeconds(-2);
                if (info.Length == knownSizeBytes && freshEnough)
                {
                    return Result<string>.Success(targetPath);
                }
            }
            catch
            {
            }
        }

        await _thumbnailGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var partPath = $"{targetPath}.{Guid.NewGuid():N}.droidforge.part";
        try
        {
            if (File.Exists(targetPath))
            {
                var info = new FileInfo(targetPath);
                if (info.Length == knownSizeBytes)
                {
                    return Result<string>.Success(targetPath);
                }
            }

            await using (var fs = new FileStream(partPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                var recvRes = await syncClient.ReceiveFileAsync(
                    validatedSerial,
                    remotePath,
                    fs,
                    expectedTotalBytes: knownSizeBytes,
                    progress: null,
                    cancellationToken).ConfigureAwait(false);

                if (!recvRes.IsSuccess)
                {
                    return Result<string>.Failure(recvRes.Error);
                }

                await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
                if (recvRes.Value <= 0)
                {
                    return Result<string>.Failure(ErrorCode.VerificationFailed, "Downloaded video thumbnail source was empty.");
                }
            }

            File.Move(partPath, targetPath, overwrite: true);
            if (modifiedAt is { } mtime)
            {
                try { File.SetLastWriteTimeUtc(targetPath, mtime.UtcDateTime); } catch { }
            }

            DiskCacheEvictor.TouchLastAccessQuietly(targetPath);
            DiskCacheEvictor.EnforceMaxSize(_cacheRoot, _maxDiskCacheBytes, keepFilePath: targetPath);
            return Result<string>.Success(targetPath);
        }
        catch (OperationCanceledException)
        {
            return Result<string>.Failure(ErrorCode.Cancelled, "Video thumbnail load cancelled.");
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Video thumbnail staging skipped for {RemotePath}.", remotePath.Value);
            return Result<string>.Failure(ErrorCode.CommandFailed, ex.Message);
        }
        finally
        {
            TryDeleteQuietly(partPath);
            _thumbnailGate.Release();
        }
    }

    private Result ValidateOnlineDevice(string serial, out DeviceSerial validatedSerial)
    {
        validatedSerial = default;
        if (!DeviceSerial.TryCreate(serial, out var parsed))
        {
            return Result.Failure(ErrorCode.InvalidArgument, "Invalid target device serial.");
        }

        validatedSerial = parsed.Value;
        var device = deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, serial, StringComparison.Ordinal));
        if (device is null || device.Engine != DeviceEngine.Adb || device.Status != DeviceStatus.Online || device.Mode != DeviceMode.System)
        {
            return Result.Failure(ErrorCode.DeviceOffline, "Target device is not online in ADB System mode.");
        }

        return Result.Success();
    }

    private static string ComputeShortHash(string input) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)))[..16];

    private static string SanitizeHostFileName(string fileName)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(fileName.Length);
        foreach (var ch in fileName)
        {
            sb.Append(Array.IndexOf(invalid, ch) >= 0 ? '_' : ch);
        }

        var sanitized = sb.ToString().Trim();
        return string.IsNullOrWhiteSpace(sanitized) ? "preview.bin" : sanitized;
    }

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
            // Ignore best-effort temp cleanup failures.
        }
    }
}
