using System.Text;
using System.Text.Json;
using DroidForge.Application.Operations;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using Microsoft.Extensions.Logging;

namespace DroidForge.Application.Services;

public interface IRepairCenterService
{
    IReadOnlyList<MaintenanceWorkflowDescriptor> MaintenanceWorkflows { get; }

    Task<Result<DeviceHealthReport>> RunHealthReportAsync(string serial, CancellationToken cancellationToken = default);

    Task<Result<IReadOnlyList<DeviceHealthReport>>> GetReportHistoryAsync(int limit = 25, CancellationToken cancellationToken = default);

    Task<Result<LogcatCaptureResult>> CaptureLogcatAsync(
        string serial,
        LogcatBuffer buffer,
        int maxLines,
        bool applyPrivacyRedaction = true,
        CancellationToken cancellationToken = default);

    Task<Result<string>> ExecuteMaintenanceWorkflowAsync(
        string? serial,
        MaintenanceWorkflowKind kind,
        CancellationToken cancellationToken = default);

    Task<Result<string>> ExportDiagnosticsBundleAsync(
        DeviceHealthReport? report,
        LogcatCaptureResult? logcat,
        string destinationFolder,
        CancellationToken cancellationToken = default);

    Task<Result<string>> ExportDiagnosticsBundleAsync(
        DeviceHealthReport? report,
        LogcatCaptureResult? logcat,
        MemoryDiagnosticsSummary? memory,
        string destinationFolder,
        CancellationToken cancellationToken = default) =>
        ExportDiagnosticsBundleAsync(report, logcat, destinationFolder, cancellationToken);

    Task<Result> StreamLogcatAsync(
        string serial,
        LogcatBuffer buffer,
        int tailLines,
        Action<string> onLine,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result.Failure(ErrorCode.CommandFailed, "StreamLogcatAsync is not implemented by this service."));

    Task<Result<MemoryDiagnosticsSummary>> GetMemoryDiagnosticsAsync(
        string serial,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<MemoryDiagnosticsSummary>.Failure(
            ErrorCode.CommandFailed,
            "GetMemoryDiagnosticsAsync is not implemented by this service."));

    Task<Result<AppRuntimeProfile>> ProfileAppAsync(
        string serial,
        string packageName,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<AppRuntimeProfile>.Failure(
            ErrorCode.CommandFailed,
            "ProfileAppAsync is not implemented by this service."));

    Task<Result<UiHierarchyDumpResult>> DumpUiHierarchyAsync(
        string serial,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<UiHierarchyDumpResult>.Failure(
            ErrorCode.CommandFailed,
            "DumpUiHierarchyAsync is not implemented by this service."));

    Task<Result<string>> LaunchDeepLinkAsync(
        string serial,
        string rawUri,
        string? targetPackage = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<string>.Failure(
            ErrorCode.CommandFailed,
            "LaunchDeepLinkAsync is not implemented by this service."));

    Task<Result<string>> TapUiCoordinateAsync(
        string serial,
        int x,
        int y,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<string>.Failure(
            ErrorCode.CommandFailed,
            "TapUiCoordinateAsync is not implemented by this service."));

    Task<Result<string>> TapUiNodeAsync(
        string serial,
        UiHierarchyNode node,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<string>.Failure(
            ErrorCode.CommandFailed,
            "TapUiNodeAsync is not implemented by this service."));

    Task<Result<CrashAnrDiagnosticsReport>> ExtractCrashAnrDiagnosticsAsync(
        string serial,
        string? packageName = null,
        bool applyPrivacyRedaction = true,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<CrashAnrDiagnosticsReport>.Failure(
            ErrorCode.CommandFailed,
            "ExtractCrashAnrDiagnosticsAsync is not implemented by this service."));

    Task<Result<FrameJankReport>> CaptureFrameJankAsync(
        string serial,
        string packageName,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<FrameJankReport>.Failure(
            ErrorCode.CommandFailed,
            "CaptureFrameJankAsync is not implemented by this service."));

    Task<Result<PerfettoTraceResult>> CapturePerfettoTraceAsync(
        string serial,
        PerfettoTracePreset preset,
        int durationSeconds,
        int bufferSizeMb,
        string destinationTracePath,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<PerfettoTraceResult>.Failure(
            ErrorCode.CommandFailed,
            "CapturePerfettoTraceAsync is not implemented by this service."));
}

