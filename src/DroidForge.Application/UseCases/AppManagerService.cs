using System.IO.Compression;
using System.Security.Cryptography;
using DroidForge.Application.Operations;
using DroidForge.Application.Services;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Application.UseCases;

/// <summary>
/// Application-layer Android Application Manager use cases coordinating package enumeration,
/// detailed inspection, single &amp; split APK installation, confirmation-gated uninstall/disable,
/// force-stop, and atomic base APK export through <see cref="IOperationEngine"/>.
/// </summary>
public interface IAppManagerService
{
    Task<Result<IReadOnlyList<AndroidPackageSummary>>> ListPackagesAsync(
        string serial,
        CancellationToken cancellationToken = default);

    Task<Result<AndroidPackageDetails>> GetPackageDetailsAsync(
        string serial,
        AndroidPackageName packageName,
        CancellationToken cancellationToken = default);

    Task<(OperationRecord Record, Result<string> Outcome)> InstallApksAsync(
        string serial,
        IReadOnlyList<string> localApkPaths,
        ApkInstallOptions? options = null,
        CancellationToken cancellationToken = default);

    Task<(OperationRecord Record, Result Outcome)> UninstallPackageAsync(
        string serial,
        AndroidPackageSummary package,
        bool keepData = false,
        bool allowSystemUserUninstall = false,
        CancellationToken cancellationToken = default);

    Task<(OperationRecord Record, Result Outcome)> SetPackageEnabledAsync(
        string serial,
        AndroidPackageSummary package,
        bool enabled,
        bool allowSystemModification = false,
        CancellationToken cancellationToken = default);

    Task<(OperationRecord Record, Result Outcome)> ForceStopPackageAsync(
        string serial,
        AndroidPackageName packageName,
        CancellationToken cancellationToken = default);

    Task<(OperationRecord Record, Result Outcome)> LaunchPackageAsync(
        string serial,
        AndroidPackageSummary package,
        CancellationToken cancellationToken = default) =>
        Task.FromResult((new OperationRecord
        {
            Id = Guid.NewGuid(),
            Name = $"Launch '{package.PackageName.Value}'",
            Category = OperationCategory.Applications,
            Risk = RiskLevel.Low,
            DeviceSerial = serial,
            State = OperationState.Failed,
            CreatedAt = DateTimeOffset.UtcNow,
        }, Result.Failure(ErrorCode.CommandFailed, "LaunchPackageAsync is not implemented by this service.")));

    Task<(OperationRecord Record, Result<string> Outcome)> ExportApkAsync(
        string serial,
        AndroidPackageSummary package,
        string hostDestinationDirectory,
        CancellationToken cancellationToken = default);

    Task<(OperationRecord Record, Result Outcome)> ClearPackageDataAsync(
        string serial,
        AndroidPackageSummary package,
        bool allowSystemModification = false,
        CancellationToken cancellationToken = default) =>
        Task.FromResult((new OperationRecord
        {
            Id = Guid.NewGuid(),
            Name = $"Clear Data '{package.PackageName.Value}'",
            Category = OperationCategory.Applications,
            Risk = RiskLevel.High,
            DeviceSerial = serial,
            State = OperationState.Failed,
            CreatedAt = DateTimeOffset.UtcNow,
        }, Result.Failure(ErrorCode.CommandFailed, "ClearPackageDataAsync is not implemented by this service.")));

    Task<(OperationRecord Record, Result Outcome)> SetPackagePermissionAsync(
        string serial,
        AndroidPackageSummary package,
        string permissionName,
        bool grant,
        CancellationToken cancellationToken = default) =>
        Task.FromResult((new OperationRecord
        {
            Id = Guid.NewGuid(),
            Name = $"{(grant ? "Grant" : "Revoke")} '{permissionName}'",
            Category = OperationCategory.Applications,
            Risk = RiskLevel.Medium,
            DeviceSerial = serial,
            State = OperationState.Failed,
            CreatedAt = DateTimeOffset.UtcNow,
        }, Result.Failure(ErrorCode.CommandFailed, "SetPackagePermissionAsync is not implemented by this service.")));

    Task<(OperationRecord Record, Result Outcome)> RestoreSystemPackageAsync(
        string serial,
        AndroidPackageName packageName,
        bool allowSystemModification = false,
        CancellationToken cancellationToken = default) =>
        Task.FromResult((new OperationRecord
        {
            Id = Guid.NewGuid(),
            Name = $"Restore System Package '{packageName.Value}'",
            Category = OperationCategory.Applications,
            Risk = RiskLevel.Medium,
            DeviceSerial = serial,
            State = OperationState.Failed,
            CreatedAt = DateTimeOffset.UtcNow,
        }, Result.Failure(ErrorCode.CommandFailed, "RestoreSystemPackageAsync is not implemented by this service.")));

    Task<Result<IReadOnlyList<PackageAppOpEntry>>> GetPackageAppOpsAsync(
        string serial,
        AndroidPackageName packageName,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<IReadOnlyList<PackageAppOpEntry>>.Failure(
            ErrorCode.CommandFailed,
            "GetPackageAppOpsAsync is not implemented by this service."));
}

