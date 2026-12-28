using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Core.Interfaces;

/// <summary>
/// Legitimate Samsung diagnostics &amp; Download-Mode (Odin / Heimdall) flashing client.
/// Strictly excludes FRP bypasses, lock-screen removal, or security-control circumvention.
/// </summary>
public interface ISamsungDownloadFlashClient
{
    Task<Result<SamsungDeviceDiagnostics>> ReadSamsungAdbDiagnosticsAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default);

    Task<Result> RebootToDownloadModeAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default);

    Task<Result<SamsungDownloadDeviceInfo>> DetectDownloadModeDeviceAsync(
        CancellationToken cancellationToken = default);

    Task<Result<string>> ReadPitAsync(
        string? outputPitPath = null,
        CancellationToken cancellationToken = default);

    Task<Result<string>> FlashOdinPartitionsAsync(
        IReadOnlyDictionary<string, string> partitionImagePaths,
        string? pitPath = null,
        bool noReboot = false,
        CancellationToken cancellationToken = default);
}
