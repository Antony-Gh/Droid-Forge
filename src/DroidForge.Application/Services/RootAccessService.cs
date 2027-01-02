using System.Collections.Concurrent;
using DroidForge.Application.Operations;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Application.Services;

public interface IRootAccessService
{
    event EventHandler<RootCapabilities>? CapabilitiesChanged;

    RootCapabilities? GetCachedCapabilities(string serial);

    Task<Result<RootCapabilities>> ProbeCapabilitiesAsync(
        string serial,
        CancellationToken cancellationToken = default);

    Task<Result<RootCapabilities>> VerifyRootAccessAsync(
        string serial,
        CancellationToken cancellationToken = default);

    Task<Result<IReadOnlyList<RootModuleInfo>>> ListModulesAsync(
        string serial,
        CancellationToken cancellationToken = default);

    Task<Result> SetModuleEnabledAsync(
        string serial,
        string moduleId,
        bool enabled,
        bool isAdvancedMode,
        CancellationToken cancellationToken = default);

    Task<Result> SetModulePendingRemoveAsync(
        string serial,
        string moduleId,
        bool pendingRemove,
        bool isAdvancedMode,
        CancellationToken cancellationToken = default);

    Task<Result<string>> InstallModuleZipAsync(
        string serial,
        string localZipPath,
        bool isAdvancedMode,
        CancellationToken cancellationToken = default);

    Task<Result<RootPartitionDumpResult>> ExtractPartitionImageAsync(
        string serial,
        RootPartitionTarget target,
        string localDestinationDirectory,
        bool isAdvancedMode,
        CancellationToken cancellationToken = default);

    Task<Result<RootAppBackupResult>> BackupAppAndPrivateDataAsync(
        string serial,
        string packageName,
        string localDestinationRootDirectory,
        bool isAdvancedMode,
        CancellationToken cancellationToken = default);

    Task<Result<RootAppRestoreResult>> RestoreAppAndPrivateDataAsync(
        string serial,
        string backupDirectory,
        bool restoreApk,
        bool isAdvancedMode,
        CancellationToken cancellationToken = default);

    Task<Result<IReadOnlyList<AdbSyncEntry>>> ListRootDirectoryAsync(
        string serial,
        RemotePath path,
        bool isAdvancedMode,
        CancellationToken cancellationToken = default);

    Task<Result<byte[]>> ReadRootFileBytesAsync(
        string serial,
        RemotePath path,
        int maxBytes,
        bool isAdvancedMode,
        CancellationToken cancellationToken = default);

    Task<Result> RootCreateDirectoryAsync(
        string serial,
        RemotePath path,
        bool isAdvancedMode,
        CancellationToken cancellationToken = default);

    Task<Result> RootRenameAsync(
        string serial,
        RemotePath sourcePath,
        RemotePath destinationPath,
        bool isAdvancedMode,
        CancellationToken cancellationToken = default);

    Task<Result> RootDeleteAsync(
        string serial,
        RemotePath path,
        bool recursive,
        bool isAdvancedMode,
        CancellationToken cancellationToken = default);

    Task<Result<int>> RootDeleteBatchAsync(
        string serial,
        IReadOnlyList<(RemotePath Path, bool Recursive)> targets,
        bool isAdvancedMode,
        CancellationToken cancellationToken = default) =>
        RootDeleteBatchFallbackAsync(serial, targets, isAdvancedMode, cancellationToken);

    private async Task<Result<int>> RootDeleteBatchFallbackAsync(
        string serial,
        IReadOnlyList<(RemotePath Path, bool Recursive)> targets,
        bool isAdvancedMode,
        CancellationToken cancellationToken)
    {
        var deleted = 0;
        foreach (var (path, recursive) in targets)
        {
            var r = await RootDeleteAsync(serial, path, recursive, isAdvancedMode, cancellationToken).ConfigureAwait(false);
            if (!r.IsSuccess) return Result<int>.Failure(r.Error);
            deleted++;
        }

        return Result<int>.Success(deleted);
    }

    Task<Result<KernelDmesgCaptureResult>> CaptureKernelDmesgAsync(
        string serial,
        bool applyPrivacyRedaction = true,
        CancellationToken cancellationToken = default);

    Task<Result<RootAppPrivateFilesListing>> InspectAppPrivateFilesAsync(
        string serial,
        string packageName,
        bool isAdvancedMode,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<RootAppPrivateFilesListing>.Failure(ErrorCode.CommandFailed, "Private app inspection is not implemented on this root provider."));

    Task<Result<RootSharedPrefFilePreview>> ReadAppSharedPrefsFileAsync(
        string serial,
        RemotePath filePath,
        bool isAdvancedMode,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<RootSharedPrefFilePreview>.Failure(ErrorCode.CommandFailed, "SharedPreferences preview is not implemented on this root provider."));

    Task<Result<RootSqliteDbPreview>> ReadAppSqlitePreviewAsync(
        string serial,
        RemotePath filePath,
        bool isAdvancedMode,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<RootSqliteDbPreview>.Failure(ErrorCode.CommandFailed, "SQLite schema preview is not implemented on this root provider."));

    Task<Result<RootSecurityDiagnostics>> InspectSecurityAndBootDiagnosticsAsync(
        string serial,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<RootSecurityDiagnostics>.Failure(ErrorCode.CommandFailed, "Zygisk / AVB / boot-slot inspection is not implemented on this root provider."));
}

public sealed class RootAccessService : IRootAccessService, IDisposable
{
    private readonly IRootMaintenanceClient _rootClient;
    private readonly IDeviceRegistry _deviceRegistry;
    private readonly IOperationEngine _operationEngine;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, RootCapabilities> _cache = new(StringComparer.Ordinal);
    private bool _disposed;

