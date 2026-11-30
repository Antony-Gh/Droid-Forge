using DroidLab.Application.Operations;
using DroidLab.Application.Services;
using DroidLab.Core.Entities;
using DroidLab.Core.Enums;
using DroidLab.Core.Interfaces;
using DroidLab.Core.Models;
using DroidLab.Core.Results;
using DroidLab.Core.ValueObjects;

namespace DroidLab.Application.UseCases;

/// <summary>Application use cases that execute audited, policy-checked operations through <see cref="IOperationEngine"/>.</summary>
public interface IDeviceMaintenanceService
{
    Task<(OperationRecord Record, Result<IReadOnlyList<AndroidDevice>> Outcome)> ScanDevicesAsync(
        CancellationToken cancellationToken = default);

    Task<(OperationRecord Record, Result<IReadOnlyList<ToolInfo>> Outcome)> RedetectToolsAsync(
        CancellationToken cancellationToken = default);

    Task<(OperationRecord Record, Result Outcome)> StartAdbServerAsync(
        CancellationToken cancellationToken = default);

    Task<(OperationRecord Record, Result Outcome)> RestartAdbServerAsync(
        CancellationToken cancellationToken = default);

    Task<(OperationRecord Record, Result Outcome)> RebootDeviceAsync(
        string serial,
        RebootMode mode,
        CancellationToken cancellationToken = default);
}