public sealed class RepairCenterService(
    IAdbClient adbClient,
    IAdbDiagnosticsClient diagnosticsClient,
    IAdbPackageClient packageClient,
    IDeviceRegistry deviceRegistry,
    IDiagnosticReportRepository reportRepository,
    IOperationEngine operationEngine,
    TimeProvider timeProvider,
    ILogger<RepairCenterService> logger,
    ICompanionSessionService? companionSessionService = null) : IRepairCenterService
{
    private static readonly JsonSerializerOptions ExportJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public IReadOnlyList<MaintenanceWorkflowDescriptor> MaintenanceWorkflows { get; } =
    [
        new(
            MaintenanceWorkflowKind.TrimAppCaches,
            "Trim Temporary App Caches (256 MB)",
            "Asks Android Package Manager (pm trim-caches) to reclaim temporary cache files across installed apps.",
            "Online device in normal ADB System mode.",
            "No user data, accounts, or documents are deleted. Apps regenerate caches automatically.",
            RiskLevel.Low),
        new(
            MaintenanceWorkflowKind.RestartAdbServer,
            "Restart Host ADB Daemon",
            "Stops and restarts the local ADB server (kill-server -> start-server) to recover stale USB transports.",
            "Valid Android Platform-Tools adb binary configured on host.",
            "No device data is modified. Active ADB transfers will be interrupted.",
            RiskLevel.Low),
        new(
            MaintenanceWorkflowKind.RebootNormal,
            "Controlled Normal Reboot",
            "Performs an orderly Android OS restart via adb reboot.",
            "Online device in ADB mode.",
            "No user data is erased; save open apps on the phone before continuing.",
            RiskLevel.Medium),
        new(
            MaintenanceWorkflowKind.RebootRecovery,
            "Reboot to Android Recovery",
            "Reboots the device into its stock or custom Recovery environment via adb reboot recovery.",
            "Online device in ADB System mode.",
            "Entering Recovery does not erase data by itself, but destructive options exist inside the recovery menu.",
            RiskLevel.Medium),
        new(
            MaintenanceWorkflowKind.RebootBootloader,
            "Reboot to Bootloader / Fastboot",
            "Reboots the device into Bootloader/Fastboot mode via adb reboot bootloader.",
            "Online device in ADB System mode.",
            "Entering Bootloader mode is non-destructive; use Fastboot reboot to return to Android.",
            RiskLevel.Medium),
    ];

    public async Task<Result<DeviceHealthReport>> RunHealthReportAsync(
        string serial,
        CancellationToken cancellationToken = default)
    {
        var validated = ValidateOnlineAdbDevice(serial);
        if (!validated.IsSuccess)
        {
            return Result<DeviceHealthReport>.Failure(validated.Error);
        }

        var (device, validatedSerial) = validated.Value;
        var def = new OperationDefinition<DeviceHealthReport>
        {
            Name = $"Run health diagnostics on {device.DisplayName}",
            Category = OperationCategory.Diagnostics,
            Risk = RiskLevel.None,
            DeviceSerial = validatedSerial.Value,
            LockMode = DeviceLockMode.Shared,
            ExecuteAsync = async ctx =>
            {
                var ct = ctx.CancellationToken;
                var checks = new List<DeviceHealthCheckItem>();
                var score = 100;

                ctx.ReportProgress(0.15, "Checking internal /data storage...");
                var dataStorage = await adbClient.GetStorageAsync(validatedSerial, ct).ConfigureAwait(false);
                checks.Add(EvaluateStorageCheck("Storage", "Internal /data Partition", dataStorage, ref score));

                ctx.ReportProgress(0.35, "Checking shared /sdcard storage...");
                var sharedStorage = await adbClient.GetSharedStorageAsync(validatedSerial, ct).ConfigureAwait(false);
                checks.Add(EvaluateStorageCheck("Storage", "Shared /sdcard Storage", sharedStorage, ref score));

                ctx.ReportProgress(0.55, "Checking battery level & thermal state...");
                var battery = await adbClient.GetBatteryAsync(validatedSerial, ct).ConfigureAwait(false);
                checks.AddRange(EvaluateBatteryChecks(battery, ref score));

                ctx.ReportProgress(0.75, "Checking Android Package Manager status...");
                var packages = await packageClient.ListPackagesAsync(validatedSerial, device.Info?.SdkLevel, ct).ConfigureAwait(false);
                checks.Add(EvaluatePackageManagerCheck(packages, ref score));

                ctx.ReportProgress(0.88, "Checking system uptime & security posture...");
                var uptime = await adbClient.GetUptimeAsync(validatedSerial, ct).ConfigureAwait(false);
                checks.Add(EvaluateUptimeCheck(uptime, ref score));
                checks.Add(EvaluateSecurityPostureCheck(device, ref score));

                score = Math.Clamp(score, 0, 100);
                var overall = checks.Any(c => c.Status == HealthCheckStatus.Critical)
                    ? HealthCheckStatus.Critical
                    : checks.Any(c => c.Status == HealthCheckStatus.Warning)
                        ? HealthCheckStatus.Warning
                        : HealthCheckStatus.Healthy;

                var report = new DeviceHealthReport(
                    Id: Guid.NewGuid().ToString("N"),
                    DeviceSerial: validatedSerial.Value,
                    DeviceModel: device.Info?.Model ?? device.DisplayName,
                    AndroidVersion: device.Info?.AndroidVersion,
                    CreatedAt: timeProvider.GetUtcNow(),
                    HealthScore: score,
                    OverallStatus: overall,
                    Checks: checks);

                try
                {
                    await reportRepository.SaveAsync(report, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Could not persist diagnostic report to SQLite.");
                }

                ctx.ReportProgress(1.0, $"Health score {score}/100 ({overall}).");
                return Result<DeviceHealthReport>.Success(report);
            },
        };

        var (_, outcome) = await operationEngine.RunAsync(def, cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    public async Task<Result<AppRuntimeProfile>> ProfileAppAsync(
        string serial,
        string packageName,
        CancellationToken cancellationToken = default)
    {
        var validated = ValidateOnlineAdbDevice(serial);
        if (!validated.IsSuccess)
        {
            return Result<AppRuntimeProfile>.Failure(validated.Error);
        }

        if (!AndroidPackageName.TryCreate(packageName, out var pkg, out var pkgErr) || pkg is not { } validPkg)
        {
            return Result<AppRuntimeProfile>.Failure(ErrorCode.ValidationFailed, pkgErr ?? "Enter a valid Android application package name (e.g., com.example.app).");
        }

        var (device, validatedSerial) = validated.Value;
        var def = new OperationDefinition<AppRuntimeProfile>
        {
            Name = $"Profile app '{validPkg.Value}' on {device.DisplayName}",
            Category = OperationCategory.Diagnostics,
            Risk = RiskLevel.None,
            DeviceSerial = validatedSerial.Value,
            LockMode = DeviceLockMode.Shared,
            ExecuteAsync = ctx => diagnosticsClient.ProfileAppAsync(validatedSerial, validPkg, ctx.CancellationToken),
        };

        var (_, outcome) = await operationEngine.RunAsync(def, cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    public async Task<Result<CrashAnrDiagnosticsReport>> ExtractCrashAnrDiagnosticsAsync(
        string serial,
        string? packageName = null,
        bool applyPrivacyRedaction = true,
        CancellationToken cancellationToken = default)
    {
        var validated = ValidateOnlineAdbDevice(serial);
        if (!validated.IsSuccess)
        {
            return Result<CrashAnrDiagnosticsReport>.Failure(validated.Error);
        }

        AndroidPackageName? pkgObj = null;
        if (!string.IsNullOrWhiteSpace(packageName))
        {
            if (!AndroidPackageName.TryCreate(packageName, out var parsedPkg, out var pkgErr) || parsedPkg is not { } validPkg)
            {
                return Result<CrashAnrDiagnosticsReport>.Failure(ErrorCode.ValidationFailed, pkgErr ?? $"Invalid Android package name '{packageName}'.");
            }

            pkgObj = validPkg;
        }

        var (device, validatedSerial) = validated.Value;
        var def = new OperationDefinition<CrashAnrDiagnosticsReport>
        {
            Name = $"Extract Crash & ANR diagnostics on {device.DisplayName}",
            Category = OperationCategory.Diagnostics,
            Risk = RiskLevel.None,
            DeviceSerial = validatedSerial.Value,
            LockMode = DeviceLockMode.Shared,
            ExecuteAsync = async ctx =>
            {
                ctx.ReportProgress(0.30, "Collecting DropBox crash/ANR, exit-info & crash buffer...");
                var res = await diagnosticsClient.CaptureCrashAnrDiagnosticsAsync(
                    validatedSerial,
                    pkgObj,
                    applyPrivacyRedaction,
                    ctx.CancellationToken).ConfigureAwait(false);
                if (res.IsSuccess)
                {
                    ctx.ReportProgress(1.0, res.Value.Summary);
                }

                return res;
            },
        };

        var (_, outcome) = await operationEngine.RunAsync(def, cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    public async Task<Result<FrameJankReport>> CaptureFrameJankAsync(
        string serial,
        string packageName,
        CancellationToken cancellationToken = default)
    {
        var validated = ValidateOnlineAdbDevice(serial);
        if (!validated.IsSuccess)
        {
            return Result<FrameJankReport>.Failure(validated.Error);
        }

        if (!AndroidPackageName.TryCreate(packageName, out var pkg, out var pkgErr) || pkg is not { } validPkg)
        {
            return Result<FrameJankReport>.Failure(ErrorCode.ValidationFailed, pkgErr ?? "Enter a valid Android application package name.");
        }

        var (device, validatedSerial) = validated.Value;
        var def = new OperationDefinition<FrameJankReport>
        {
            Name = $"Capture frame-jank stats '{validPkg.Value}' on {device.DisplayName}",
            Category = OperationCategory.Diagnostics,
            Risk = RiskLevel.None,
            DeviceSerial = validatedSerial.Value,
            LockMode = DeviceLockMode.Shared,
            ExecuteAsync = ctx => diagnosticsClient.CaptureFrameJankAsync(validatedSerial, validPkg, ctx.CancellationToken),
        };

        var (_, outcome) = await operationEngine.RunAsync(def, cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    public async Task<Result<PerfettoTraceResult>> CapturePerfettoTraceAsync(
        string serial,
        PerfettoTracePreset preset,
        int durationSeconds,
        int bufferSizeMb,
        string destinationTracePath,
        CancellationToken cancellationToken = default)
    {
        var validated = ValidateOnlineAdbDevice(serial);
        if (!validated.IsSuccess)
        {
            return Result<PerfettoTraceResult>.Failure(validated.Error);
        }

        if (!Enum.IsDefined(preset))
        {
            return Result<PerfettoTraceResult>.Failure(ErrorCode.ValidationFailed, "Unsupported Perfetto trace preset.");
        }

        if (!AppProfilerAndUiParser.ValidateLocalTraceDestination(destinationTracePath, out var safeOutPath, out var pathErr)
            || string.IsNullOrWhiteSpace(safeOutPath))
        {
            return Result<PerfettoTraceResult>.Failure(ErrorCode.ValidationFailed, pathErr ?? "Invalid Perfetto trace output path.");
        }

        var safeDuration = Math.Clamp(durationSeconds, 5, 30);
        var safeBufferMb = Math.Clamp(bufferSizeMb, 4, 64);
        var (device, validatedSerial) = validated.Value;

        var def = new OperationDefinition<PerfettoTraceResult>
        {
            Name = $"Capture {preset} Perfetto trace ({safeDuration}s) on {device.DisplayName}",
            Category = OperationCategory.Diagnostics,
            Risk = RiskLevel.Low,
            Timeout = TimeSpan.FromSeconds(safeDuration + 150),
            DeviceSerial = validatedSerial.Value,
            LockMode = DeviceLockMode.Shared,
            ExecuteAsync = async ctx =>
            {
                ctx.ReportProgress(0.20, $"Recording {preset} Perfetto trace for {safeDuration}s...");
                var res = await diagnosticsClient.CapturePerfettoTraceAsync(
                    validatedSerial,
                    preset,
                    safeDuration,
                    safeBufferMb,
                    safeOutPath,
                    ctx.CancellationToken).ConfigureAwait(false);
                if (res.IsSuccess)
                {
                    ctx.ReportProgress(1.0, res.Value.Summary);
                }

                return res;
            },
        };

        var (_, outcome) = await operationEngine.RunAsync(def, cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    public async Task<Result<UiHierarchyDumpResult>> DumpUiHierarchyAsync(
        string serial,
        CancellationToken cancellationToken = default)
    {
        var validated = ValidateOnlineAdbDevice(serial);
        if (!validated.IsSuccess)
        {
            return Result<UiHierarchyDumpResult>.Failure(validated.Error);
        }

        var (device, validatedSerial) = validated.Value;
        var def = new OperationDefinition<UiHierarchyDumpResult>
        {
            Name = $"Dump foreground UI hierarchy on {device.DisplayName}",
            Category = OperationCategory.Diagnostics,
            Risk = RiskLevel.None,
            DeviceSerial = validatedSerial.Value,
            LockMode = DeviceLockMode.Shared,
            ExecuteAsync = ctx => diagnosticsClient.DumpUiHierarchyAsync(validatedSerial, ctx.CancellationToken),
        };

        var (_, outcome) = await operationEngine.RunAsync(def, cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    public async Task<Result<string>> LaunchDeepLinkAsync(
        string serial,
        string rawUri,
        string? targetPackage = null,
        CancellationToken cancellationToken = default)
    {
        var validated = ValidateOnlineAdbDevice(serial);
        if (!validated.IsSuccess)
        {
            return Result<string>.Failure(validated.Error);
        }

        if (!AppProfilerAndUiParser.ValidateDeepLinkUri(rawUri, out var parsedUri, out var uriErr) || parsedUri is null)
        {
            return Result<string>.Failure(ErrorCode.ValidationFailed, uriErr ?? "Invalid deep-link URI.");
        }

        AndroidPackageName? pkgObj = null;
        if (!string.IsNullOrWhiteSpace(targetPackage))
        {
            if (!AndroidPackageName.TryCreate(targetPackage, out var parsedPkg, out var pkgErr) || parsedPkg is not { } validPkg)
            {
                return Result<string>.Failure(ErrorCode.ValidationFailed, pkgErr ?? $"Invalid target package name: '{targetPackage}'.");
            }

            pkgObj = validPkg;
        }

        var (device, validatedSerial) = validated.Value;
        var def = new OperationDefinition<string>
        {
            Name = $"Launch deep-link ({parsedUri.Scheme}) on {device.DisplayName}",
            Category = OperationCategory.Diagnostics,
            Risk = RiskLevel.Low,
            DeviceSerial = validatedSerial.Value,
            LockMode = DeviceLockMode.Exclusive,
            Confirmation = new ConfirmationRequest
            {
                Title = "Launch Deep-Link / Intent",
                Message = $"Send ACTION_VIEW deep-link to {device.DisplayName}?",
                Risk = RiskLevel.Low,
                ConfirmButtonText = "Launch URI",
                DeviceSerial = validatedSerial.Value,
                DeviceName = device.DisplayName,
                Details = [$"URI: {parsedUri.OriginalString}", pkgObj is { } p ? $"Target Package: {p.Value}" : "Target: Default Activity Resolver"],
            },
            ExecuteAsync = ctx => diagnosticsClient.LaunchDeepLinkAsync(validatedSerial, parsedUri.OriginalString, pkgObj, ctx.CancellationToken),
        };

        var (_, outcome) = await operationEngine.RunAsync(def, cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    public async Task<Result<string>> TapUiCoordinateAsync(
        string serial,
        int x,
        int y,
        CancellationToken cancellationToken = default)
    {
        var validated = ValidateOnlineAdbDevice(serial);
        if (!validated.IsSuccess)
        {
            return Result<string>.Failure(validated.Error);
        }

        if (x is < 0 or > 10_000 || y is < 0 or > 10_000)
        {
            return Result<string>.Failure(ErrorCode.ValidationFailed, $"Tap coordinates ({x}, {y}) are outside supported bounds [0..10000].");
        }

        var (device, validatedSerial) = validated.Value;
        var def = new OperationDefinition<string>
        {
            Name = $"Tap UI ({x}, {y}) on {device.DisplayName}",
            Category = OperationCategory.Diagnostics,
            Risk = RiskLevel.Low,
            DeviceSerial = validatedSerial.Value,
            LockMode = DeviceLockMode.Exclusive,
            ExecuteAsync = ctx => diagnosticsClient.InjectTapAsync(validatedSerial, x, y, ctx.CancellationToken),
        };

        var (_, outcome) = await operationEngine.RunAsync(def, cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    public Task<Result<string>> TapUiNodeAsync(
        string serial,
        UiHierarchyNode node,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (!AppProfilerAndUiParser.TryParseBoundsCenter(node.Bounds, out var cx, out var cy, out _, out _))
        {
            return Task.FromResult(Result<string>.Failure(
                ErrorCode.ValidationFailed,
                $"UI node '{node.DisplaySummary}' does not expose valid tappable pixel bounds ({node.Bounds})."));
        }

        return TapUiCoordinateAsync(serial, cx, cy, cancellationToken);
    }

    public async Task<Result<IReadOnlyList<DeviceHealthReport>>> GetReportHistoryAsync(
        int limit = 25,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var list = await reportRepository.GetRecentAsync(limit, cancellationToken).ConfigureAwait(false);
            return Result<IReadOnlyList<DeviceHealthReport>>.Success(list);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to read diagnostic report history.");
            return Result<IReadOnlyList<DeviceHealthReport>>.Failure(ErrorCode.StorageError, "Failed to read diagnostic history.", ex.Message);
        }
    }

    public async Task<Result<LogcatCaptureResult>> CaptureLogcatAsync(
        string serial,
        LogcatBuffer buffer,
        int maxLines,
        bool applyPrivacyRedaction = true,
        CancellationToken cancellationToken = default)
    {
        var validated = ValidateOnlineAdbDevice(serial);
        if (!validated.IsSuccess)
        {
            return Result<LogcatCaptureResult>.Failure(validated.Error);
        }

        var (device, validatedSerial) = validated.Value;
        var def = new OperationDefinition<LogcatCaptureResult>
        {
            Name = $"Capture {buffer} logcat from {device.DisplayName}",
            Category = OperationCategory.Diagnostics,
            Risk = RiskLevel.None,
            DeviceSerial = validatedSerial.Value,
            LockMode = DeviceLockMode.Shared,
            ExecuteAsync = async ctx =>
            {
                ctx.ReportProgress(0.25, $"Reading Android '{buffer}' log buffer...");
                var rawRes = await diagnosticsClient.CaptureLogcatAsync(validatedSerial, buffer, maxLines, ctx.CancellationToken)
                    .ConfigureAwait(false);
                if (!rawRes.IsSuccess)
                {
                    return Result<LogcatCaptureResult>.Failure(rawRes.Error);
                }

                var raw = rawRes.Value;
                string finalContent;
                int redactedCount;
                if (applyPrivacyRedaction)
                {
                    (finalContent, redactedCount) = LogcatPrivacyRedactor.Redact(raw, validatedSerial.Value);
                }
                else
                {
                    finalContent = raw;
                    redactedCount = 0;
                }

                var lines = string.IsNullOrEmpty(finalContent)
                    ? 0
                    : finalContent.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;

                ctx.ReportProgress(1.0, $"Captured {lines} lines ({redactedCount} sensitive matches redacted).");
                return Result<LogcatCaptureResult>.Success(new LogcatCaptureResult(
                    DeviceSerial: validatedSerial.Value,
                    Buffer: buffer,
                    LineCount: lines,
                    PrivacyRedacted: applyPrivacyRedaction,
                    RedactedMatches: redactedCount,
                    CapturedAt: timeProvider.GetUtcNow(),
                    Content: finalContent));
            },
        };

        var (_, outcome) = await operationEngine.RunAsync(def, cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    public async Task<Result<string>> ExecuteMaintenanceWorkflowAsync(
        string? serial,
        MaintenanceWorkflowKind kind,
        CancellationToken cancellationToken = default)
    {
        var descriptor = MaintenanceWorkflows.First(w => w.Kind == kind);

        if (kind == MaintenanceWorkflowKind.RestartAdbServer)
        {
            var serverDef = new OperationDefinition<string>
            {
                Name = descriptor.Title,
                Category = OperationCategory.Maintenance,
                Risk = descriptor.Risk,
                LockMode = DeviceLockMode.None,
                Confirmation = new ConfirmationRequest
                {
                    Title = descriptor.Title,
                    Message = descriptor.Description,
                    Risk = descriptor.Risk,
                    DataLossPossible = false,
                    ConfirmButtonText = "Restart ADB Server",
                    Details = [$"Prerequisites: {descriptor.Prerequisites}", $"Disclosure: {descriptor.DataLossDisclosure}"],
                },
                ExecuteAsync = async ctx =>
                {
                    await adbClient.KillServerAsync(ctx.CancellationToken).ConfigureAwait(false);
                    var start = await adbClient.StartServerAsync(ctx.CancellationToken).ConfigureAwait(false);
                    if (!start.IsSuccess)
                    {
                        return Result<string>.Failure(start.Error);
                    }

                    deviceRegistry.InvalidateCache();
                    await deviceRegistry.RefreshAsync(ctx.CancellationToken).ConfigureAwait(false);
                    return Result<string>.Success("Host ADB server restarted and device registry refreshed.");
                },
            };

            var (_, serverOut) = await operationEngine.RunAsync(serverDef, cancellationToken).ConfigureAwait(false);
            return serverOut;
        }

        var validated = ValidateOnlineAdbDevice(serial ?? string.Empty);
        if (!validated.IsSuccess)
        {
            return Result<string>.Failure(validated.Error);
        }

        var (device, validatedSerial) = validated.Value;
        var def = new OperationDefinition<string>
        {
            Name = $"{descriptor.Title} ({device.DisplayName})",
            Category = OperationCategory.Maintenance,
            Risk = descriptor.Risk,
            DeviceSerial = validatedSerial.Value,
            LockMode = DeviceLockMode.Exclusive,
            Confirmation = new ConfirmationRequest
            {
                Title = descriptor.Title,
                Message = $"{descriptor.Description}\n\nTarget: {device.DisplayName}",
                Risk = descriptor.Risk,
                DataLossPossible = false,
                ConfirmButtonText = "Run Workflow",
                DeviceSerial = validatedSerial.Value,
                DeviceName = device.DisplayName,
                Details = [$"Prerequisites: {descriptor.Prerequisites}", $"Data-Loss Disclosure: {descriptor.DataLossDisclosure}"],
            },
            ExecuteAsync = async ctx =>
            {
                var ct = ctx.CancellationToken;
                return kind switch
                {
                    MaintenanceWorkflowKind.TrimAppCaches =>
                        await diagnosticsClient.TrimAppCachesAsync(validatedSerial, "256M", ct).ConfigureAwait(false),
                    MaintenanceWorkflowKind.RebootNormal =>
                        ToMessageResult(await adbClient.RebootAsync(validatedSerial, RebootMode.System, ct).ConfigureAwait(false), "Sent orderly reboot command."),
                    MaintenanceWorkflowKind.RebootRecovery =>
                        ToMessageResult(await adbClient.RebootAsync(validatedSerial, RebootMode.Recovery, ct).ConfigureAwait(false), "Device rebooting to Android Recovery."),
                    MaintenanceWorkflowKind.RebootBootloader =>
                        ToMessageResult(await adbClient.RebootAsync(validatedSerial, RebootMode.Bootloader, ct).ConfigureAwait(false), "Device rebooting to Bootloader/Fastboot."),
                    _ => Result<string>.Failure(ErrorCode.InvalidArgument, "Unsupported maintenance workflow."),
                };
            },
        };

        var (_, outcome) = await operationEngine.RunAsync(def, cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    public Task<Result> StreamLogcatAsync(
        string serial,
        LogcatBuffer buffer,
        int tailLines,
        Action<string> onLine,
        CancellationToken cancellationToken = default)
    {
        var validated = ValidateOnlineAdbDevice(serial);
        if (!validated.IsSuccess)
        {
            return Task.FromResult(Result.Failure(validated.Error));
        }

        return diagnosticsClient.StreamLogcatAsync(
            validated.Value.Serial,
            buffer,
            tailLines,
            onLine,
            cancellationToken);
    }

    public async Task<Result<MemoryDiagnosticsSummary>> GetMemoryDiagnosticsAsync(
        string serial,
        CancellationToken cancellationToken = default)
    {
        var validated = ValidateOnlineAdbDevice(serial);
        if (!validated.IsSuccess)
        {
            return Result<MemoryDiagnosticsSummary>.Failure(validated.Error);
        }

        var (device, validatedSerial) = validated.Value;
        var def = new OperationDefinition<MemoryDiagnosticsSummary>
        {
            Name = $"Inspect RAM & top processes on {device.DisplayName}",
            Category = OperationCategory.Diagnostics,
            Risk = RiskLevel.None,
            DeviceSerial = validatedSerial.Value,
            LockMode = DeviceLockMode.Shared,
            ExecuteAsync = async ctx =>
            {
                ctx.ReportProgress(0.35, "Querying Android memory diagnostics (dumpsys meminfo)...");
                var res = await diagnosticsClient.GetMemoryDiagnosticsAsync(validatedSerial, ctx.CancellationToken)
                    .ConfigureAwait(false);
                if (!res.IsSuccess)
                {
                    return Result<MemoryDiagnosticsSummary>.Failure(res.Error);
                }

                ctx.ReportProgress(1.0, res.Value.OverviewSummary);
                return res;
            },
        };

        var (_, outcome) = await operationEngine.RunAsync(def, cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    public Task<Result<string>> ExportDiagnosticsBundleAsync(
        DeviceHealthReport? report,
        LogcatCaptureResult? logcat,
        string destinationFolder,
        CancellationToken cancellationToken = default) =>
        ExportDiagnosticsBundleAsync(report, logcat, null, destinationFolder, cancellationToken);

    public async Task<Result<string>> ExportDiagnosticsBundleAsync(
        DeviceHealthReport? report,
        LogcatCaptureResult? logcat,
        MemoryDiagnosticsSummary? memory,
        string destinationFolder,
        CancellationToken cancellationToken = default)
    {
        if (report is null && logcat is null && memory is null)
        {
            return Result<string>.Failure(ErrorCode.ValidationFailed, "Run a health check, memory inspection, or capture logcat before exporting.");
        }

        if (string.IsNullOrWhiteSpace(destinationFolder))
        {
            return Result<string>.Failure(ErrorCode.ValidationFailed, "Destination folder is required.");
        }

        try
        {
            Directory.CreateDirectory(destinationFolder);
            var stamp = timeProvider.GetUtcNow().ToString("yyyyMMdd_HHmmss");
            var outDir = Path.Combine(destinationFolder, $"DroidForge_Diagnostics_{stamp}");
            Directory.CreateDirectory(outDir);

            if (report is not null)
            {
                var rawJson = JsonSerializer.Serialize(report, ExportJsonOptions);
                var (redactedJson, _) = LogcatPrivacyRedactor.Redact(rawJson, report.DeviceSerial);
                await File.WriteAllTextAsync(Path.Combine(outDir, "health-report.json"), redactedJson, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            }

            if (logcat is not null)
            {
                // Always enforce privacy redaction on exported bundles so unredacted logs can never leak accidentally.
                var (safeContent, extraRedactions) = LogcatPrivacyRedactor.Redact(logcat.Content, logcat.DeviceSerial);
                var totalRedacted = logcat.RedactedMatches + extraRedactions;
                var header = $"# DroidForge Authorized Logcat Capture ({logcat.Buffer}, ExportPrivacyRedacted=True, RedactedMatches={totalRedacted})\n";
                await File.WriteAllTextAsync(Path.Combine(outDir, $"logcat-{logcat.Buffer.ToString().ToLowerInvariant()}.txt"), header + safeContent, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            }

            if (memory is not null)
            {
                var serialHint = report?.DeviceSerial ?? logcat?.DeviceSerial;
                var (safeExcerpt, _) = LogcatPrivacyRedactor.Redact(memory.RawExcerpt, serialHint);
                var safeMemory = memory with { RawExcerpt = safeExcerpt };
                var memJson = JsonSerializer.Serialize(safeMemory, ExportJsonOptions);
                await File.WriteAllTextAsync(Path.Combine(outDir, "meminfo.json"), memJson, Encoding.UTF8, cancellationToken).ConfigureAwait(false);

                var txtBuilder = new StringBuilder();
                txtBuilder.AppendLine("# DroidForge Memory Diagnostics Snapshot (dumpsys meminfo)");
                txtBuilder.AppendLine(safeMemory.OverviewSummary);
                if (safeMemory.TopProcesses.Count > 0)
                {
                    txtBuilder.AppendLine();
                    txtBuilder.AppendLine("Top Processes (PSS):");
                    foreach (var proc in safeMemory.TopProcesses)
                    {
                        txtBuilder.AppendLine($"  {proc.PssDisplay,10}  {proc.ProcessName}");
                    }
                }

                if (!string.IsNullOrWhiteSpace(safeExcerpt))
                {
                    txtBuilder.AppendLine();
                    txtBuilder.AppendLine("Excerpt:");
                    txtBuilder.AppendLine(safeExcerpt);
                }

                await File.WriteAllTextAsync(Path.Combine(outDir, "meminfo.txt"), txtBuilder.ToString(), Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            }

            var companionSerialHint = report?.DeviceSerial ?? logcat?.DeviceSerial;
            if (!string.IsNullOrWhiteSpace(companionSerialHint) && companionSessionService is not null)
            {
                await TryExportCompanionLogsAsync(companionSerialHint, outDir, cancellationToken).ConfigureAwait(false);
            }

            return Result<string>.Success(outDir);
        }
        catch (Exception ex)
        {
            return Result<string>.Failure(ErrorCode.StorageError, $"Failed to export diagnostics: {ex.Message}");
        }
    }

    private async Task TryExportCompanionLogsAsync(string serial, string outDir, CancellationToken cancellationToken)
    {
        if (companionSessionService is null)
        {
            return;
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(4));

            var sessionRes = await companionSessionService.OpenVerifiedSessionAsync(serial, cancellationToken: timeoutCts.Token)
                .ConfigureAwait(false);
            if (!sessionRes.IsSuccess)
            {
                logger.LogDebug("Skipping companion DFCP log attachment for {Serial}: {Reason}", SerialMasker.Mask(serial), sessionRes.Error.Message);
                return;
            }

            await using var session = sessionRes.Value;
            var logsRes = await session.GetLogsAsync(timeoutCts.Token).ConfigureAwait(false);
            if (logsRes.IsSuccess && logsRes.Value.Count > 0)
            {
                var rawText = string.Join(Environment.NewLine, logsRes.Value);
                var (safeText, _) = LogcatPrivacyRedactor.Redact(rawText, serial);
                var header = "# DroidForge Android Companion DFCP Logs\n";
                await File.WriteAllTextAsync(
                    Path.Combine(outDir, "companion-dfcp-logs.txt"),
                    header + safeText + Environment.NewLine,
                    Encoding.UTF8,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug("Timed out pulling companion DFCP logs during diagnostics export.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Best-effort companion DFCP log pull failed during diagnostics export.");
        }
    }

    private Result<(AndroidDevice Device, DeviceSerial Serial)> ValidateOnlineAdbDevice(string serial)
    {
        if (!DeviceSerial.TryCreate(serial, out var validatedSerial))
        {
            return Result<(AndroidDevice, DeviceSerial)>.Failure(ErrorCode.InvalidArgument, "Invalid device serial.");
        }

        var device = deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, serial, StringComparison.Ordinal));
        if (device is null || device.Engine != DeviceEngine.Adb || device.Status != DeviceStatus.Online || device.Mode != DeviceMode.System)
        {
            return Result<(AndroidDevice, DeviceSerial)>.Failure(
                ErrorCode.DeviceOffline,
                "Diagnostics & Repair Center requires an online Android device in ADB System mode.");
        }

        return Result<(AndroidDevice, DeviceSerial)>.Success((device, validatedSerial.Value));
    }

    private static DeviceHealthCheckItem EvaluateStorageCheck(string category, string name, Result<StorageInfo> res, ref int score)
    {
        if (!res.IsSuccess || res.Value.TotalBytes <= 0)
        {
            return new DeviceHealthCheckItem(category, name, HealthCheckStatus.Unavailable, "Unavailable", "Storage metrics could not be read from device.");
        }

        var s = res.Value;
        var freePct = Math.Round(s.AvailableBytes * 100.0 / s.TotalBytes, 1);
        var freeGb = s.AvailableBytes / (1024.0 * 1024 * 1024);
        var totalGb = s.TotalBytes / (1024.0 * 1024 * 1024);
        var summary = $"{freeGb:F1} GB free of {totalGb:F1} GB ({freePct:F1}% free)";

        if (freePct < 5.0)
        {
            score -= 30;
            return new DeviceHealthCheckItem(category, name, HealthCheckStatus.Critical, summary, "Critically low space (<5%). Back up media or trim caches to prevent app crashes and boot loops.");
        }

        if (freePct < 15.0)
        {
            score -= 12;
            return new DeviceHealthCheckItem(category, name, HealthCheckStatus.Warning, summary, "Low free storage (<15%). Consider freeing space for smooth OTA updates and performance.");
        }

        return new DeviceHealthCheckItem(category, name, HealthCheckStatus.Healthy, summary, "Free storage is within healthy operating limits.");
    }

    private static IReadOnlyList<DeviceHealthCheckItem> EvaluateBatteryChecks(Result<BatteryInfo> res, ref int score)
    {
        if (!res.IsSuccess)
        {
            return [new DeviceHealthCheckItem("Battery", "Battery Telemetry", HealthCheckStatus.Unavailable, "Unavailable", "Battery state could not be queried via dumpsys battery.")];
        }

        var b = res.Value;
        var items = new List<DeviceHealthCheckItem>();

        if (b.Percent is { } pct)
        {
            if (pct < 15)
            {
                score -= 15;
                items.Add(new DeviceHealthCheckItem("Battery", "Charge Level", HealthCheckStatus.Warning, $"{pct}% ({b.Status})", "Charge above 50% before running large backups, updates, or servicing tasks."));
            }
            else
            {
                items.Add(new DeviceHealthCheckItem("Battery", "Charge Level", HealthCheckStatus.Healthy, $"{pct}% ({b.Status})", "Battery charge is adequate for normal servicing."));
            }
        }

        if (b.TemperatureCelsius is { } temp)
        {
            if (temp >= 48.0)
            {
                score -= 25;
                items.Add(new DeviceHealthCheckItem("Battery", "Battery Temperature", HealthCheckStatus.Critical, $"{temp:F1} °C", "Battery is overheating (>=48 °C). Pause heavy transfers and allow the device to cool."));
            }
            else if (temp >= 42.0)
            {
                score -= 10;
                items.Add(new DeviceHealthCheckItem("Battery", "Battery Temperature", HealthCheckStatus.Warning, $"{temp:F1} °C", "Elevated battery temperature (>=42 °C). Monitor thermal load during charging/transfers."));
            }
            else
            {
                items.Add(new DeviceHealthCheckItem("Battery", "Battery Temperature", HealthCheckStatus.Healthy, $"{temp:F1} °C", "Thermal reading is normal."));
            }
        }

        return items;
    }

    private static DeviceHealthCheckItem EvaluatePackageManagerCheck(Result<IReadOnlyList<AndroidPackageSummary>> res, ref int score)
    {
        if (!res.IsSuccess)
        {
            score -= 20;
            return new DeviceHealthCheckItem("Packages", "Android Package Manager", HealthCheckStatus.Critical, "Unresponsive / Error", $"Package Manager query failed: {res.Error.Message}");
        }

        var list = res.Value;
        var userCount = list.Count(p => !p.IsSystemApp);
        var disabledCount = list.Count(p => p.IsDisabled);
        var summary = $"Responsive • {list.Count} packages ({userCount} user, {disabledCount} disabled)";
        return new DeviceHealthCheckItem("Packages", "Android Package Manager", HealthCheckStatus.Healthy, summary, "Package Manager responded normally.");
    }

    private static DeviceHealthCheckItem EvaluateUptimeCheck(Result<TimeSpan> res, ref int score)
    {
        if (!res.IsSuccess)
        {
            return new DeviceHealthCheckItem("System", "System Uptime", HealthCheckStatus.Unavailable, "Unavailable", "Kernel uptime unavailable.");
        }

        var u = res.Value;
        var summary = u.TotalDays >= 1 ? $"{(int)u.TotalDays}d {u.Hours}h {u.Minutes}m" : $"{u.Hours}h {u.Minutes}m";
        if (u.TotalDays >= 30)
        {
            score -= 5;
            return new DeviceHealthCheckItem("System", "System Uptime", HealthCheckStatus.Warning, summary, "Device has been running >30 days without a restart; a controlled reboot can clear transient memory pressure.");
        }

        return new DeviceHealthCheckItem("System", "System Uptime", HealthCheckStatus.Healthy, summary, "Normal uptime.");
    }

    private static DeviceHealthCheckItem EvaluateSecurityPostureCheck(AndroidDevice device, ref int score)
    {
        var patch = device.Info?.SecurityPatch;
        if (string.IsNullOrWhiteSpace(patch))
        {
            return new DeviceHealthCheckItem("Security", "Android Security Patch", HealthCheckStatus.Unavailable, "Unavailable", "Security patch level not reported.");
        }

        if (DateTimeOffset.TryParse(patch, out var patchDate))
        {
            var ageDays = (DateTimeOffset.UtcNow - patchDate).TotalDays;
            if (ageDays > 365)
            {
                score -= 10;
                return new DeviceHealthCheckItem("Security", "Android Security Patch", HealthCheckStatus.Warning, patch, "Security patch is over 12 months old. Check OEM system updates.");
            }
        }

        return new DeviceHealthCheckItem("Security", "Android Security Patch", HealthCheckStatus.Healthy, patch, "Security patch metadata verified.");
    }

    private static Result<string> ToMessageResult(Result res, string okMessage) =>
        res.IsSuccess ? Result<string>.Success(okMessage) : Result<string>.Failure(res.Error);
}
