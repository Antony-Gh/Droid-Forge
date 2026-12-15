using DroidForge.Core.Results;

namespace DroidForge.Core.Interfaces;

public sealed record FfmpegReleaseDescriptor(
    string Version,
    string DownloadUrl,
    string Sha256Hex,
    string LicenseSummary);

public sealed record FfmpegStatusInfo(
    bool IsAvailable,
    string? ExecutablePath,
    string SourceDescription);

/// <summary>
/// Discovers or downloads user-consented LGPL-2.1 FFmpeg binaries on demand without committing
/// copyleft native binaries into DroidForge's repository (ADR-003).
/// </summary>
public interface IFfmpegToolManager
{
    string InstallDirectory { get; }

    FfmpegStatusInfo DetectInstalled();

    Task<Result<FfmpegStatusInfo>> DownloadAndInstallAsync(
        bool lgplLicenseAccepted,
        FfmpegReleaseDescriptor release,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default);
}