public sealed class DeviceMaintenanceService(
    IOperationEngine operationEngine,
    IDeviceRegistry deviceRegistry,
    IToolRegistry toolRegistry,
    IAdbClient adbClient) : IDeviceMaintenanceService
{
    public Task<(OperationRecord Record, Result<IReadOnlyList<AndroidDevice>> Outcome)> ScanDevicesAsync(
        CancellationToken cancellationToken = default)
    {
        var definition = new OperationDefinition<IReadOnlyList<AndroidDevice>>
        {
            Name = "Scan Connected Devices",
            Category = OperationCategory.Discovery,
            Risk = RiskLevel.None,
            Timeout = TimeSpan.FromSeconds(45),
            ExecuteAsync = async ctx =>
            {
                ctx.ReportProgress(20, "Enumerating ADB transports...");
                var res = await deviceRegistry.RefreshAsync(ctx.CancellationToken).ConfigureAwait(false);
                if (res.IsSuccess)
                {
                    ctx.LogInfo($"Detected {res.Value.Count} connected Android device(s).");
                }

                return res;
            },
        };

        return operationEngine.RunAsync(definition, cancellationToken);
    }

    public Task<(OperationRecord Record, Result<IReadOnlyList<ToolInfo>> Outcome)> RedetectToolsAsync(
        CancellationToken cancellationToken = default)
    {
        var definition = new OperationDefinition<IReadOnlyList<ToolInfo>>
        {
            Name = "Detect Android Platform Tools",
            Category = OperationCategory.Diagnostics,
            Risk = RiskLevel.None,
            Timeout = TimeSpan.FromSeconds(30),
            ExecuteAsync = async ctx =>
            {
                ctx.ReportProgress(25, "Checking ADB and Fastboot executables...");
                var tools = await toolRegistry.DetectAsync(ctx.CancellationToken).ConfigureAwait(false);
                foreach (var tool in tools)
                {
                    ctx.LogInfo($"{tool.Kind}: {tool.Status} ({tool.Version ?? "n/a"})");
                }

                ctx.ReportProgress(70, "Refreshing device list...");
                await deviceRegistry.RefreshAsync(ctx.CancellationToken).ConfigureAwait(false);
                return Result<IReadOnlyList<ToolInfo>>.Success(tools);
            },
        };

        return operationEngine.RunAsync(definition, cancellationToken);
    }

    public Task<(OperationRecord Record, Result Outcome)> StartAdbServerAsync(
        CancellationToken cancellationToken = default)
    {
        var definition = new OperationDefinition
        {
            Name = "Start ADB Server",
            Category = OperationCategory.Connection,
            Risk = RiskLevel.Low,
            Timeout = TimeSpan.FromSeconds(30),
            ExecuteAsync = async ctx =>
            {
                ctx.ReportProgress(30, "Starting host ADB daemon...");
                var start = await adbClient.StartServerAsync(ctx.CancellationToken).ConfigureAwait(false);
                if (!start.IsSuccess)
                {
                    return start;
                }

                ctx.ReportProgress(75, "Enumerating devices...");
                var refresh = await deviceRegistry.RefreshAsync(ctx.CancellationToken).ConfigureAwait(false);
                return refresh.ToResult();
            },
        };

        return operationEngine.RunAsync(definition, cancellationToken);
    }

    public Task<(OperationRecord Record, Result Outcome)> RestartAdbServerAsync(
        CancellationToken cancellationToken = default)
    {
        var definition = new OperationDefinition
        {
            Name = "Restart ADB Server",
            Category = OperationCategory.Connection,
            Risk = RiskLevel.Low,
            Timeout = TimeSpan.FromSeconds(45),
            Confirmation = new ConfirmationRequest
            {
                Title = "Restart ADB Server",
                Message = "Restart the host Android Debug Bridge (ADB) server? Active ADB sessions on connected devices will briefly reconnect.",
                Risk = RiskLevel.Low,
                DataLossPossible = false,
                ConfirmButtonText = "Restart ADB Server",
                Details =
                [
                    "Prerequisite: ADB executable must be available on this computer.",
                    "Data loss: None. User files and device settings are untouched.",
                    "Expected result: Stops adb server, starts a clean daemon, and re-enumerates connected devices.",
                ],
            },
            ExecuteAsync = async ctx =>
            {
                ctx.ReportProgress(25, "Stopping existing ADB server...");
                var kill = await adbClient.KillServerAsync(ctx.CancellationToken).ConfigureAwait(false);
                if (!kill.IsSuccess)
                {
                    return kill;
                }

                ctx.LogInfo("ADB server stopped.");
                ctx.ReportProgress(60, "Starting fresh ADB server...");
                var start = await adbClient.StartServerAsync(ctx.CancellationToken).ConfigureAwait(false);
                if (!start.IsSuccess)
                {
                    return start;
                }

                ctx.LogInfo("ADB server started.");
                ctx.ReportProgress(85, "Refreshing connected devices...");
                var refresh = await deviceRegistry.RefreshAsync(ctx.CancellationToken).ConfigureAwait(false);
                return refresh.ToResult();
            },
        };

        return operationEngine.RunAsync(definition, cancellationToken);
    }

    public Task<(OperationRecord Record, Result Outcome)> RebootDeviceAsync(
        string serial,
        RebootMode mode,
        CancellationToken cancellationToken = default)
    {
        var targetDevice = deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, serial, StringComparison.Ordinal));
        var displayName = targetDevice?.DisplayName ?? serial;
        var modeLabel = mode switch
        {
            RebootMode.System => "System (Normal Android)",
            RebootMode.Recovery => "Recovery Mode",
            RebootMode.Bootloader => "Bootloader / Fastboot Mode",
            RebootMode.Sideload => "ADB Sideload Mode",
            _ => mode.ToString(),
        };

        var definition = new OperationDefinition
        {
            Name = $"Reboot Device to {modeLabel}",
            Category = OperationCategory.Maintenance,
            Risk = RiskLevel.Medium,
            DeviceSerial = serial,
            LockMode = DeviceLockMode.Exclusive,
            Timeout = TimeSpan.FromSeconds(30),
            ValidateAsync = _ =>
            {
                if (!DeviceSerial.TryCreate(serial, out var _))
                {
                    return Task.FromResult(Result.Failure(ErrorCode.InvalidArgument, "Target device serial is invalid."));
                }

                var latest = deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, serial, StringComparison.Ordinal));
                if (latest is null)
                {
                    return Task.FromResult(Result.Failure(ErrorCode.DeviceNotFound, "Target device is no longer connected."));
                }

                if (latest.Status == DeviceStatus.Unauthorized)
                {
                    return Task.FromResult(Result.Failure(ErrorCode.DeviceUnauthorized, "Target device has not authorized USB debugging."));
                }

                if (!latest.Capabilities.CanReboot)
                {
                    return Task.FromResult(Result.Failure(
                        ErrorCode.DeviceOffline,
                        $"Device '{latest.DisplayName}' cannot be rebooted in its current state ({latest.Status} / {latest.Mode})."));
                }

                return Task.FromResult(Result.Success());
            },
            Confirmation = new ConfirmationRequest
            {
                Title = $"Reboot to {modeLabel}",
                Message = $"Reboot '{displayName}' into {modeLabel}?",
                Risk = RiskLevel.Medium,
                DataLossPossible = false,
                ConfirmButtonText = $"Reboot to {mode}",
                DeviceSerial = serial,
                DeviceName = displayName,
                Details =
                [
                    "Prerequisite: Authorized online ADB connection and sufficient battery charge.",
                    "Data loss: Unsaved in-app work on the phone may be lost; stored files and apps are preserved.",
                    mode == RebootMode.Bootloader
                        ? "Recovery consideration: In Bootloader/Fastboot mode, use the hardware power/volume menu or 'fastboot reboot' to return to Android."
                        : mode is RebootMode.Recovery or RebootMode.Sideload
                            ? "Recovery consideration: Use 'Reboot system now' in the Android Recovery menu to return to normal Android."
                            : "Expected result: Device restarts into normal Android OS and reconnects once unlocked.",
                ],
            },
            ExecuteAsync = async ctx =>
            {
                var validated = DeviceSerial.Create(serial);
                ctx.ReportProgress(40, $"Sending reboot ({mode}) to target device...");
                var res = await adbClient.RebootAsync(validated, mode, ctx.CancellationToken).ConfigureAwait(false);
                if (!res.IsSuccess)
                {
                    return res;
                }

                ctx.LogInfo($"Reboot command ({mode}) accepted by device.");
                ctx.ReportProgress(85, "Updating device connection state...");
                await deviceRegistry.RefreshAsync(ctx.CancellationToken).ConfigureAwait(false);
                return Result.Success();
            },
        };

        return operationEngine.RunAsync(definition, cancellationToken);
    }
}
