using System.IO.Compression;
using System.Security.Cryptography;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Results;
using DroidForge.Platform.Abstractions;
using Microsoft.Extensions.Logging;

namespace DroidForge.Infrastructure.Mirror;

/// <summary>
/// Cross-platform detector and SHA-256-verified on-demand installer for LGPL-2.1 FFmpeg binaries.
/// Never bundles FFmpeg inside DroidForge and refuses any install without explicit LGPL notice
/// acceptance and a verified 64-hex SHA-256 archive checksum.
/// </summary>
public sealed class FfmpegToolManager : IFfmpegToolManager, IDisposable
{
    public const long MaxArchiveSizeBytes = 512L * 1024 * 1024;
    public const int MaxZipEntries = 1024;

    private readonly IPlatformService _platformService;
    private readonly ILogger<FfmpegToolManager> _logger;
    private readonly HttpClient _httpClient;

    public FfmpegToolManager(
        IPlatformService platformService,
        ILogger<FfmpegToolManager> logger,
        HttpMessageHandler? httpMessageHandler = null)
    {
        _platformService = platformService ?? throw new ArgumentNullException(nameof(platformService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _httpClient = httpMessageHandler is not null
            ? new HttpClient(httpMessageHandler, disposeHandler: false)
            : new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }, disposeHandler: true);
        _httpClient.Timeout = TimeSpan.FromMinutes(5);
    }

    public string InstallDirectory => Path.Combine(_platformService.ApplicationDataDirectory, "tools", "ffmpeg");

    public FfmpegStatusInfo DetectInstalled()
    {
        var exeName = _platformService.GetExecutableFileName("ffmpeg");

        var localCandidate = Path.Combine(InstallDirectory, exeName);
        if (File.Exists(localCandidate))
        {
            return new FfmpegStatusInfo(true, localCandidate, "DroidForge Managed LGPL FFmpeg");
        }

        foreach (var location in _platformService.GetToolSearchLocations(ToolKind.Ffmpeg))
        {
            try
            {
                var candidate = Path.Combine(location.Directory, exeName);
                if (File.Exists(candidate))
                {
                    return new FfmpegStatusInfo(true, candidate, $"Host {location.Source}");
                }
            }
            catch
            {
            }
        }

        return new FfmpegStatusInfo(false, null, "Not installed (optional on-demand LGPL download)");
    }