    public RootAccessService(
        IRootMaintenanceClient rootClient,
        IDeviceRegistry deviceRegistry,
        IOperationEngine operationEngine,
        TimeProvider timeProvider)
    {
        _rootClient = rootClient;
        _deviceRegistry = deviceRegistry;
        _operationEngine = operationEngine;
        _timeProvider = timeProvider;
        _deviceRegistry.StateChanged += OnDeviceRegistryStateChanged;
    }

    private IRootMaintenanceClient rootClient => _rootClient;
    private IDeviceRegistry deviceRegistry => _deviceRegistry;
    private IOperationEngine operationEngine => _operationEngine;
    private TimeProvider timeProvider => _timeProvider;

    public event EventHandler<RootCapabilities>? CapabilitiesChanged;

    public RootCapabilities? GetCachedCapabilities(string serial) =>
        !string.IsNullOrWhiteSpace(serial) && _cache.TryGetValue(serial, out var caps) ? caps : null;

    public async Task<Result<RootCapabilities>> ProbeCapabilitiesAsync(
        string serial,
        CancellationToken cancellationToken = default)
    {
        var ready = ValidateOnlineSystemDevice(serial, out var validatedSerial, out _);
        if (!ready.IsSuccess)
        {
            return Result<RootCapabilities>.Failure(ready.Error);
        }

        var res = await rootClient.ProbeNonIntrusiveAsync(validatedSerial, cancellationToken).ConfigureAwait(false);
        if (res.IsSuccess)
        {
            // Preserve prior explicit grant state within same session if su path hasn't disappeared.
            var merged = res.Value;
            if (_cache.TryGetValue(validatedSerial.Value, out var prev) && prev.IsRootGranted && merged.IsSuBinaryPresent)
            {
                merged = prev with { SelinuxMode = merged.SelinuxMode ?? prev.SelinuxMode, CheckedAt = merged.CheckedAt };
            }

            _cache[validatedSerial.Value] = merged;
            CapabilitiesChanged?.Invoke(this, merged);
            return Result<RootCapabilities>.Success(merged);
        }

        return res;
    }

