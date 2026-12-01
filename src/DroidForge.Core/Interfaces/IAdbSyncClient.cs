using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Core.Interfaces;

/// <summary>
/// Isolated, binary-protocol ADB Sync client (<c>STAT</c>/<c>STA2</c>/<c>LST2</c>/<c>LIST</c>/<c>LIS2</c>/<c>SEND</c>/<c>RECV</c>)
/// communicating with the local ADB daemon over loopback without invoking human-readable <c>adb shell ls</c>.
/// </summary>
public interface IAdbSyncClient
{
    /// <summary>
    /// Queries <c>host-serial:&lt;serial&gt;:features</c> on the connected ADB daemon to negotiate
    /// which ADB Sync protocol extensions (<c>stat_v2</c>, <c>ls_v2</c>, <c>sendrecv_v2</c>) the device supports.
    /// </summary>
    Task<Result<AdbSyncCapabilities>> GetCapabilitiesAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Inspects metadata for a single remote path using <c>STA2</c>/<c>LST2</c> when negotiated,
    /// falling back to v1 <c>STAT</c> when <c>stat_v2</c> is not supported.
    /// </summary>
    Task<Result<AdbSyncEntry>> StatAsync(
        DeviceSerial serial,
        RemotePath path,
        bool followSymlinks = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists directory entries using <c>LIS2</c> (<c>DNT2</c>) when negotiated, falling back to v1
    /// <c>LIST</c> (<c>DENT</c>) when <c>ls_v2</c> is not supported. Filters out <c>.</c> and <c>..</c>.
    /// </summary>
    Task<Result<IReadOnlyList<AdbSyncEntry>>> ListDirectoryAsync(
        DeviceSerial serial,
        RemotePath path,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists directory entries while preserving whether <c>adbd</c> emitted any raw <c>DENT</c>/<c>DNT2</c>
    /// packets (including <c>.</c> and <c>..</c>) prior to <c>DONE</c>, enabling detection of silent
    /// <c>opendir()</c> <c>EACCES</c>/SELinux denials on POSIX mounts.
    /// </summary>
    async Task<Result<AdbSyncDirectoryListing>> ListDirectoryWithMetadataAsync(
        DeviceSerial serial,
        RemotePath path,
        CancellationToken cancellationToken = default)
    {
        var result = await ListDirectoryAsync(serial, path, cancellationToken).ConfigureAwait(false);
        return result.IsSuccess
            ? Result<AdbSyncDirectoryListing>.Success(
                new AdbSyncDirectoryListing(result.Value, SawAnyRawEntry: result.Value.Count > 0 ? true : null))
            : Result<AdbSyncDirectoryListing>.Failure(result.Error);
    }

    /// <summary>
    /// Uploads bytes from <paramref name="localSource"/> to <paramref name="remoteDestination"/> via ADB Sync <c>SEND</c>
    /// using bounded 64 KiB <c>DATA</c> chunks, reporting progress and honoring cancellation.
    /// </summary>
    Task<Result<long>> SendFileAsync(
        DeviceSerial serial,
        Stream localSource,
        long? totalBytes,
        RemotePath remoteDestination,
        uint unixMode = 0x81A4, // 0100644 (regular file, rw-r--r--)
        DateTimeOffset? modifiedAt = null,
        IProgress<TransferProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Downloads bytes from <paramref name="remoteSource"/> into <paramref name="localDestination"/> via ADB Sync <c>RECV</c>,
    /// reporting progress and honoring cancellation.
    /// </summary>
    Task<Result<long>> ReceiveFileAsync(
        DeviceSerial serial,
        RemotePath remoteSource,
        Stream localDestination,
        long? expectedTotalBytes = null,
        IProgress<TransferProgress>? progress = null,
        CancellationToken cancellationToken = default);
}