    public async Task<Result<FfmpegStatusInfo>> DownloadAndInstallAsync(
        bool lgplLicenseAccepted,
        FfmpegReleaseDescriptor release,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(release);

        if (!lgplLicenseAccepted)
        {
            return Result<FfmpegStatusInfo>.Failure(
                ErrorCode.ConfirmationDeclined,
                "Explicit acceptance of the LGPL-2.1 FFmpeg license notice is required before downloading.");
        }

        if (!Uri.TryCreate(release.DownloadUrl, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return Result<FfmpegStatusInfo>.Failure(
                ErrorCode.ValidationFailed,
                "FFmpeg download URL must be a valid HTTPS endpoint.");
        }

        var expectedSha = NormalizeSha256(release.Sha256Hex);
        if (expectedSha is null)
        {
            return Result<FfmpegStatusInfo>.Failure(
                ErrorCode.ValidationFailed,
                "FFmpeg download requires an explicit 64-character SHA-256 checksum.");
        }

        var toolsRoot = Path.Combine(_platformService.ApplicationDataDirectory, "tools");
        Directory.CreateDirectory(toolsRoot);

        var tempArchive = Path.Combine(toolsRoot, $"ffmpeg-{Guid.NewGuid():N}.zip.tmp");
        var stagingDir = Path.Combine(toolsRoot, $"ffmpeg-stage-{Guid.NewGuid():N}");
        var backupDir = Path.Combine(toolsRoot, $"ffmpeg-backup-{Guid.NewGuid():N}");

        try
        {
            progress?.Report($"Downloading LGPL FFmpeg {release.Version}...");
            using (var resp = await _httpClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
            {
                if (!resp.IsSuccessStatusCode)
                {
                    return Result<FfmpegStatusInfo>.Failure(
                        ErrorCode.CommandFailed,
                        $"FFmpeg download failed with HTTP {(int)resp.StatusCode}.");
                }

                if (resp.Content.Headers.ContentLength is { } len && len > MaxArchiveSizeBytes)
                {
                    return Result<FfmpegStatusInfo>.Failure(ErrorCode.ValidationFailed, "FFmpeg archive exceeds 512 MiB limit.");
                }

                await using var netStream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using var fileStream = new FileStream(tempArchive, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true);
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

                var expectedBytes = resp.Content.Headers.ContentLength;
                var buffer = new byte[65536];
                long total = 0;
                long lastReportedBytes = -1;
                int lastReportedPercent = -1;
                int read;
                while ((read = await netStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > MaxArchiveSizeBytes)
                    {
                        return Result<FfmpegStatusInfo>.Failure(ErrorCode.ValidationFailed, "FFmpeg archive stream exceeded 512 MiB limit.");
                    }

                    sha.AppendData(buffer.AsSpan(0, read));
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);

                    if (expectedBytes is > 0)
                    {
                        var pct = (int)Math.Clamp((total * 95L) / expectedBytes.Value, 0, 95);
                        if (pct != lastReportedPercent && (pct >= lastReportedPercent + 2 || total == expectedBytes.Value))
                        {
                            lastReportedPercent = pct;
                            progress?.Report(
                                $"Downloading LGPL FFmpeg {release.Version}... {pct}% ({total / (1024.0 * 1024.0):F1} / {expectedBytes.Value / (1024.0 * 1024.0):F1} MB)");
                        }
                    }
                    else if (total - lastReportedBytes >= 512 * 1024)
                    {
                        lastReportedBytes = total;
                        progress?.Report($"Downloading LGPL FFmpeg {release.Version}... ({total / (1024.0 * 1024.0):F1} MB)");
                    }
                }

                progress?.Report($"Verifying SHA-256 checksum... 96%");
                var actualSha = Convert.ToHexString(sha.GetCurrentHash()).ToLowerInvariant();
                if (!string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
                {
                    return Result<FfmpegStatusInfo>.Failure(
                        ErrorCode.VerificationFailed,
                        $"FFmpeg archive SHA-256 verification failed (expected {expectedSha}, observed {actualSha}).");
                }
            }

            progress?.Report("Extracting verified FFmpeg archive safely... 98%");
            Directory.CreateDirectory(stagingDir);
            var canonicalStage = Path.GetFullPath(stagingDir) + Path.DirectorySeparatorChar;
            var exeName = _platformService.GetExecutableFileName("ffmpeg");
            string? stagedExe = null;

            using (var zip = ZipFile.OpenRead(tempArchive))
            {
                if (zip.Entries.Count > MaxZipEntries)
                {
                    return Result<FfmpegStatusInfo>.Failure(ErrorCode.ValidationFailed, "FFmpeg archive exceeds maximum entry count.");
                }

                foreach (var entry in zip.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name))
                    {
                        continue;
                    }

                    var destPath = Path.GetFullPath(Path.Combine(stagingDir, entry.FullName));
                    if (!destPath.StartsWith(canonicalStage, StringComparison.OrdinalIgnoreCase))
                    {
                        return Result<FfmpegStatusInfo>.Failure(ErrorCode.ValidationFailed, "FFmpeg archive contains unsafe path traversal entry.");
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                    entry.ExtractToFile(destPath, overwrite: true);

                    if (string.Equals(Path.GetFileName(destPath), exeName, StringComparison.OrdinalIgnoreCase))
                    {
                        stagedExe = destPath;
                    }
                }
            }

            if (stagedExe is null || !File.Exists(stagedExe))
            {
                return Result<FfmpegStatusInfo>.Failure(
                    ErrorCode.ToolInvalid,
                    $"Verified archive did not contain '{exeName}'.");
            }

            // Normalize staged executable at root of InstallDirectory if nested under archive folder.
            var normalizedDir = Path.GetDirectoryName(stagedExe)!;
            var swapSource = string.Equals(Path.GetFullPath(normalizedDir), Path.GetFullPath(stagingDir), StringComparison.OrdinalIgnoreCase)
                ? stagingDir
                : normalizedDir;

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    Path.Combine(swapSource, exeName),
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                    | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }

            if (Directory.Exists(InstallDirectory))
            {
                Directory.Move(InstallDirectory, backupDir);
            }

            Directory.Move(swapSource, InstallDirectory);
            TryDeleteDirectory(backupDir);

            var finalExe = Path.Combine(InstallDirectory, exeName);
            _logger.LogInformation("Installed verified LGPL FFmpeg {Version} to {Path}.", release.Version, finalExe);
            return Result<FfmpegStatusInfo>.Success(new FfmpegStatusInfo(true, finalExe, $"DroidForge Managed LGPL FFmpeg {release.Version}"));
        }
        catch (OperationCanceledException)
        {
            return Result<FfmpegStatusInfo>.Failure(ErrorCode.Cancelled, "FFmpeg installation cancelled.");
        }
        catch (Exception ex)
        {
            if (!Directory.Exists(InstallDirectory) && Directory.Exists(backupDir))
            {
                try
                {
                    Directory.Move(backupDir, InstallDirectory);
                }
                catch
                {
                }
            }

            _logger.LogWarning(ex, "FFmpeg installation failed.");
            return Result<FfmpegStatusInfo>.Failure(ErrorCode.StorageError, $"FFmpeg installation failed: {ex.Message}");
        }
        finally
        {
            TryDeleteFile(tempArchive);
            TryDeleteDirectory(stagingDir);
            TryDeleteDirectory(backupDir);
        }
    }

    private static string? NormalizeSha256(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        return trimmed.Length == 64 && trimmed.All(Uri.IsHexDigit) ? trimmed.ToLowerInvariant() : null;
    }

    private static void TryDeleteFile(string path)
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

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }

    public void Dispose() => _httpClient.Dispose();
}