    public async Task<Result<RootCapabilities>> VerifyRootAccessAsync(
        string serial,
        CancellationToken cancellationToken = default)
    {
        var ready = ValidateOnlineSystemDevice(serial, out var validatedSerial, out var device);
        if (!ready.IsSuccess)
        {
            return Result<RootCapabilities>.Failure(ready.Error);
        }

        var def = new OperationDefinition<RootCapabilities>
        {
            Name = $"Verify root access (su -c id) on {device!.DisplayName}",
            Category = OperationCategory.Maintenance,
            Risk = RiskLevel.Low,
            DeviceSerial = validatedSerial.Value,
            LockMode = DeviceLockMode.Shared,
            Confirmation = new ConfirmationRequest
            {
                Title = "Verify Root Access on Device?",
                Message = $"DroidForge will run 'su -c id' on {device.DisplayName} to verify superuser privileges. Accept the Magisk/KernelSU prompt on the phone screen if shown.",
                Risk = RiskLevel.Low,
                DataLossPossible = false,
                ConfirmButtonText = "Verify Root Access",
                DeviceSerial = validatedSerial.Value,
                DeviceName = device.DisplayName,
                Details = ["Runs allowlisted 'su -c id', 'getenforce', and Magisk/KernelSU version check."],
            },
            ExecuteAsync = async ctx =>
            {
                var verifyRes = await rootClient.VerifySuIdAsync(validatedSerial, ctx.CancellationToken).ConfigureAwait(false);
                if (verifyRes.IsSuccess)
                {
                    _cache[validatedSerial.Value] = verifyRes.Value;
                    CapabilitiesChanged?.Invoke(this, verifyRes.Value);
                }
                else
                {
                    ObserveCommandFailure(validatedSerial.Value, verifyRes.Error);
                }
                return verifyRes;
            },
        };

        var (_, outcome) = await operationEngine.RunAsync(def, cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    public async Task<Result<IReadOnlyList<RootModuleInfo>>> ListModulesAsync(
        string serial,
        CancellationToken cancellationToken = default)
    {
        var gate = RequireVerifiedRoot(serial, requireAdvancedMode: false, isAdvancedMode: true, out var validatedSerial, out _, out var caps);
        if (!gate.IsSuccess)
        {
            return Result<IReadOnlyList<RootModuleInfo>>.Failure(gate.Error);
        }

        var res = await rootClient.ListModulesAsync(validatedSerial, caps!.SuBinaryPath, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess) ObserveCommandFailure(validatedSerial.Value, res.Error);
        return res;
    }

    public async Task<Result> SetModuleEnabledAsync(
        string serial,
        string moduleId,
        bool enabled,
        bool isAdvancedMode,
        CancellationToken cancellationToken = default)
    {
        var gate = RequireVerifiedRoot(serial, requireAdvancedMode: true, isAdvancedMode, out var validatedSerial, out var device, out var caps);
        if (!gate.IsSuccess)
        {
            return gate;
        }

        var actionWord = enabled ? "Enable" : "Disable";
        var def = new OperationDefinition<string>
        {
            Name = $"{actionWord} root module '{moduleId}' on {device!.DisplayName}",
            Category = OperationCategory.Maintenance,
            Risk = RiskLevel.High,
            DeviceSerial = validatedSerial.Value,
            LockMode = DeviceLockMode.Exclusive,
            Confirmation = new ConfirmationRequest
            {
                Title = $"{actionWord} Root Module?",
                Message = $"{actionWord} Magisk/KernelSU module '{moduleId}' on {device.DisplayName}?",
                Risk = RiskLevel.High,
                DataLossPossible = false,
                ConfirmButtonText = $"{actionWord} Module",
                DeviceSerial = validatedSerial.Value,
                DeviceName = device.DisplayName,
                Details =
                [
                    $"Module ID: {moduleId}",
                    enabled
                        ? $"Removes /data/adb/modules/{moduleId}/disable marker (takes effect after reboot)."
                        : $"Creates /data/adb/modules/{moduleId}/disable marker (disables module cleanly on next reboot).",
                ],
            },
            ExecuteAsync = async ctx =>
            {
                var r = await rootClient.SetModuleEnabledAsync(validatedSerial, moduleId, enabled, caps!.SuBinaryPath, ctx.CancellationToken)
                    .ConfigureAwait(false);
                if (!r.IsSuccess) ObserveCommandFailure(validatedSerial.Value, r.Error);
                return r.IsSuccess ? Result<string>.Success("OK") : Result<string>.Failure(r.Error);
            },
        };

        var (_, outcome) = await operationEngine.RunAsync(def, cancellationToken).ConfigureAwait(false);
        return outcome.ToResult();
    }

    public async Task<Result> SetModulePendingRemoveAsync(
        string serial,
        string moduleId,
        bool pendingRemove,
        bool isAdvancedMode,
        CancellationToken cancellationToken = default)
    {
        var gate = RequireVerifiedRoot(serial, requireAdvancedMode: true, isAdvancedMode, out var validatedSerial, out var device, out var caps);
        if (!gate.IsSuccess)
        {
            return gate;
        }

        var title = pendingRemove ? "Mark Root Module for Removal?" : "Cancel Pending Module Removal?";
        var def = new OperationDefinition<string>
        {
            Name = $"Set root module '{moduleId}' pending remove={pendingRemove}",
            Category = OperationCategory.Maintenance,
            Risk = RiskLevel.High,
            DeviceSerial = validatedSerial.Value,
            LockMode = DeviceLockMode.Exclusive,
            Confirmation = new ConfirmationRequest
            {
                Title = title,
                Message = $"{(pendingRemove ? "Mark" : "Unmark")} module '{moduleId}' for deletion on next reboot of {device!.DisplayName}?",
                Risk = RiskLevel.High,
                DataLossPossible = false,
                ConfirmButtonText = pendingRemove ? "Mark Remove" : "Keep Module",
                DeviceSerial = validatedSerial.Value,
                DeviceName = device.DisplayName,
                Details = [$"Targets /data/adb/modules/{moduleId}/remove only."],
            },
            ExecuteAsync = async ctx =>
            {
                var r = await rootClient.SetModulePendingRemoveAsync(validatedSerial, moduleId, pendingRemove, caps!.SuBinaryPath, ctx.CancellationToken)
                    .ConfigureAwait(false);
                if (!r.IsSuccess) ObserveCommandFailure(validatedSerial.Value, r.Error);
                return r.IsSuccess ? Result<string>.Success("OK") : Result<string>.Failure(r.Error);
            },
        };

        var (_, outcome) = await operationEngine.RunAsync(def, cancellationToken).ConfigureAwait(false);
        return outcome.ToResult();
    }

    public async Task<Result<string>> InstallModuleZipAsync(
        string serial,
        string localZipPath,
        bool isAdvancedMode,
        CancellationToken cancellationToken = default)
    {
        var gate = RequireVerifiedRoot(serial, requireAdvancedMode: true, isAdvancedMode, out var validatedSerial, out var device, out var caps);
        if (!gate.IsSuccess)
        {
            return Result<string>.Failure(gate.Error);
        }

        if (string.IsNullOrWhiteSpace(localZipPath) || !File.Exists(localZipPath))
        {
            return Result<string>.Failure(ErrorCode.ValidationFailed, "Selected module ZIP file was not found on disk.");
        }

        var zipName = Path.GetFileName(localZipPath);
        var def = new OperationDefinition<string>
        {
            Name = $"Install root module '{zipName}' on {device!.DisplayName}",
            Category = OperationCategory.Maintenance,
            Risk = RiskLevel.High,
            DeviceSerial = validatedSerial.Value,
            LockMode = DeviceLockMode.Exclusive,
            Confirmation = new ConfirmationRequest
            {
                Title = "Install Magisk / KernelSU Module?",
                Message = $"Install root module '{zipName}' onto {device.DisplayName} using {caps!.ProviderBadge}?",
                Risk = RiskLevel.High,
                DataLossPossible = true,
                ConfirmButtonText = "Install Module",
                DeviceSerial = validatedSerial.Value,
                DeviceName = device.DisplayName,
                Details =
                [
                    "Third-party root modules run as privileged scripts at boot and can cause bootloops.",
                    "Only install modules from authors you trust.",
                ],
            },
            ExecuteAsync = async ctx =>
            {
                var r = await rootClient.InstallModuleZipAsync(validatedSerial, localZipPath, caps.Provider, caps.SuBinaryPath, ctx.CancellationToken)
                    .ConfigureAwait(false);
                if (!r.IsSuccess) ObserveCommandFailure(validatedSerial.Value, r.Error);
                return r;
            },
        };

        var (_, outcome) = await operationEngine.RunAsync(def, cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    public async Task<Result<RootPartitionDumpResult>> ExtractPartitionImageAsync(
        string serial,
        RootPartitionTarget target,
        string localDestinationDirectory,
        bool isAdvancedMode,
        CancellationToken cancellationToken = default)
    {
        var gate = RequireVerifiedRoot(serial, requireAdvancedMode: true, isAdvancedMode, out var validatedSerial, out var device, out var caps);
        if (!gate.IsSuccess)
        {
            return Result<RootPartitionDumpResult>.Failure(gate.Error);
        }

        var def = new OperationDefinition<RootPartitionDumpResult>
        {
            Name = $"Extract {target} image from {device!.DisplayName}",
            Category = OperationCategory.Firmware,
            Risk = RiskLevel.High,
            DeviceSerial = validatedSerial.Value,
            LockMode = DeviceLockMode.Exclusive,
            Confirmation = new ConfirmationRequest
            {
                Title = $"Extract {target} Partition Image?",
                Message = $"Read raw partition {target} from /dev/block/by-name on {device.DisplayName} into local storage?",
                Risk = RiskLevel.High,
                DataLossPossible = false,
                ConfirmButtonText = "Extract Image",
                DeviceSerial = validatedSerial.Value,
                DeviceName = device.DisplayName,
                Details =
                [
                    "Read-only block copy via su -> temporary /data/local/tmp -> ADB pull + SHA-256 verification.",
                    $"Destination: {localDestinationDirectory}",
                ],
            },
            ExecuteAsync = async ctx =>
            {
                var r = await rootClient.ExtractPartitionImageAsync(validatedSerial, target, localDestinationDirectory, caps!.SuBinaryPath, ctx.CancellationToken)
                    .ConfigureAwait(false);
                if (!r.IsSuccess) ObserveCommandFailure(validatedSerial.Value, r.Error);
                return r;
            },
        };

        var (_, outcome) = await operationEngine.RunAsync(def, cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    public async Task<Result<RootAppBackupResult>> BackupAppAndPrivateDataAsync(
        string serial,
        string packageName,
        string localDestinationRootDirectory,
        bool isAdvancedMode,
        CancellationToken cancellationToken = default)
    {
        var gate = RequireVerifiedRoot(serial, requireAdvancedMode: true, isAdvancedMode, out var validatedSerial, out var device, out var caps);
        if (!gate.IsSuccess)
        {
            return Result<RootAppBackupResult>.Failure(gate.Error);
        }

        if (!AndroidPackageName.TryCreate(packageName?.Trim(), out var validPkgNullable, out var pkgErr) || validPkgNullable is not { } validPkg)
        {
            return Result<RootAppBackupResult>.Failure(ErrorCode.ValidationFailed, pkgErr ?? "Invalid Android package ID.");
        }

        var def = new OperationDefinition<RootAppBackupResult>
        {
            Name = $"Root full backup ({validPkg.Value}) from {device!.DisplayName}",
            Category = OperationCategory.Backup,
            Risk = RiskLevel.High,
            DeviceSerial = validatedSerial.Value,
            LockMode = DeviceLockMode.Exclusive,
            Confirmation = new ConfirmationRequest
            {
                Title = "Back Up App APK + Private /data/user/0 Data?",
                Message = $"Create a SHA-256 verified archive of '{validPkg.Value}' (APK + private /data/user/0 directory) on host disk?",
                Risk = RiskLevel.High,
                DataLossPossible = false,
                ConfirmButtonText = "Start Root Backup",
                DeviceSerial = validatedSerial.Value,
                DeviceName = device.DisplayName,
                Details =
                [
                    "Private app data may include app sessions, preferences, and local databases.",
                    $"Destination root: {localDestinationRootDirectory}",
                ],
            },
            ExecuteAsync = async ctx =>
            {
                var r = await rootClient.BackupAppAndPrivateDataAsync(validatedSerial, validPkg, localDestinationRootDirectory, caps!.SuBinaryPath, ctx.CancellationToken)
                    .ConfigureAwait(false);
                if (!r.IsSuccess) ObserveCommandFailure(validatedSerial.Value, r.Error);
                return r;
            },
        };

        var (_, outcome) = await operationEngine.RunAsync(def, cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    public async Task<Result<RootAppRestoreResult>> RestoreAppAndPrivateDataAsync(
        string serial,
        string backupDirectory,
        bool restoreApk,
        bool isAdvancedMode,
        CancellationToken cancellationToken = default)
    {
        var gate = RequireVerifiedRoot(serial, requireAdvancedMode: true, isAdvancedMode, out var validatedSerial, out var device, out var caps);
        if (!gate.IsSuccess)
        {
            return Result<RootAppRestoreResult>.Failure(gate.Error);
        }

        var def = new OperationDefinition<RootAppRestoreResult>
        {
            Name = $"Root restore app data ({Path.GetFileName(backupDirectory)}) onto {device!.DisplayName}",
            Category = OperationCategory.Backup,
            Risk = RiskLevel.Critical,
            DeviceSerial = validatedSerial.Value,
            LockMode = DeviceLockMode.Exclusive,
            Confirmation = new ConfirmationRequest
            {
                Title = "Restore Private App Data + SELinux Labels?",
                Message = $"Restore verified archive '{Path.GetFileName(backupDirectory)}' into /data/user/0 on {device.DisplayName}?",
                Risk = RiskLevel.Critical,
                DataLossPossible = true,
                ConfirmButtonText = "Restore Private Data",
                DeviceSerial = validatedSerial.Value,
                DeviceName = device.DisplayName,
                Details =
                [
                    "Verifies SHA-256 of base.apk & data.tar before pushing.",
                    "Overwrites existing app /data/user/0 state, reapplies package UID chown -R, and runs restorecon -R.",
                ],
            },
            ExecuteAsync = async ctx =>
            {
                var r = await rootClient.RestoreAppAndPrivateDataAsync(validatedSerial, backupDirectory, restoreApk, caps!.SuBinaryPath, ctx.CancellationToken)
                    .ConfigureAwait(false);
                if (!r.IsSuccess) ObserveCommandFailure(validatedSerial.Value, r.Error);
                return r;
            },
        };

        var (_, outcome) = await operationEngine.RunAsync(def, cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    public async Task<Result<IReadOnlyList<AdbSyncEntry>>> ListRootDirectoryAsync(
        string serial,
        RemotePath path,
        bool isAdvancedMode,
        CancellationToken cancellationToken = default)
    {
        var gate = RequireVerifiedRoot(serial, requireAdvancedMode: true, isAdvancedMode, out var validatedSerial, out _, out var caps);
        if (!gate.IsSuccess)
        {
            return Result<IReadOnlyList<AdbSyncEntry>>.Failure(gate.Error);
        }

        var res = await rootClient.ListRootDirectoryAsync(validatedSerial, path, caps!.SuBinaryPath, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess) ObserveCommandFailure(validatedSerial.Value, res.Error);
        return res;
    }

    public async Task<Result<byte[]>> ReadRootFileBytesAsync(
        string serial,
        RemotePath path,
        int maxBytes,
        bool isAdvancedMode,
        CancellationToken cancellationToken = default)
    {
        var gate = RequireVerifiedRoot(serial, requireAdvancedMode: true, isAdvancedMode, out var validatedSerial, out _, out var caps);
        if (!gate.IsSuccess)
        {
            return Result<byte[]>.Failure(gate.Error);
        }

        var res = await rootClient.ReadRootFileBytesAsync(validatedSerial, path, maxBytes, caps!.SuBinaryPath, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess) ObserveCommandFailure(validatedSerial.Value, res.Error);
        return res;
    }

    public async Task<Result> RootCreateDirectoryAsync(
        string serial,
        RemotePath path,
        bool isAdvancedMode,
        CancellationToken cancellationToken = default)
    {
        var gate = RequireVerifiedRoot(serial, requireAdvancedMode: true, isAdvancedMode, out var validatedSerial, out var device, out var caps);
        if (!gate.IsSuccess)
        {
            return gate;
        }

        if (path.IsProtectedRootTarget)
        {
            return Result.Failure(ErrorCode.ValidationFailed, $"Creating protected root directory '{path.Value}' is prohibited.");
        }

        var def = new OperationDefinition<string>
        {
            Name = $"Root create folder '{path.Value}'",
            Category = OperationCategory.FileTransfer,
            Risk = RiskLevel.High,
            DeviceSerial = validatedSerial.Value,
            LockMode = DeviceLockMode.Exclusive,
            Confirmation = new ConfirmationRequest
            {
                Title = "Create Folder with Root Privileges?",
                Message = $"Create '{path.Value}' via root on {device!.DisplayName}?",
                Risk = RiskLevel.High,
                DataLossPossible = false,
                ConfirmButtonText = "Create Folder",
                DeviceSerial = validatedSerial.Value,
                DeviceName = device.DisplayName,
            },
            ExecuteAsync = async ctx =>
            {
                var r = await rootClient.RootCreateDirectoryAsync(validatedSerial, path, caps!.SuBinaryPath, ctx.CancellationToken).ConfigureAwait(false);
                if (!r.IsSuccess) ObserveCommandFailure(validatedSerial.Value, r.Error);
                return r.IsSuccess ? Result<string>.Success("OK") : Result<string>.Failure(r.Error);
            },
        };

        var (_, outcome) = await operationEngine.RunAsync(def, cancellationToken).ConfigureAwait(false);
        return outcome.ToResult();
    }

    public async Task<Result> RootRenameAsync(
        string serial,
        RemotePath sourcePath,
        RemotePath destinationPath,
        bool isAdvancedMode,
        CancellationToken cancellationToken = default)
    {
        var gate = RequireVerifiedRoot(serial, requireAdvancedMode: true, isAdvancedMode, out var validatedSerial, out var device, out var caps);
        if (!gate.IsSuccess)
        {
            return gate;
        }

        if (sourcePath.IsProtectedRootTarget || destinationPath.IsProtectedRootTarget)
        {
            return Result.Failure(ErrorCode.ValidationFailed, "Renaming protected system/storage roots is prohibited.");
        }

        var def = new OperationDefinition<string>
        {
            Name = $"Root rename '{sourcePath.Value}'",
            Category = OperationCategory.FileTransfer,
            Risk = RiskLevel.High,
            DeviceSerial = validatedSerial.Value,
            LockMode = DeviceLockMode.Exclusive,
            Confirmation = new ConfirmationRequest
            {
                Title = "Rename Item with Root Privileges?",
                Message = $"Rename '{sourcePath.Value}' to '{destinationPath.Value}' on {device!.DisplayName}?",
                Risk = RiskLevel.High,
                DataLossPossible = true,
                ConfirmButtonText = "Rename with Root",
                DeviceSerial = validatedSerial.Value,
                DeviceName = device.DisplayName,
            },
            ExecuteAsync = async ctx =>
            {
                var r = await rootClient.RootRenameAsync(validatedSerial, sourcePath, destinationPath, caps!.SuBinaryPath, ctx.CancellationToken).ConfigureAwait(false);
                if (!r.IsSuccess) ObserveCommandFailure(validatedSerial.Value, r.Error);
                return r.IsSuccess ? Result<string>.Success("OK") : Result<string>.Failure(r.Error);
            },
        };

        var (_, outcome) = await operationEngine.RunAsync(def, cancellationToken).ConfigureAwait(false);
        return outcome.ToResult();
    }

    public async Task<Result> RootDeleteAsync(
        string serial,
        RemotePath path,
        bool recursive,
        bool isAdvancedMode,
        CancellationToken cancellationToken = default)
    {
        var gate = RequireVerifiedRoot(serial, requireAdvancedMode: true, isAdvancedMode, out var validatedSerial, out var device, out var caps);
        if (!gate.IsSuccess)
        {
            return gate;
        }

        if (path.IsProtectedRootTarget)
        {
            return Result.Failure(ErrorCode.ValidationFailed, $"Deleting protected root path '{path.Value}' is prohibited.");
        }

        var def = new OperationDefinition<string>
        {
            Name = $"Root delete '{path.Value}'",
            Category = OperationCategory.FileTransfer,
            Risk = RiskLevel.High,
            DeviceSerial = validatedSerial.Value,
            LockMode = DeviceLockMode.Exclusive,
            Confirmation = new ConfirmationRequest
            {
                Title = "Delete Path with Root Privileges?",
                Message = $"Permanently delete '{path.Value}'{(recursive ? " and its contents" : string.Empty)} using root on {device!.DisplayName}?",
                Risk = RiskLevel.High,
                DataLossPossible = true,
                ConfirmButtonText = "Delete Permanently",
                DeviceSerial = validatedSerial.Value,
                DeviceName = device.DisplayName,
            },
            ExecuteAsync = async ctx =>
            {
                var r = await rootClient.RootDeleteAsync(validatedSerial, path, recursive, caps!.SuBinaryPath, ctx.CancellationToken).ConfigureAwait(false);
                if (!r.IsSuccess) ObserveCommandFailure(validatedSerial.Value, r.Error);
                return r.IsSuccess ? Result<string>.Success("OK") : Result<string>.Failure(r.Error);
            },
        };

        var (_, outcome) = await operationEngine.RunAsync(def, cancellationToken).ConfigureAwait(false);
        return outcome.ToResult();
    }

    public async Task<Result<int>> RootDeleteBatchAsync(
        string serial,
        IReadOnlyList<(RemotePath Path, bool Recursive)> targets,
        bool isAdvancedMode,
        CancellationToken cancellationToken = default)
    {
        if (targets.Count == 0)
        {
            return Result<int>.Failure(ErrorCode.ValidationFailed, "Select one or more items to delete.");
        }

        if (targets.Count == 1)
        {
            var single = await RootDeleteAsync(serial, targets[0].Path, targets[0].Recursive, isAdvancedMode, cancellationToken).ConfigureAwait(false);
            return single.IsSuccess ? Result<int>.Success(1) : Result<int>.Failure(single.Error);
        }

        var gate = RequireVerifiedRoot(serial, requireAdvancedMode: true, isAdvancedMode, out var validatedSerial, out var device, out var caps);
        if (!gate.IsSuccess)
        {
            return Result<int>.Failure(gate.Error);
        }

        foreach (var (path, _) in targets)
        {
            if (path.IsProtectedRootTarget)
            {
                return Result<int>.Failure(ErrorCode.ValidationFailed, $"Deleting protected root path '{path.Value}' is prohibited.");
            }
        }

        var preview = string.Join(Environment.NewLine, targets.Take(5).Select(t => $"• {t.Path.Value}"));
        if (targets.Count > 5)
        {
            preview += $"{Environment.NewLine}... and {targets.Count - 5} more item(s)";
        }

        var def = new OperationDefinition<int>
        {
            Name = $"Root delete ({targets.Count} items)",
            Category = OperationCategory.FileTransfer,
            Risk = RiskLevel.High,
            DeviceSerial = validatedSerial.Value,
            LockMode = DeviceLockMode.Exclusive,
            Confirmation = new ConfirmationRequest
            {
                Title = $"Delete {targets.Count} Items with Root Privileges?",
                Message = $"Permanently delete {targets.Count} item(s) using root on {device!.DisplayName}?{Environment.NewLine}{Environment.NewLine}{preview}",
                Risk = RiskLevel.High,
                DataLossPossible = true,
                ConfirmButtonText = $"Delete {targets.Count} Items",
                DeviceSerial = validatedSerial.Value,
                DeviceName = device.DisplayName,
            },
            ExecuteAsync = async ctx =>
            {
                var deleted = 0;
                foreach (var (path, recursive) in targets)
                {
                    ctx.CancellationToken.ThrowIfCancellationRequested();
                    var r = await rootClient.RootDeleteAsync(validatedSerial, path, recursive, caps!.SuBinaryPath, ctx.CancellationToken).ConfigureAwait(false);
                    if (!r.IsSuccess)
                    {
                        ObserveCommandFailure(validatedSerial.Value, r.Error);
                        return Result<int>.Failure(r.Error);
                    }

                    deleted++;
                }

                return Result<int>.Success(deleted);
            },
        };

        var (_, outcome) = await operationEngine.RunAsync(def, cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    public async Task<Result<KernelDmesgCaptureResult>> CaptureKernelDmesgAsync(
        string serial,
        bool applyPrivacyRedaction = true,
        CancellationToken cancellationToken = default)
    {
        var gate = RequireVerifiedRoot(serial, requireAdvancedMode: false, isAdvancedMode: true, out var validatedSerial, out var device, out var caps);
        if (!gate.IsSuccess)
        {
            return Result<KernelDmesgCaptureResult>.Failure(gate.Error);
        }

        var def = new OperationDefinition<KernelDmesgCaptureResult>
        {
            Name = $"Capture kernel dmesg from {device!.DisplayName}",
            Category = OperationCategory.Diagnostics,
            Risk = RiskLevel.Low,
            DeviceSerial = validatedSerial.Value,
            LockMode = DeviceLockMode.Shared,
            ExecuteAsync = async ctx =>
            {
                var rawRes = await rootClient.CaptureKernelDmesgAsync(validatedSerial, caps!.SuBinaryPath, ctx.CancellationToken).ConfigureAwait(false);
                if (!rawRes.IsSuccess)
                {
                    ObserveCommandFailure(validatedSerial.Value, rawRes.Error);
                    return Result<KernelDmesgCaptureResult>.Failure(rawRes.Error);
                }

                var rawText = rawRes.Value;
                var redactedMatches = 0;
                var content = rawText;
                if (applyPrivacyRedaction)
                {
                    (content, redactedMatches) = LogcatPrivacyRedactor.Redact(rawText, validatedSerial.Value);
                }

                var lineCount = string.IsNullOrEmpty(content) ? 0 : content.Split('\n').Length;
                return Result<KernelDmesgCaptureResult>.Success(new KernelDmesgCaptureResult(
                    validatedSerial.Value,
                    lineCount,
                    applyPrivacyRedaction,
                    redactedMatches,
                    timeProvider.GetUtcNow(),
                    content));
            },
        };

        var (_, outcome) = await operationEngine.RunAsync(def, cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    public async Task<Result<RootAppPrivateFilesListing>> InspectAppPrivateFilesAsync(
        string serial,
        string packageName,
        bool isAdvancedMode,
        CancellationToken cancellationToken = default)
    {
        if (!AndroidPackageName.TryCreate(packageName, out var parsedPkg, out var pkgErr) || parsedPkg is not { } validPkg)
        {
            return Result<RootAppPrivateFilesListing>.Failure(ErrorCode.ValidationFailed, pkgErr ?? "Invalid Android package name.");
        }

        var gate = RequireVerifiedRoot(serial, requireAdvancedMode: true, isAdvancedMode, out var validatedSerial, out _, out var caps);
        if (!gate.IsSuccess)
        {
            return Result<RootAppPrivateFilesListing>.Failure(gate.Error);
        }

        var rootDir = $"/data/user/0/{validPkg.Value}";
        var prefsPath = RemotePath.Create($"{rootDir}/shared_prefs");
        var dbPath = RemotePath.Create($"{rootDir}/databases");

        var prefsTask = rootClient.ListRootDirectoryAsync(validatedSerial, prefsPath, caps!.SuBinaryPath, cancellationToken);
        var dbTask = rootClient.ListRootDirectoryAsync(validatedSerial, dbPath, caps.SuBinaryPath, cancellationToken);
        await Task.WhenAll(prefsTask, dbTask).ConfigureAwait(false);

        var prefsRes = prefsTask.Result;
        var dbRes = dbTask.Result;

        if (!prefsRes.IsSuccess && !dbRes.IsSuccess &&
            IsPermissionOrTransportFailure(prefsRes.Error) &&
            IsPermissionOrTransportFailure(dbRes.Error))
        {
            ObserveCommandFailure(validatedSerial.Value, prefsRes.Error);
            return Result<RootAppPrivateFilesListing>.Failure(prefsRes.Error);
        }

        var prefs = (prefsRes.IsSuccess ? prefsRes.Value : [])
            .Where(e => !e.IsDirectory && e.Name is not "." and not ".." && e.Name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var dbs = (dbRes.IsSuccess ? dbRes.Value : [])
            .Where(e => !e.IsDirectory && e.Name is not "." and not ".." &&
                        !e.Name.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) &&
                        !e.Name.EndsWith("-shm", StringComparison.OrdinalIgnoreCase) &&
                        !e.Name.EndsWith("-journal", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return Result<RootAppPrivateFilesListing>.Success(new RootAppPrivateFilesListing(
            validPkg.Value,
            rootDir,
            prefs,
            dbs));
    }

    public async Task<Result<RootSharedPrefFilePreview>> ReadAppSharedPrefsFileAsync(
        string serial,
        RemotePath filePath,
        bool isAdvancedMode,
        CancellationToken cancellationToken = default)
    {
        if (!IsAllowedAppPrivateDataFile(filePath))
        {
            return Result<RootSharedPrefFilePreview>.Failure(ErrorCode.ValidationFailed, "Only files inside /data/user/0/ or /data/data/ may be inspected here.");
        }

        var gate = RequireVerifiedRoot(serial, requireAdvancedMode: true, isAdvancedMode, out var validatedSerial, out _, out var caps);
        if (!gate.IsSuccess)
        {
            return Result<RootSharedPrefFilePreview>.Failure(gate.Error);
        }

        var bytesRes = await rootClient.ReadRootFileBytesAsync(validatedSerial, filePath, 256 * 1024, caps!.SuBinaryPath, cancellationToken)
            .ConfigureAwait(false);
        if (!bytesRes.IsSuccess)
        {
            ObserveCommandFailure(validatedSerial.Value, bytesRes.Error);
            return Result<RootSharedPrefFilePreview>.Failure(bytesRes.Error);
        }

        return Result<RootSharedPrefFilePreview>.Success(RootAppPrivateDataParser.ParseSharedPrefsXml(filePath.Value, bytesRes.Value));
    }

    public async Task<Result<RootSqliteDbPreview>> ReadAppSqlitePreviewAsync(
        string serial,
        RemotePath filePath,
        bool isAdvancedMode,
        CancellationToken cancellationToken = default)
    {
        if (!IsAllowedAppPrivateDataFile(filePath))
        {
            return Result<RootSqliteDbPreview>.Failure(ErrorCode.ValidationFailed, "Only files inside /data/user/0/ or /data/data/ may be inspected here.");
        }

        var gate = RequireVerifiedRoot(serial, requireAdvancedMode: true, isAdvancedMode, out var validatedSerial, out _, out var caps);
        if (!gate.IsSuccess)
        {
            return Result<RootSqliteDbPreview>.Failure(gate.Error);
        }

        var bytesRes = await rootClient.ReadRootFileBytesAsync(validatedSerial, filePath, 512 * 1024, caps!.SuBinaryPath, cancellationToken)
            .ConfigureAwait(false);
        if (!bytesRes.IsSuccess)
        {
            ObserveCommandFailure(validatedSerial.Value, bytesRes.Error);
            return Result<RootSqliteDbPreview>.Failure(bytesRes.Error);
        }

        return Result<RootSqliteDbPreview>.Success(RootAppPrivateDataParser.InspectSqliteHeaderAndSchema(filePath.Value, bytesRes.Value));
    }

    public Task<Result<RootSecurityDiagnostics>> InspectSecurityAndBootDiagnosticsAsync(
        string serial,
        CancellationToken cancellationToken = default)
    {
        var ready = ValidateOnlineSystemDevice(serial, out var validatedSerial, out _);
        if (!ready.IsSuccess)
        {
            return Task.FromResult(Result<RootSecurityDiagnostics>.Failure(ready.Error));
        }

        var suPath = _cache.TryGetValue(validatedSerial.Value, out var caps) && caps.IsRootGranted
            ? caps.SuBinaryPath
            : null;
        return rootClient.InspectSecurityAndBootDiagnosticsAsync(validatedSerial, suPath, cancellationToken);
    }

    private static bool IsAllowedAppPrivateDataFile(RemotePath path) =>
        !path.Value.Contains("/../", StringComparison.Ordinal) &&
        (path.Value.StartsWith("/data/user/0/", StringComparison.Ordinal) ||
         path.Value.StartsWith("/data/data/", StringComparison.Ordinal));

    private static bool IsPermissionOrTransportFailure(ErrorInfo err) =>
        err.Code is ErrorCode.PermissionDenied or ErrorCode.DeviceOffline or ErrorCode.CommandFailed
        && !(err.Message.Contains("No such file", StringComparison.OrdinalIgnoreCase)
             || (err.TechnicalDetails?.Contains("No such file", StringComparison.OrdinalIgnoreCase) ?? false));

    private Result ValidateOnlineSystemDevice(
        string serial,
        out DeviceSerial validatedSerial,
        out AndroidDevice? device)
    {
        validatedSerial = default;
        device = null;

        if (!DeviceSerial.TryCreate(serial, out var parsed) || parsed is not { } parsedSerial)
        {
            return Result.Failure(ErrorCode.InvalidArgument, "Invalid device serial.");
        }

        var found = deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, parsedSerial.Value, StringComparison.Ordinal));
        if (found is null || found.Engine != DeviceEngine.Adb || found.Status != DeviceStatus.Online || found.Mode != DeviceMode.System)
        {
            return Result.Failure(ErrorCode.DeviceOffline, "Root operations require an online, authorized Android device in ADB System mode.");
        }

        validatedSerial = parsedSerial;
        device = found;
        return Result.Success();
    }

    private Result RequireVerifiedRoot(
        string serial,
        bool requireAdvancedMode,
        bool isAdvancedMode,
        out DeviceSerial validatedSerial,
        out AndroidDevice? device,
        out RootCapabilities? caps)
    {
        caps = null;
        var ready = ValidateOnlineSystemDevice(serial, out validatedSerial, out device);
        if (!ready.IsSuccess)
        {
            return ready;
        }

        if (requireAdvancedMode && !isAdvancedMode)
        {
            return Result.Failure(ErrorCode.PermissionDenied, "Root modifications and backups require Advanced Mode.");
        }

        if (!_cache.TryGetValue(validatedSerial.Value, out caps) || !caps.IsRootGranted)
        {
            return Result.Failure(ErrorCode.PermissionDenied, "Root access has not been explicitly verified yet. Click 'Verify Root Access' first.");
        }

        return Result.Success();
    }

    private void OnDeviceRegistryStateChanged(object? sender, EventArgs e)
    {
        if (_disposed || _cache.IsEmpty)
        {
            return;
        }

        var onlineSystemSerials = new HashSet<string>(
            _deviceRegistry.Devices
                .Where(d => d.Engine == DeviceEngine.Adb && d.Status == DeviceStatus.Online && d.Mode == DeviceMode.System)
                .Select(d => d.Serial),
            StringComparer.Ordinal);

        foreach (var serial in _cache.Keys)
        {
            if (!onlineSystemSerials.Contains(serial)
                && _cache.TryGetValue(serial, out var existing)
                && existing.IsRootGranted)
            {
                var revoked = existing with
                {
                    IsRootGranted = false,
                    UidSummary = null,
                    CheckedAt = _timeProvider.GetUtcNow(),
                    Notes = "Root verification cleared after device disconnect or mode change.",
                };
                if (_cache.TryUpdate(serial, revoked, existing))
                {
                    CapabilitiesChanged?.Invoke(this, revoked);
                }
            }
        }
    }

    private void ObserveCommandFailure(string serial, ErrorInfo error)
    {
        if (!IsRootRevocationOrDenial(error))
        {
            return;
        }

        if (_cache.TryGetValue(serial, out var existing) && existing.IsRootGranted)
        {
            var downgraded = existing with
            {
                IsRootGranted = false,
                UidSummary = null,
                CheckedAt = _timeProvider.GetUtcNow(),
                Notes = "Root verification invalidated after superuser permission denial.",
            };
            if (_cache.TryUpdate(serial, downgraded, existing))
            {
                CapabilitiesChanged?.Invoke(this, downgraded);
            }
        }
    }

    private static bool IsRootRevocationOrDenial(ErrorInfo error)
    {
        if (error.Code == ErrorCode.PermissionDenied)
        {
            return true;
        }

        var msg = $"{error.Message} {error.TechnicalDetails}";
        return msg.Contains("Access denied", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("Permission denied", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("Rejected", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("not allowed", StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _deviceRegistry.StateChanged -= OnDeviceRegistryStateChanged;
    }
}
