using DroidForge.Application.Operations;
using DroidForge.Application.Services;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Application.UseCases;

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

    Task<(OperationRecord Record, Result<IReadOnlyList<MdnsWirelessService>> Outcome)> DiscoverWirelessServicesAsync(
        CancellationToken cancellationToken = default);

    Task<(OperationRecord Record, Result<string> Outcome)> PairWirelessDeviceAsync(
        string endpointText,
        string pairingCodeText,
        CancellationToken cancellationToken = default);

    Task<(OperationRecord Record, Result<string> Outcome)> ConnectWirelessDeviceAsync(
        string endpointText,
        CancellationToken cancellationToken = default);

    Task<(OperationRecord Record, Result<string> Outcome)> DisconnectWirelessDeviceAsync(
        string endpointText,
        CancellationToken cancellationToken = default);
}

public sealed class DeviceMaintenanceService(
    IOperationEngine operationEngine,
    IDeviceRegistry deviceRegistry,
    IToolRegistry toolRegistry,
    IAdbClient adbClient,
    IFastbootClient? fastbootClient = null) : IDeviceMaintenanceService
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
                ctx.ReportProgress(20, "Enumerating ADB and Fastboot transports...");
                var res = await deviceRegistry.RefreshAsync(forceFullRefresh: true, ctx.CancellationToken).ConfigureAwait(false);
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
                deviceRegistry.InvalidateCache();
                var refresh = await deviceRegistry.RefreshAsync(forceFullRefresh: true, ctx.CancellationToken).ConfigureAwait(false);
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

                if (latest.Engine == DeviceEngine.Fastboot)
                {
                    if (fastbootClient is null)
                    {
                        return Task.FromResult(Result.Failure(ErrorCode.ToolNotFound, "Fastboot client is not available."));
                    }

                    if (mode is not (RebootMode.System or RebootMode.Bootloader))
                    {
                        return Task.FromResult(Result.Failure(
                            ErrorCode.ValidationFailed,
                            $"Fastboot devices support rebooting to System or Bootloader only (requested: {mode})."));
                    }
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
                    "Prerequisite: Authorized online ADB or Fastboot connection and sufficient battery charge.",
                    "Data loss: Unsaved in-app work on the phone may be lost; stored files and apps are preserved.",
                    mode == RebootMode.Bootloader
                        ? "Recovery consideration: In Bootloader/Fastboot mode, use 'Reboot System' in DroidForge or the hardware power button to return to Android."
                        : mode is RebootMode.Recovery or RebootMode.Sideload
                            ? "Recovery consideration: Use 'Reboot system now' in the Android Recovery menu to return to normal Android."
                            : "Expected result: Device restarts into normal Android OS.",
                ],
            },
            ExecuteAsync = async ctx =>
            {
                var validated = DeviceSerial.Create(serial);
                var latest = deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, serial, StringComparison.Ordinal));
                var engine = latest?.Engine ?? DeviceEngine.Adb;

                ctx.ReportProgress(40, $"Sending {engine} reboot ({mode}) to target device...");
                var res = engine == DeviceEngine.Fastboot && fastbootClient is not null
                    ? await fastbootClient.RebootAsync(validated, mode, ctx.CancellationToken).ConfigureAwait(false)
                    : await adbClient.RebootAsync(validated, mode, ctx.CancellationToken).ConfigureAwait(false);

                if (!res.IsSuccess)
                {
                    return res;
                }

                ctx.LogInfo($"{engine} reboot command ({mode}) accepted by device.");
                ctx.ReportProgress(85, "Updating device connection state...");
                deviceRegistry.InvalidateCache(serial);
                await deviceRegistry.RefreshAsync(ctx.CancellationToken).ConfigureAwait(false);
                return Result.Success();
            },
        };

        return operationEngine.RunAsync(definition, cancellationToken);
    }

    public Task<(OperationRecord Record, Result<IReadOnlyList<MdnsWirelessService>> Outcome)> DiscoverWirelessServicesAsync(
        CancellationToken cancellationToken = default)
    {
        var definition = new OperationDefinition<IReadOnlyList<MdnsWirelessService>>
        {
            Name = "Discover Wireless Debugging (mDNS)",
            Category = OperationCategory.Connection,
            Risk = RiskLevel.None,
            Timeout = TimeSpan.FromSeconds(20),
            ExecuteAsync = async ctx =>
            {
                ctx.ReportProgress(35, "Querying ADB mDNS services on local network...");
                var res = await deviceRegistry.RefreshWirelessServicesAsync(ctx.CancellationToken).ConfigureAwait(false);
                if (res.IsSuccess)
                {
                    ctx.LogInfo($"Discovered {res.Value.Count} mDNS Wireless Debugging service(s).");
                }

                return res;
            },
        };

        return operationEngine.RunAsync(definition, cancellationToken);
    }

    public Task<(OperationRecord Record, Result<string> Outcome)> PairWirelessDeviceAsync(
        string endpointText,
        string pairingCodeText,
        CancellationToken cancellationToken = default)
    {
        var definition = new OperationDefinition<string>
        {
            Name = "Pair Wireless Debugging Device",
            Category = OperationCategory.Connection,
            Risk = RiskLevel.Low,
            Timeout = TimeSpan.FromSeconds(30),
            ValidateAsync = _ =>
            {
                if (!NetworkEndpoint.TryCreate(endpointText, allowDefaultPort: false, out var _))
                {
                    return Task.FromResult(Result.Failure(
                        ErrorCode.ValidationFailed,
                        "Pairing requires an explicit IP:port endpoint (for example 192.168.1.42:37123) shown in Android's 'Pair device with pairing code' dialog."));
                }

                if (!PairingCode.TryCreate(pairingCodeText, out var _))
                {
                    return Task.FromResult(Result.Failure(
                        ErrorCode.ValidationFailed,
                        "Enter the pairing code displayed on the Android device (4–32 printable characters, no spaces)."));
                }

                return Task.FromResult(Result.Success());
            },
            ExecuteAsync = async ctx =>
            {
                var endpoint = NetworkEndpoint.Create(endpointText, allowDefaultPort: false);
                var code = PairingCode.Create(pairingCodeText);

                ctx.ReportProgress(35, $"Pairing with {endpoint.Value}...");
                var pairRes = await adbClient.PairWirelessAsync(endpoint, code, ctx.CancellationToken).ConfigureAwait(false);
                if (!pairRes.IsSuccess)
                {
                    return pairRes;
                }

                ctx.LogInfo(pairRes.Value);
                ctx.ReportProgress(80, "Refreshing discovered wireless services and devices...");
                await deviceRegistry.RefreshWirelessServicesAsync(ctx.CancellationToken).ConfigureAwait(false);
                await deviceRegistry.RefreshAsync(ctx.CancellationToken).ConfigureAwait(false);
                return pairRes;
            },
        };

        return operationEngine.RunAsync(definition, cancellationToken);
    }

    public Task<(OperationRecord Record, Result<string> Outcome)> ConnectWirelessDeviceAsync(
        string endpointText,
        CancellationToken cancellationToken = default)
    {
        var definition = new OperationDefinition<string>
        {
            Name = "Connect Wireless ADB Endpoint",
            Category = OperationCategory.Connection,
            Risk = RiskLevel.Low,
            Timeout = TimeSpan.FromSeconds(30),
            ValidateAsync = _ =>
            {
                if (!NetworkEndpoint.TryCreate(endpointText, allowDefaultPort: true, out var _))
                {
                    return Task.FromResult(Result.Failure(
                        ErrorCode.ValidationFailed,
                        "Enter a valid host or host:port endpoint (for example 192.168.1.42:41555)."));
                }

                return Task.FromResult(Result.Success());
            },
            ExecuteAsync = async ctx =>
            {
                var endpoint = NetworkEndpoint.Create(endpointText, allowDefaultPort: true);
                ctx.ReportProgress(35, $"Connecting to {endpoint.Value}...");
                var connRes = await adbClient.ConnectWirelessAsync(endpoint, ctx.CancellationToken).ConfigureAwait(false);
                if (!connRes.IsSuccess)
                {
                    return connRes;
                }

                ctx.LogInfo(connRes.Value);
                ctx.ReportProgress(80, "Refreshing connected device inventory...");
                await deviceRegistry.RefreshAsync(ctx.CancellationToken).ConfigureAwait(false);
                return connRes;
            },
        };

        return operationEngine.RunAsync(definition, cancellationToken);
    }

    public Task<(OperationRecord Record, Result<string> Outcome)> DisconnectWirelessDeviceAsync(
        string endpointText,
        CancellationToken cancellationToken = default)
    {
        var definition = new OperationDefinition<string>
        {
            Name = "Disconnect Wireless ADB Endpoint",
            Category = OperationCategory.Connection,
            Risk = RiskLevel.Low,
            Timeout = TimeSpan.FromSeconds(20),
            ValidateAsync = _ =>
            {
                if (!NetworkEndpoint.TryCreate(endpointText, allowDefaultPort: true, out var _))
                {
                    return Task.FromResult(Result.Failure(
                        ErrorCode.ValidationFailed,
                        "Select or enter a valid wireless host:port endpoint to disconnect."));
                }

                return Task.FromResult(Result.Success());
            },
            ExecuteAsync = async ctx =>
            {
                var endpoint = NetworkEndpoint.Create(endpointText, allowDefaultPort: true);
                ctx.ReportProgress(40, $"Disconnecting {endpoint.Value}...");
                var discRes = await adbClient.DisconnectWirelessAsync(endpoint, ctx.CancellationToken).ConfigureAwait(false);
                if (!discRes.IsSuccess)
                {
                    return discRes;
                }

                ctx.LogInfo(discRes.Value);
                ctx.ReportProgress(85, "Refreshing connected device inventory...");
                await deviceRegistry.RefreshAsync(ctx.CancellationToken).ConfigureAwait(false);
                return discRes;
            },
        };

        return operationEngine.RunAsync(definition, cancellationToken);
    }
}
