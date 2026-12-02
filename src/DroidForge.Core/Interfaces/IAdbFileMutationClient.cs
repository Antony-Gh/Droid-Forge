using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Core.Interfaces;

/// <summary>
/// Narrowly scoped, allowlisted adapter for Android filesystem mount inspection and safe remote mutations
/// (<c>mkdir</c>, <c>mv -n</c>, <c>rm -f</c>, <c>rm -rf</c>).
/// Browsing and file transfers MUST use <see cref="IAdbSyncClient"/> rather than shell commands.
/// </summary>
public interface IAdbFileMutationClient
{
    /// <summary>Reads <c>/proc/mounts</c> (with fallback to <c>mount</c>) to determine mount restrictions.</summary>
    Task<Result<IReadOnlyList<StorageMountInfo>>> GetMountsAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default);

    /// <summary>Creates a directory via <c>mkdir -p</c> after validating <see cref="RemotePath"/> and protected roots.</summary>
    Task<Result> CreateDirectoryAsync(
        DeviceSerial serial,
        RemotePath path,
        CancellationToken cancellationToken = default);

    /// <summary>Renames or moves a single item via no-clobber <c>mv -n</c>.</summary>
    Task<Result> RenameAsync(
        DeviceSerial serial,
        RemotePath sourcePath,
        RemotePath destinationPath,
        CancellationToken cancellationToken = default);

    /// <summary>Creates an empty regular file via <c>touch</c> after validating <see cref="RemotePath"/> and protected roots.</summary>
    Task<Result> CreateFileAsync(
        DeviceSerial serial,
        RemotePath path,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result.Failure(Enums.ErrorCode.CommandFailed, "CreateFileAsync is not implemented by this mutation adapter."));

    /// <summary>Copies a file or directory recursively via <c>cp -R</c> after validating paths and protected roots.</summary>
    Task<Result> CopyAsync(
        DeviceSerial serial,
        RemotePath sourcePath,
        RemotePath destinationPath,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result.Failure(Enums.ErrorCode.CommandFailed, "CopyAsync is not implemented by this mutation adapter."));

    /// <summary>Deletes a single regular file or symbolic link via <c>rm -f</c>.</summary>
    Task<Result> DeleteFileAsync(
        DeviceSerial serial,
        RemotePath path,
        CancellationToken cancellationToken = default);

    /// <summary>Recursively deletes a non-protected directory via <c>rm -rf</c>.</summary>
    Task<Result> DeleteDirectoryAsync(
        DeviceSerial serial,
        RemotePath path,
        CancellationToken cancellationToken = default);
}
