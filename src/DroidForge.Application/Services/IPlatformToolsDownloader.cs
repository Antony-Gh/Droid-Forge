using DroidForge.Core.Results;

namespace DroidForge.Application.Services;

public sealed record PlatformToolsReleaseInfo(
    string Version,
    string DownloadUrl,
    long ExpectedSizeBytes,
    string ExpectedChecksumHex,
    string ChecksumAlgorithm);

public sealed record PlatformToolsInstallResult(
    string InstallDirectory,
    string AdbPath,
    string FastbootPath,
    string ArchiveSha256Hex,
    string Version);

/// <summary>
/// Guided, checksum-verified downloader for Google's official Android SDK Platform-Tools.
/// Always requires explicit acceptance of the Android SDK License Terms before downloading.
/// </summary>
public interface IPlatformToolsDownloader
{
    string InstallDirectory { get; }

    Task<Result<PlatformToolsReleaseInfo>> FetchLatestManifestAsync(CancellationToken cancellationToken = default);

    Task<Result<PlatformToolsInstallResult>> DownloadAndInstallAsync(
        bool androidSdkLicenseAccepted,
        PlatformToolsReleaseInfo? expectedManifest = null,
        string? explicitExpectedSha256Hex = null,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default);
}