public sealed class AppManagerService(
    IAdbPackageClient packageClient,
    IAdbSyncClient syncClient,
    IDeviceRegistry deviceRegistry,
    IOperationEngine operationEngine,
    IUndoJournalRepository? undoRepository = null) : IAppManagerService
{
    public Task<Result<IReadOnlyList<AndroidPackageSummary>>> ListPackagesAsync(
        string serial,
        CancellationToken cancellationToken = default)
    {
        var ready = ValidateOnlineSystemDevice(serial, out var validatedSerial, out var device);
        if (!ready.IsSuccess)
        {
            return Task.FromResult(Result<IReadOnlyList<AndroidPackageSummary>>.Failure(ready.Error));
        }

        return packageClient.ListPackagesAsync(validatedSerial, device?.Info?.SdkLevel, cancellationToken);
    }

    public async Task<Result<AndroidPackageDetails>> GetPackageDetailsAsync(
        string serial,
        AndroidPackageName packageName,
        CancellationToken cancellationToken = default)
    {
        var ready = ValidateOnlineSystemDevice(serial, out var validatedSerial, out _);
        if (!ready.IsSuccess)
        {
            return Result<AndroidPackageDetails>.Failure(ready.Error);
        }

        var detailsRes = await packageClient.GetPackageDetailsAsync(validatedSerial, packageName, cancellationToken).ConfigureAwait(false);
        if (!detailsRes.IsSuccess)
        {
            return detailsRes;
        }

        var details = detailsRes.Value;
        if (!string.IsNullOrWhiteSpace(details.BaseApkPath) && RemotePath.TryCreate(details.BaseApkPath, out var remoteApk))
        {
            var statRes = await syncClient.StatAsync(validatedSerial, remoteApk.Value, followSymlinks: true, cancellationToken).ConfigureAwait(false);
            if (statRes.IsSuccess && statRes.Value.Exists && statRes.Value.IsRegularFile && statRes.Value.Size > 0)
            {
                details = details with { BaseApkSizeBytes = statRes.Value.Size };
            }
        }

        return Result<AndroidPackageDetails>.Success(details);
    }

    public Task<Result<IReadOnlyList<PackageAppOpEntry>>> GetPackageAppOpsAsync(
        string serial,
        AndroidPackageName packageName,
        CancellationToken cancellationToken = default)
    {
        var ready = ValidateOnlineSystemDevice(serial, out var validatedSerial, out _);
        if (!ready.IsSuccess)
        {
            return Task.FromResult(Result<IReadOnlyList<PackageAppOpEntry>>.Failure(ready.Error));
        }

        return packageClient.GetPackageAppOpsAsync(validatedSerial, packageName, cancellationToken);
    }

    public Task<(OperationRecord Record, Result<string> Outcome)> InstallApksAsync(
        string serial,
        IReadOnlyList<string> localApkPaths,
        ApkInstallOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(localApkPaths);
        var distinctPaths = localApkPaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var effectiveOptions = options ?? new ApkInstallOptions();
        var isBundleArchive = distinctPaths.Length == 1 && LocalApkInspector.IsBundleArchivePath(distinctPaths[0]);
        var isSplit = distinctPaths.Length > 1 || isBundleArchive;
        var displayName = distinctPaths.Length == 1
            ? Path.GetFileName(distinctPaths[0])
            : $"{distinctPaths.Length} split APKs";

        var confirmation = effectiveOptions.BypassLowTargetSdkBlock
            ? new ConfirmationRequest
            {
                Title = "Confirm Bypassing Low targetSdk Block",
                Message = $"Install legacy package '{displayName}' on '{ResolveDeviceDisplay(serial)}' using '--bypass-low-target-sdk-block'?",
                Risk = RiskLevel.High,
                DataLossPossible = false,
                ConfirmButtonText = "Install Legacy APK",
                DeviceSerial = serial,
                DeviceName = ResolveDeviceDisplay(serial),
                Details =
                [
                    "Flag: adb install --bypass-low-target-sdk-block (Android 14+ / API 34+)",
                    "Security risk: Apps with targetSdk < 23/24 skip modern Android runtime permission, cleartext network, background execution, and Intent hardening.",
                    "Policy note: Organization MDM/device-owner policies or Play Protect may still enforce stricter targetSdk restrictions on OEM/managed devices.",
                    "Proceed only for trusted internal, enterprise, or archival APKs.",
                ],
            }
            : null;

        var definition = new OperationDefinition<string>
        {
            Name = isBundleArchive
                ? $"Install App Bundle '{displayName}'"
                : (distinctPaths.Length > 1 ? $"Install Split Bundle ({distinctPaths.Length} APKs)" : $"Install APK '{displayName}'"),
            Category = OperationCategory.Applications,
            Risk = effectiveOptions.BypassLowTargetSdkBlock ? RiskLevel.High : RiskLevel.Medium,
            DeviceSerial = serial,
            LockMode = DeviceLockMode.Exclusive,
            Timeout = TimeSpan.FromMinutes(6),
            Confirmation = confirmation,
            ValidateAsync = ct =>
            {
                var ready = ValidateOnlineSystemDevice(serial, out _, out var device);
                if (!ready.IsSuccess)
                {
                    return Task.FromResult(ready);
                }

                if (effectiveOptions.BypassLowTargetSdkBlock && device?.Info?.SdkLevel is > 0 and < 34)
                {
                    return Task.FromResult(Result.Failure(
                        ErrorCode.ValidationFailed,
                        $"'--bypass-low-target-sdk-block' is only supported on Android 14 (API 34) or higher (connected device reports API {device.Info.SdkLevel}). Uncheck this option for Android 13 or older."));
                }

                if (distinctPaths.Length == 0)
                {
                    return Task.FromResult(Result.Failure(ErrorCode.ValidationFailed, "Select at least one .apk, .apks, .xapk, or .apkm file to install."));
                }

                var bundles = distinctPaths.Where(LocalApkInspector.IsBundleArchivePath).ToArray();
                if (bundles.Length > 1 || (bundles.Length == 1 && distinctPaths.Length > 1))
                {
                    return Task.FromResult(Result.Failure(
                        ErrorCode.ValidationFailed,
                        "Select either one packed bundle (.apks/.xapk/.apkm) OR one or more .apk files, not a mix."));
                }

                foreach (var path in distinctPaths)
                {
                    if (!File.Exists(path))
                    {
                        return Task.FromResult(Result.Failure(ErrorCode.ValidationFailed, $"Local APK file does not exist: '{path}'."));
                    }

                    if (!LocalApkInspector.IsSupportedPackagePath(path))
                    {
                        return Task.FromResult(Result.Failure(ErrorCode.ValidationFailed, $"'{Path.GetFileName(path)}' is not a supported .apk, .apks, .xapk, or .apkm package."));
                    }

                    if (new FileInfo(path).Length <= 0)
                    {
                        return Task.FromResult(Result.Failure(ErrorCode.ValidationFailed, $"'{Path.GetFileName(path)}' is empty (0 bytes)."));
                    }
                }

                return Task.FromResult(Result.Success());
            },
            ExecuteAsync = async ctx =>
            {
                var validatedSerial = DeviceSerial.Create(serial);
                if (isBundleArchive)
                {
                    var stagingDir = Path.Combine(Path.GetTempPath(), $"droidforge-apk-{Guid.NewGuid():N}");
                    try
                    {
                        ctx.ReportProgress(15, $"Validating and extracting '{displayName}'...");
                        var deviceAbi = deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, serial, StringComparison.Ordinal))?.Info?.CpuAbi;
                        var extractRes = await LocalApkInspector.ExtractBundleToStagingAsync(
                            distinctPaths[0],
                            stagingDir,
                            deviceAbi,
                            ctx.CancellationToken).ConfigureAwait(false);
                        if (!extractRes.IsSuccess)
                        {
                            return Result<string>.Failure(extractRes.Error);
                        }

                        var stagedApks = extractRes.Value;
                        ctx.ReportProgress(45, stagedApks.Count > 1
                            ? $"Installing {stagedApks.Count} extracted APKs via adb install-multiple..."
                            : $"Installing extracted APK '{Path.GetFileName(stagedApks[0])}' via adb install...");

                        var bundleInstallRes = stagedApks.Count > 1
                            ? await packageClient.InstallSplitApksAsync(validatedSerial, stagedApks, effectiveOptions, ctx.CancellationToken).ConfigureAwait(false)
                            : await packageClient.InstallApkAsync(validatedSerial, stagedApks[0], effectiveOptions, ctx.CancellationToken).ConfigureAwait(false);

                        if (bundleInstallRes.IsSuccess)
                        {
                            ctx.LogInfo($"Successfully installed '{displayName}' ({stagedApks.Count} APK component(s)).");
                        }

                        return bundleInstallRes;
                    }
                    finally
                    {
                        try
                        {
                            if (Directory.Exists(stagingDir))
                            {
                                Directory.Delete(stagingDir, recursive: true);
                            }
                        }
                        catch
                        {
                        }
                    }
                }

                ctx.ReportProgress(35, isSplit
                    ? $"Installing {distinctPaths.Length} split APKs via adb install-multiple..."
                    : $"Installing '{displayName}' via adb install...");

                var res = isSplit
                    ? await packageClient.InstallSplitApksAsync(validatedSerial, distinctPaths, effectiveOptions, ctx.CancellationToken).ConfigureAwait(false)
                    : await packageClient.InstallApkAsync(validatedSerial, distinctPaths[0], effectiveOptions, ctx.CancellationToken).ConfigureAwait(false);

                if (res.IsSuccess)
                {
                    ctx.LogInfo($"Successfully installed {displayName}.");
                }

                return res;
            },
        };

        return operationEngine.RunAsync(definition, cancellationToken);
    }

    public Task<(OperationRecord Record, Result Outcome)> UninstallPackageAsync(
        string serial,
        AndroidPackageSummary package,
        bool keepData = false,
        bool allowSystemUserUninstall = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        var deviceDisplay = ResolveDeviceDisplay(serial);
        var pkgName = package.PackageName;
        var isSystem = package.IsSystemApp;

        var details = new List<string>
        {
            $"Package: {pkgName.Value}",
            $"Category: {(isSystem ? "System Application" : "User-Installed Application")}",
            keepData
                ? "App data: Preserved (-k). Cached data and preferences remain on device."
                : "App data: Permanently erased upon uninstall.",
        };

        if (isSystem)
        {
            details.Add("System warning: Uninstalling a system package for user 0 (--user 0) can break dependent Android features or prevent booting if required by the ROM.");
        }

        var definition = new OperationDefinition<bool>
        {
            Name = $"Uninstall '{pkgName.Value}'",
            Category = OperationCategory.Applications,
            Risk = RiskLevel.High,
            DeviceSerial = serial,
            LockMode = DeviceLockMode.Exclusive,
            Timeout = TimeSpan.FromMinutes(1),
            Confirmation = new ConfirmationRequest
            {
                Title = isSystem ? "Confirm System Package Removal (User 0)" : "Confirm Application Uninstall",
                Message = isSystem
                    ? $"Remove system package '{pkgName.Value}' for the current user on '{deviceDisplay}'?"
                    : $"Uninstall '{pkgName.Value}' from '{deviceDisplay}'?",
                Risk = RiskLevel.High,
                DataLossPossible = !keepData,
                ConfirmButtonText = isSystem ? "Remove for User 0" : "Uninstall App",
                DeviceSerial = serial,
                DeviceName = deviceDisplay,
                Details = details,
            },
            ValidateAsync = ct =>
            {
                var ready = ValidateOnlineSystemDevice(serial, out _, out _);
                if (!ready.IsSuccess)
                {
                    return Task.FromResult(ready);
                }

                if (package.IsProtectedSystemPackage)
                {
                    return Task.FromResult(Result.Failure(
                        ErrorCode.PermissionDenied,
                        $"'{pkgName.Value}' is a critical Android OS system package and cannot be uninstalled."));
                }

                if (isSystem && !allowSystemUserUninstall)
                {
                    return Task.FromResult(Result.Failure(
                        ErrorCode.PermissionDenied,
                        $"'{pkgName.Value}' is a system package. Switch to Advanced Mode to remove non-critical system packages for user 0."));
                }

                return Task.FromResult(Result.Success());
            },
            ExecuteAsync = async ctx =>
            {
                var validatedSerial = DeviceSerial.Create(serial);
                ctx.ReportProgress(45, $"Uninstalling '{pkgName.Value}'...");
                var res = await packageClient.UninstallPackageAsync(
                    validatedSerial,
                    pkgName,
                    keepData: keepData,
                    forCurrentUserOnly: isSystem,
                    cancellationToken: ctx.CancellationToken).ConfigureAwait(false);

                if (!res.IsSuccess)
                {
                    return Result<bool>.Failure(res.Error);
                }

                ctx.LogInfo($"Uninstalled '{pkgName.Value}'.");
                if (isSystem)
                {
                    await TryRecordUndoAsync(
                        serial,
                        UndoActionKind.UninstallSystemPackage,
                        pkgName.Value,
                        "Installed (User 0)",
                        "Uninstalled (User 0)",
                        "App Manager system package removal (--user 0)",
                        ctx.CancellationToken).ConfigureAwait(false);
                }

                return Result<bool>.Success(true);
            },
        };

        return RunVoidAsync(definition, cancellationToken);
    }

    public Task<(OperationRecord Record, Result Outcome)> SetPackageEnabledAsync(
        string serial,
        AndroidPackageSummary package,
        bool enabled,
        bool allowSystemModification = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        var deviceDisplay = ResolveDeviceDisplay(serial);
        var pkgName = package.PackageName;
        var verb = enabled ? "Enable" : "Disable";

        ConfirmationRequest? confirmation = enabled
            ? null
            : new ConfirmationRequest
            {
                Title = package.IsSystemApp ? "Confirm Disabling System Package" : "Confirm Disabling Application",
                Message = $"Disable '{pkgName.Value}' on '{deviceDisplay}'?",
                Risk = package.IsSystemApp ? RiskLevel.High : RiskLevel.Medium,
                DataLossPossible = false,
                ConfirmButtonText = "Disable Package",
                DeviceSerial = serial,
                DeviceName = deviceDisplay,
                Details = package.IsSystemApp
                    ? [$"Package: {pkgName.Value}", "Disabling system packages may break dependent services. You can re-enable it from the Disabled filter."]
                    : [$"Package: {pkgName.Value}", "The app will be hidden and prevented from running until re-enabled."],
            };

        var definition = new OperationDefinition<bool>
        {
            Name = $"{verb} '{pkgName.Value}'",
            Category = OperationCategory.Applications,
            Risk = package.IsSystemApp && !enabled ? RiskLevel.High : RiskLevel.Low,
            DeviceSerial = serial,
            LockMode = DeviceLockMode.Exclusive,
            Timeout = TimeSpan.FromSeconds(30),
            Confirmation = confirmation,
            ValidateAsync = ct =>
            {
                var ready = ValidateOnlineSystemDevice(serial, out _, out _);
                if (!ready.IsSuccess)
                {
                    return Task.FromResult(ready);
                }

                if (!enabled && package.IsProtectedSystemPackage)
                {
                    return Task.FromResult(Result.Failure(
                        ErrorCode.PermissionDenied,
                        $"'{pkgName.Value}' is a critical Android OS component and cannot be disabled."));
                }

                if (!enabled && package.IsSystemApp && !allowSystemModification)
                {
                    return Task.FromResult(Result.Failure(
                        ErrorCode.PermissionDenied,
                        $"'{pkgName.Value}' is a system package. Switch to Advanced Mode to disable non-critical system packages."));
                }

                return Task.FromResult(Result.Success());
            },
            ExecuteAsync = async ctx =>
            {
                var validatedSerial = DeviceSerial.Create(serial);
                ctx.ReportProgress(50, $"{(enabled ? "Enabling" : "Disabling")} '{pkgName.Value}'...");
                var res = await packageClient.SetPackageEnabledAsync(validatedSerial, pkgName, enabled, ctx.CancellationToken).ConfigureAwait(false);
                if (!res.IsSuccess)
                {
                    return Result<bool>.Failure(res.Error);
                }

                ctx.LogInfo($"{(enabled ? "Enabled" : "Disabled")} '{pkgName.Value}'.");
                await TryRecordUndoAsync(
                    serial,
                    enabled ? UndoActionKind.EnablePackage : UndoActionKind.DisablePackage,
                    pkgName.Value,
                    enabled ? "Disabled" : "Enabled",
                    enabled ? "Enabled" : "Disabled",
                    "App Manager toggle",
                    ctx.CancellationToken).ConfigureAwait(false);
                return Result<bool>.Success(true);
            },
        };

        return RunVoidAsync(definition, cancellationToken);
    }

    public Task<(OperationRecord Record, Result Outcome)> ForceStopPackageAsync(
        string serial,
        AndroidPackageName packageName,
        CancellationToken cancellationToken = default)
    {
        var definition = new OperationDefinition<bool>
        {
            Name = $"Force Stop '{packageName.Value}'",
            Category = OperationCategory.Applications,
            Risk = RiskLevel.Low,
            DeviceSerial = serial,
            LockMode = DeviceLockMode.Exclusive,
            Timeout = TimeSpan.FromSeconds(25),
            ValidateAsync = ct => Task.FromResult(ValidateOnlineSystemDevice(serial, out _, out _)),
            ExecuteAsync = async ctx =>
            {
                var validatedSerial = DeviceSerial.Create(serial);
                ctx.ReportProgress(50, $"Stopping '{packageName.Value}'...");
                var res = await packageClient.ForceStopPackageAsync(validatedSerial, packageName, ctx.CancellationToken).ConfigureAwait(false);
                if (!res.IsSuccess)
                {
                    return Result<bool>.Failure(res.Error);
                }

                ctx.LogInfo($"Force-stopped '{packageName.Value}'.");
                return Result<bool>.Success(true);
            },
        };

        return RunVoidAsync(definition, cancellationToken);
    }

    public Task<(OperationRecord Record, Result Outcome)> LaunchPackageAsync(
        string serial,
        AndroidPackageSummary package,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        var pkgName = package.PackageName;

        var definition = new OperationDefinition<bool>
        {
            Name = $"Open '{pkgName.Value}'",
            Category = OperationCategory.Applications,
            Risk = RiskLevel.Low,
            DeviceSerial = serial,
            LockMode = DeviceLockMode.Shared,
            Timeout = TimeSpan.FromSeconds(25),
            ValidateAsync = ct =>
            {
                var ready = ValidateOnlineSystemDevice(serial, out _, out _);
                if (!ready.IsSuccess)
                {
                    return Task.FromResult(ready);
                }

                if (package.IsDisabled && !package.IsSleeping)
                {
                    return Task.FromResult(Result.Failure(
                        ErrorCode.ValidationFailed,
                        $"'{pkgName.Value}' is currently disabled. Enable it first before opening."));
                }

                return Task.FromResult(Result.Success());
            },
            ExecuteAsync = async ctx =>
            {
                var validatedSerial = DeviceSerial.Create(serial);
                ctx.ReportProgress(45, $"Launching '{pkgName.Value}' on device...");
                var res = await packageClient.LaunchPackageAsync(validatedSerial, pkgName, ctx.CancellationToken).ConfigureAwait(false);
                if (!res.IsSuccess)
                {
                    return Result<bool>.Failure(res.Error);
                }

                ctx.LogInfo($"Launched '{pkgName.Value}' on device.");
                return Result<bool>.Success(true);
            },
        };

        return RunVoidAsync(definition, cancellationToken);
    }

    public Task<(OperationRecord Record, Result<string> Outcome)> ExportApkAsync(
        string serial,
        AndroidPackageSummary package,
        string hostDestinationDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        var pkgName = package.PackageName;

        var definition = new OperationDefinition<string>
        {
            Name = $"Export APK '{pkgName.Value}'",
            Category = OperationCategory.Applications,
            Risk = RiskLevel.Low,
            DeviceSerial = serial,
            LockMode = DeviceLockMode.Shared,
            Timeout = TimeSpan.FromMinutes(3),
            ValidateAsync = ct =>
            {
                var ready = ValidateOnlineSystemDevice(serial, out _, out _);
                if (!ready.IsSuccess)
                {
                    return Task.FromResult(ready);
                }

                if (string.IsNullOrWhiteSpace(hostDestinationDirectory) || !Directory.Exists(hostDestinationDirectory))
                {
                    return Task.FromResult(Result.Failure(ErrorCode.ValidationFailed, "Choose an existing destination folder on this computer."));
                }

                return Task.FromResult(Result.Success());
            },
            ExecuteAsync = async ctx =>
            {
                var validatedSerial = DeviceSerial.Create(serial);
                var remoteApks = await ResolveExportApkPathsAsync(validatedSerial, package, ctx.CancellationToken)
                    .ConfigureAwait(false);

                if (remoteApks.Count == 0)
                {
                    return Result<string>.Failure(
                        ErrorCode.PermissionDenied,
                        $"Could not locate a readable APK path for '{pkgName.Value}' (Android package visibility may restrict access).");
                }

                if (remoteApks.Count == 1)
                {
                    return await ExportSingleApkAsync(
                        validatedSerial,
                        pkgName,
                        remoteApks[0],
                        hostDestinationDirectory,
                        ctx).ConfigureAwait(false);
                }

                return await ExportSplitApksBundleAsync(
                    validatedSerial,
                    pkgName,
                    remoteApks,
                    hostDestinationDirectory,
                    ctx).ConfigureAwait(false);
            },
        };

        return operationEngine.RunAsync(definition, cancellationToken);
    }

    public Task<(OperationRecord Record, Result Outcome)> ClearPackageDataAsync(
        string serial,
        AndroidPackageSummary package,
        bool allowSystemModification = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        var deviceDisplay = ResolveDeviceDisplay(serial);
        var pkgName = package.PackageName;

        var definition = new OperationDefinition<bool>
        {
            Name = $"Clear App Data '{pkgName.Value}'",
            Category = OperationCategory.Applications,
            Risk = RiskLevel.High,
            DeviceSerial = serial,
            LockMode = DeviceLockMode.Exclusive,
            Timeout = TimeSpan.FromSeconds(45),
            Confirmation = new ConfirmationRequest
            {
                Title = package.IsSystemApp ? "Confirm Clearing System App Data" : "Confirm Clear Application Data",
                Message = $"Permanently delete all local app data, databases, cache, and signed-in accounts for '{pkgName.Value}' on '{deviceDisplay}'?",
                Risk = RiskLevel.High,
                DataLossPossible = true,
                ConfirmButtonText = "Clear App Data",
                DeviceSerial = serial,
                DeviceName = deviceDisplay,
                Details =
                [
                    $"Package: {pkgName.Value}",
                    "Command: adb shell pm clear <package>",
                    "The APK remains installed, but all local user data for this app will be wiped permanently.",
                ],
            },
            ValidateAsync = ct =>
            {
                var ready = ValidateOnlineSystemDevice(serial, out _, out _);
                if (!ready.IsSuccess)
                {
                    return Task.FromResult(ready);
                }

                if (package.IsProtectedSystemPackage)
                {
                    return Task.FromResult(Result.Failure(
                        ErrorCode.PermissionDenied,
                        $"'{pkgName.Value}' is a critical Android OS component whose data cannot be wiped."));
                }

                if (package.IsSystemApp && !allowSystemModification)
                {
                    return Task.FromResult(Result.Failure(
                        ErrorCode.PermissionDenied,
                        $"'{pkgName.Value}' is a system package. Switch to Advanced Mode to clear system app data."));
                }

                return Task.FromResult(Result.Success());
            },
            ExecuteAsync = async ctx =>
            {
                var validatedSerial = DeviceSerial.Create(serial);
                ctx.ReportProgress(45, $"Clearing data for '{pkgName.Value}'...");
                var res = await packageClient.ClearPackageDataAsync(validatedSerial, pkgName, ctx.CancellationToken).ConfigureAwait(false);
                if (!res.IsSuccess)
                {
                    return Result<bool>.Failure(res.Error);
                }

                ctx.LogInfo($"Cleared application data for '{pkgName.Value}'.");
                return Result<bool>.Success(true);
            },
        };

        return RunVoidAsync(definition, cancellationToken);
    }

    public Task<(OperationRecord Record, Result Outcome)> SetPackagePermissionAsync(
        string serial,
        AndroidPackageSummary package,
        string permissionName,
        bool grant,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        var pkgName = package.PackageName;
        var verb = grant ? "Grant" : "Revoke";

        var definition = new OperationDefinition<bool>
        {
            Name = $"{verb} permission '{permissionName}' on '{pkgName.Value}'",
            Category = OperationCategory.Applications,
            Risk = RiskLevel.Medium,
            DeviceSerial = serial,
            LockMode = DeviceLockMode.Exclusive,
            Timeout = TimeSpan.FromSeconds(25),
            ValidateAsync = ct =>
            {
                var ready = ValidateOnlineSystemDevice(serial, out _, out _);
                if (!ready.IsSuccess)
                {
                    return Task.FromResult(ready);
                }

                if (!AndroidPackageDetails.IsValidPermissionName(permissionName))
                {
                    return Task.FromResult(Result.Failure(
                        ErrorCode.ValidationFailed,
                        $"'{permissionName}' is not a valid Android permission identifier."));
                }

                return Task.FromResult(Result.Success());
            },
            ExecuteAsync = async ctx =>
            {
                var validatedSerial = DeviceSerial.Create(serial);
                ctx.ReportProgress(50, $"{(grant ? "Granting" : "Revoking")} {permissionName}...");
                var res = grant
                    ? await packageClient.GrantPermissionAsync(validatedSerial, pkgName, permissionName, ctx.CancellationToken).ConfigureAwait(false)
                    : await packageClient.RevokePermissionAsync(validatedSerial, pkgName, permissionName, ctx.CancellationToken).ConfigureAwait(false);
                if (!res.IsSuccess)
                {
                    return Result<bool>.Failure(res.Error);
                }

                ctx.LogInfo($"{(grant ? "Granted" : "Revoked")} '{permissionName}' on '{pkgName.Value}'.");
                await TryRecordUndoAsync(
                    serial,
                    grant ? UndoActionKind.GrantPermission : UndoActionKind.RevokePermission,
                    $"{pkgName.Value}|{permissionName.Trim()}",
                    grant ? "Denied" : "Granted",
                    grant ? "Granted" : "Denied",
                    "App Manager permission toggle",
                    ctx.CancellationToken).ConfigureAwait(false);
                return Result<bool>.Success(true);
            },
        };

        return RunVoidAsync(definition, cancellationToken);
    }

    public Task<(OperationRecord Record, Result Outcome)> RestoreSystemPackageAsync(
        string serial,
        AndroidPackageName packageName,
        bool allowSystemModification = false,
        CancellationToken cancellationToken = default)
    {
        var deviceDisplay = ResolveDeviceDisplay(serial);

        var definition = new OperationDefinition<bool>
        {
            Name = $"Restore System Package '{packageName.Value}'",
            Category = OperationCategory.Applications,
            Risk = RiskLevel.Medium,
            DeviceSerial = serial,
            LockMode = DeviceLockMode.Exclusive,
            Timeout = TimeSpan.FromMinutes(1),
            Confirmation = new ConfirmationRequest
            {
                Title = "Confirm System Package Restore (User 0)",
                Message = $"Re-install existing system package '{packageName.Value}' for user 0 on '{deviceDisplay}'?",
                Risk = RiskLevel.Medium,
                DataLossPossible = false,
                ConfirmButtonText = "Restore System App",
                DeviceSerial = serial,
                DeviceName = deviceDisplay,
                Details =
                [
                    $"Package: {packageName.Value}",
                    "Command: adb shell cmd package install-existing <package>",
                    "Restores a pre-installed system package that was previously removed for user 0.",
                ],
            },
            ValidateAsync = ct =>
            {
                var ready = ValidateOnlineSystemDevice(serial, out _, out _);
                if (!ready.IsSuccess)
                {
                    return Task.FromResult(ready);
                }

                if (!allowSystemModification)
                {
                    return Task.FromResult(Result.Failure(
                        ErrorCode.PermissionDenied,
                        "Switch to Advanced Mode to restore uninstalled system packages for user 0."));
                }

                return Task.FromResult(Result.Success());
            },
            ExecuteAsync = async ctx =>
            {
                var validatedSerial = DeviceSerial.Create(serial);
                ctx.ReportProgress(45, $"Restoring '{packageName.Value}' for user 0...");
                var res = await packageClient.RestoreSystemPackageAsync(validatedSerial, packageName, ctx.CancellationToken)
                    .ConfigureAwait(false);
                if (!res.IsSuccess)
                {
                    return Result<bool>.Failure(res.Error);
                }

                ctx.LogInfo($"Restored system package '{packageName.Value}' for user 0.");
                return Result<bool>.Success(true);
            },
        };

        return RunVoidAsync(definition, cancellationToken);
    }

    private async Task TryRecordUndoAsync(
        string serial,
        UndoActionKind actionKind,
        string target,
        string previousState,
        string appliedState,
        string notes,
        CancellationToken cancellationToken)
    {
        if (undoRepository is null)
        {
            return;
        }

        try
        {
            var device = deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, serial, StringComparison.Ordinal));
            var identity = device is not null
                ? DeviceIdentityHasher.Compute(device)
                : DeviceIdentityHasher.Compute(null, serial);
            await undoRepository.RecordAsync(
                new UndoRecord
                {
                    Id = Guid.NewGuid(),
                    BatchId = null,
                    DeviceIdentity = identity,
                    DeviceSerial = serial,
                    ActionKind = actionKind,
                    Target = target,
                    PreviousState = previousState,
                    AppliedState = appliedState,
                    Notes = notes,
                    RecordedAt = DateTimeOffset.UtcNow,
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Never fail a succeeded ADB action if local undo journaling encounters contention.
        }
    }

    private async Task<(OperationRecord Record, Result Outcome)> RunVoidAsync(
        OperationDefinition<bool> definition,
        CancellationToken cancellationToken)
    {
        var (record, res) = await operationEngine.RunAsync(definition, cancellationToken).ConfigureAwait(false);
        return (record, res.IsSuccess ? Result.Success() : Result.Failure(res.Error));
    }

    private Result ValidateOnlineSystemDevice(string serial, out DeviceSerial validatedSerial, out AndroidDevice? device)
    {
        device = null;
        if (!DeviceSerial.TryCreate(serial, out var parsed))
        {
            validatedSerial = default;
            return Result.Failure(ErrorCode.ValidationFailed, "Device serial is invalid.");
        }

        validatedSerial = parsed.Value;
        var serialValue = validatedSerial.Value;
        var found = deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, serialValue, StringComparison.Ordinal));
        if (found is null)
        {
            return Result.Failure(ErrorCode.DeviceNotFound, $"Device '{validatedSerial.Value}' is no longer connected.");
        }

        if (found.Engine != DeviceEngine.Adb || found.Status != DeviceStatus.Online || found.Mode != DeviceMode.System)
        {
            return Result.Failure(
                ErrorCode.ValidationFailed,
                $"Application Manager requires an online ADB device in System mode (current state: {found.Engine} / {found.Status} / {found.Mode}).");
        }

        device = found;
        return Result.Success();
    }

    private async Task<List<RemotePath>> ResolveExportApkPathsAsync(
        DeviceSerial serial,
        AndroidPackageSummary package,
        CancellationToken cancellationToken)
    {
        var resolved = new List<RemotePath>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void TryAdd(string? rawPath)
        {
            if (!string.IsNullOrWhiteSpace(rawPath) && RemotePath.TryCreate(rawPath, out var remote) && seen.Add(remote.Value.Value))
            {
                resolved.Add(remote.Value);
            }
        }

        var detailsRes = await packageClient.GetPackageDetailsAsync(serial, package.PackageName, cancellationToken).ConfigureAwait(false);
        if (detailsRes.IsSuccess)
        {
            TryAdd(detailsRes.Value.BaseApkPath);
            foreach (var splitPath in detailsRes.Value.ApkPaths)
            {
                TryAdd(splitPath);
            }
        }

        TryAdd(package.BaseApkPath);
        return resolved;
    }

    private async Task<Result<string>> ExportSingleApkAsync(
        DeviceSerial serial,
        AndroidPackageName packageName,
        RemotePath remoteApk,
        string hostDestinationDirectory,
        IOperationContext ctx)
    {
        var finalPath = AllocateUniqueHostApkPath(hostDestinationDirectory, $"{packageName.Value}.apk");
        var tempPath = $"{finalPath}.{Guid.NewGuid():N}.droidforge.part";

        try
        {
            ctx.ReportProgress(25, $"Pulling '{remoteApk.FileName}' over ADB Sync...");
            long bytesWritten;
            await using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                var recv = await syncClient.ReceiveFileAsync(
                    serial,
                    remoteApk,
                    fs,
                    expectedTotalBytes: null,
                    progress: null,
                    cancellationToken: ctx.CancellationToken).ConfigureAwait(false);

                if (!recv.IsSuccess)
                {
                    return Result<string>.Failure(recv.Error);
                }

                bytesWritten = recv.Value;
                await fs.FlushAsync(ctx.CancellationToken).ConfigureAwait(false);
            }

            if (bytesWritten <= 0)
            {
                return Result<string>.Failure(ErrorCode.VerificationFailed, "Exported APK was empty (0 bytes).");
            }

            File.Move(tempPath, finalPath, overwrite: false);
            var sha = await ComputeSha256HexAsync(finalPath, ctx.CancellationToken).ConfigureAwait(false);
            ctx.LogInfo($"Exported '{packageName.Value}' ({bytesWritten:N0} bytes, SHA-256: {sha[..12]}...) to '{finalPath}'.");
            return Result<string>.Success(finalPath);
        }
        finally
        {
            DeleteStagingFileQuietly(tempPath);
        }
    }

    private async Task<Result<string>> ExportSplitApksBundleAsync(
        DeviceSerial serial,
        AndroidPackageName packageName,
        IReadOnlyList<RemotePath> remoteApks,
        string hostDestinationDirectory,
        IOperationContext ctx)
    {
        var finalPath = AllocateUniqueHostApkPath(hostDestinationDirectory, $"{packageName.Value}.apks");
        var tempPath = $"{finalPath}.{Guid.NewGuid():N}.droidforge.part";
        var usedEntryNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            long totalPayloadBytes = 0;
            await using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                using (var archive = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: true))
                {
                    for (var i = 0; i < remoteApks.Count; i++)
                    {
                        var remote = remoteApks[i];
                        var rawFileName = string.IsNullOrWhiteSpace(remote.FileName) ? $"split_{i}.apk" : remote.FileName;
                        var entryName = EnsureUniqueBundleEntryName(rawFileName, i, usedEntryNames);

                        var progress = 10 + ((i * 80.0) / remoteApks.Count);
                        ctx.ReportProgress(progress, $"Packing {entryName} ({i + 1}/{remoteApks.Count})...");

                        var entry = archive.CreateEntry(entryName, CompressionLevel.NoCompression);
                        await using var entryStream = entry.Open();
                        var recv = await syncClient.ReceiveFileAsync(
                            serial,
                            remote,
                            entryStream,
                            expectedTotalBytes: null,
                            progress: null,
                            cancellationToken: ctx.CancellationToken).ConfigureAwait(false);

                        if (!recv.IsSuccess)
                        {
                            return Result<string>.Failure(recv.Error);
                        }

                        if (recv.Value <= 0)
                        {
                            return Result<string>.Failure(
                                ErrorCode.VerificationFailed,
                                $"Exported split APK '{entryName}' was empty (0 bytes).");
                        }

                        totalPayloadBytes += recv.Value;
                    }
                }

                await fs.FlushAsync(ctx.CancellationToken).ConfigureAwait(false);
            }

            File.Move(tempPath, finalPath, overwrite: false);
            var sha = await ComputeSha256HexAsync(finalPath, ctx.CancellationToken).ConfigureAwait(false);
            ctx.LogInfo($"Exported '{packageName.Value}' split APK bundle ({remoteApks.Count} APKs, {totalPayloadBytes:N0} payload bytes, SHA-256: {sha[..12]}...) to '{finalPath}'.");
            return Result<string>.Success(finalPath);
        }
        finally
        {
            DeleteStagingFileQuietly(tempPath);
        }
    }

    private static string EnsureUniqueBundleEntryName(string fileName, int index, HashSet<string> usedNames)
    {
        var safeName = Path.GetFileName(fileName);
        if (string.IsNullOrWhiteSpace(safeName) || safeName is "." or "..")
        {
            safeName = $"split_{index}.apk";
        }

        if (!safeName.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
        {
            safeName += ".apk";
        }

        if (usedNames.Add(safeName))
        {
            return safeName;
        }

        var stem = Path.GetFileNameWithoutExtension(safeName);
        var candidate = $"{stem}_{index}.apk";
        while (!usedNames.Add(candidate))
        {
            candidate = $"{stem}_{Guid.NewGuid():N}.apk";
        }

        return candidate;
    }

    private static void DeleteStagingFileQuietly(string path)
    {
        if (File.Exists(path))
        {
            try
            {
                File.Delete(path);
            }
            catch
            {
                // Best-effort cleanup for staging files.
            }
        }
    }

    private string ResolveDeviceDisplay(string serial) =>
        deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, serial, StringComparison.Ordinal))?.DisplayName ?? serial;

    private static string AllocateUniqueHostApkPath(string directory, string baseFileName)
    {
        var candidate = Path.Combine(directory, baseFileName);
        if (!File.Exists(candidate))
        {
            return candidate;
        }

        var stem = Path.GetFileNameWithoutExtension(baseFileName);
        var ext = Path.GetExtension(baseFileName);
        for (var i = 1; i <= 999; i++)
        {
            candidate = Path.Combine(directory, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }

        return Path.Combine(directory, $"{stem}_{Guid.NewGuid():N}{ext}");
    }

    private static async Task<string> ComputeSha256HexAsync(string path, CancellationToken ct)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        var hash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
