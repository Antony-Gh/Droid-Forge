using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Core.Interfaces;

/// <summary>
/// Strictly allowlisted root maintenance client built on explicit, typed operations.
/// Never exposes arbitrary raw <c>su -c</c> command execution.
/// </summary>
public interface IRootMaintenanceClient
{
    /// <summary>
    /// Non-intrusively checks whether <c>su</c>, Magisk, KernelSU (<c>ksud</c>), or APatch binaries/markers
    /// exist on the device without invoking <c>su</c> or triggering a superuser approval popup.
    /// </summary>
    Task<Result<RootCapabilities>> ProbeNonIntrusiveAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Explicitly runs <c>su -c id</c> and <c>getenforce</c> on user request to confirm root access
    /// and detect active Magisk/KernelSU versions.
    /// </summary>
    Task<Result<RootCapabilities>> VerifySuIdAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default);

    Task<Result<IReadOnlyList<RootModuleInfo>>> ListModulesAsync(
        DeviceSerial serial,
        string? suBinaryPath = null,
        CancellationToken cancellationToken = default);

    Task<Result> SetModuleEnabledAsync(
        DeviceSerial serial,
        string moduleId,
        bool enabled,
        string? suBinaryPath = null,
        CancellationToken cancellationToken = default);

    Task<Result> SetModulePendingRemoveAsync(
        DeviceSerial serial,
        string moduleId,
        bool pendingRemove,
        string? suBinaryPath = null,
        CancellationToken cancellationToken = default);

    Task<Result<string>> InstallModuleZipAsync(
        DeviceSerial serial,
        string localZipPath,
        RootProvider providerHint,
        string? suBinaryPath = null,
        CancellationToken cancellationToken = default);

    Task<Result<RootPartitionDumpResult>> ExtractPartitionImageAsync(
        DeviceSerial serial,
        RootPartitionTarget target,
        string localDestinationDirectory,
        string? suBinaryPath = null,
        CancellationToken cancellationToken = default);

    Task<Result<RootAppBackupResult>> BackupAppAndPrivateDataAsync(
        DeviceSerial serial,
        AndroidPackageName packageName,
        string localDestinationRootDirectory,
        string? suBinaryPath = null,
        CancellationToken cancellationToken = default);

    Task<Result<RootAppRestoreResult>> RestoreAppAndPrivateDataAsync(
        DeviceSerial serial,
        string backupDirectory,
        bool restoreApk,
        string? suBinaryPath = null,
        CancellationToken cancellationToken = default);

    Task<Result<IReadOnlyList<AdbSyncEntry>>> ListRootDirectoryAsync(
        DeviceSerial serial,
        RemotePath path,
        string? suBinaryPath = null,
        CancellationToken cancellationToken = default);

    Task<Result<byte[]>> ReadRootFileBytesAsync(
        DeviceSerial serial,
        RemotePath path,
        int maxBytes,
        string? suBinaryPath = null,
        CancellationToken cancellationToken = default);

    Task<Result> RootCreateDirectoryAsync(
        DeviceSerial serial,
        RemotePath path,
        string? suBinaryPath = null,
        CancellationToken cancellationToken = default);

    Task<Result> RootRenameAsync(
        DeviceSerial serial,
        RemotePath sourcePath,
        RemotePath destinationPath,
        string? suBinaryPath = null,
        CancellationToken cancellationToken = default);

    Task<Result> RootDeleteAsync(
        DeviceSerial serial,
        RemotePath path,
        bool recursive,
        string? suBinaryPath = null,
        CancellationToken cancellationToken = default);

    Task<Result<string>> CaptureKernelDmesgAsync(
        DeviceSerial serial,
        string? suBinaryPath = null,
        CancellationToken cancellationToken = default);

    Task<Result<RootSecurityDiagnostics>> InspectSecurityAndBootDiagnosticsAsync(
        DeviceSerial serial,
        string? suBinaryPath = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<RootSecurityDiagnostics>.Failure(
            DroidForge.Core.Enums.ErrorCode.CommandFailed,
            "Zygisk / AVB / boot-slot inspection is not implemented on this root maintenance client."));
}
