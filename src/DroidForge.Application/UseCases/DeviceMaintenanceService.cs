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

    Task<(OperationRecord Record, Result<string> Outcome)> TryConnectDiscoveredHostAsync(
        string pairedEndpointText,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult((new OperationRecord
        {
            Id = Guid.NewGuid(),
            Name = "Auto-Connect Paired Wireless Device",
            Category = OperationCategory.Connection,
            Risk = RiskLevel.Low,
            State = OperationState.Failed,
            CreatedAt = DateTimeOffset.UtcNow,
        }, Result<string>.Failure(ErrorCode.DeviceNotFound, "Auto-connect via mDNS is not implemented by this maintenance service.")));

    Task<(OperationRecord Record, Result<string> Outcome)> DisconnectWirelessDeviceAsync(
        string endpointText,
        CancellationToken cancellationToken = default);

    Task<(OperationRecord Record, Result<string> Outcome)> CaptureScreenshotAsync(
        string serial,
        string destinationPngPath,
        CancellationToken cancellationToken = default) =>
        Task.FromResult((new OperationRecord
        {
            Id = Guid.NewGuid(),
            Name = "Capture Screenshot",
            Category = OperationCategory.Diagnostics,
            Risk = RiskLevel.Low,
            DeviceSerial = serial,
            State = OperationState.Failed,
            CreatedAt = DateTimeOffset.UtcNow,
        }, Result<string>.Failure(ErrorCode.CommandFailed, "CaptureScreenshotAsync is not implemented by this service.")));

    Task<(OperationRecord Record, Result<string> Outcome)> CaptureBugreportAsync(
        string serial,
        string destinationZipPath,
        CancellationToken cancellationToken = default) =>
        Task.FromResult((new OperationRecord
        {
            Id = Guid.NewGuid(),
            Name = "Collect Bugreport",
            Category = OperationCategory.Diagnostics,
            Risk = RiskLevel.Low,
            DeviceSerial = serial,
            State = OperationState.Failed,
            CreatedAt = DateTimeOffset.UtcNow,
        }, Result<string>.Failure(ErrorCode.CommandFailed, "CaptureBugreportAsync is not implemented by this service.")));

    Task<Result<DeveloperQuickState>> GetDeveloperQuickStateAsync(
        string serial,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<DeveloperQuickState>.Failure(ErrorCode.CommandFailed, "GetDeveloperQuickStateAsync is not implemented by this service."));

    Task<(OperationRecord Record, Result Outcome)> SetStayAwakeAsync(
        string serial,
        bool stayAwake,
        CancellationToken cancellationToken = default) =>
        Task.FromResult((new OperationRecord
        {
            Id = Guid.NewGuid(),
            Name = "Set Stay Awake",
            Category = OperationCategory.Maintenance,
            Risk = RiskLevel.Low,
            DeviceSerial = serial,
            State = OperationState.Failed,
            CreatedAt = DateTimeOffset.UtcNow,
        }, Result.Failure(ErrorCode.CommandFailed, "SetStayAwakeAsync is not implemented by this service.")));

    Task<(OperationRecord Record, Result Outcome)> SetAnimationScaleAsync(
        string serial,
        DeveloperAnimationScale scale,
        CancellationToken cancellationToken = default) =>
        Task.FromResult((new OperationRecord
        {
            Id = Guid.NewGuid(),
            Name = "Set Animation Scale",
            Category = OperationCategory.Maintenance,
            Risk = RiskLevel.Low,
            DeviceSerial = serial,
            State = OperationState.Failed,
            CreatedAt = DateTimeOffset.UtcNow,
        }, Result.Failure(ErrorCode.CommandFailed, "SetAnimationScaleAsync is not implemented by this service.")));

    Task<(OperationRecord Record, Result Outcome)> SetLayoutBoundsAsync(
        string serial,
        bool enabled,
        CancellationToken cancellationToken = default) =>
        Task.FromResult((new OperationRecord
        {
            Id = Guid.NewGuid(),
            Name = "Toggle Layout Bounds",
            Category = OperationCategory.Maintenance,
            Risk = RiskLevel.Low,
            DeviceSerial = serial,
            State = OperationState.Failed,
            CreatedAt = DateTimeOffset.UtcNow,
        }, Result.Failure(ErrorCode.CommandFailed, "SetLayoutBoundsAsync is not implemented by this service.")));

    Task<(OperationRecord Record, Result Outcome)> ResetDisplayOverridesAsync(
        string serial,
        CancellationToken cancellationToken = default) =>
        Task.FromResult((new OperationRecord
        {
            Id = Guid.NewGuid(),
            Name = "Reset Display Size & Density",
            Category = OperationCategory.Maintenance,
            Risk = RiskLevel.Low,
            DeviceSerial = serial,
            State = OperationState.Failed,
            CreatedAt = DateTimeOffset.UtcNow,
        }, Result.Failure(ErrorCode.CommandFailed, "ResetDisplayOverridesAsync is not implemented by this service.")));

    Task<Result<IReadOnlyList<AdbPortForwardRule>>> ListPortForwardsAsync(
        string serial,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<IReadOnlyList<AdbPortForwardRule>>.Failure(
            ErrorCode.CommandFailed,
            "ListPortForwardsAsync is not implemented by this service."));

    Task<(OperationRecord Record, Result Outcome)> AddPortForwardAsync(
        string serial,
        AdbForwardDirection direction,
        int hostPort,
        int devicePort,
        bool allowAdvancedOperations = false,
        CancellationToken cancellationToken = default) =>
        Task.FromResult((new OperationRecord
        {
            Id = Guid.NewGuid(),
            Name = "Add ADB Port Forward",
            Category = OperationCategory.Maintenance,
            Risk = RiskLevel.Medium,
            DeviceSerial = serial,
            State = OperationState.Failed,
            CreatedAt = DateTimeOffset.UtcNow,
        }, Result.Failure(ErrorCode.CommandFailed, "AddPortForwardAsync is not implemented by this service.")));

    Task<(OperationRecord Record, Result Outcome)> RemovePortForwardAsync(
        string serial,
        AdbPortForwardRule rule,
        bool allowAdvancedOperations = false,
        CancellationToken cancellationToken = default) =>
        Task.FromResult((new OperationRecord
        {
            Id = Guid.NewGuid(),
            Name = "Remove ADB Port Forward",
            Category = OperationCategory.Maintenance,
            Risk = RiskLevel.Low,
            DeviceSerial = serial,
            State = OperationState.Failed,
            CreatedAt = DateTimeOffset.UtcNow,
        }, Result.Failure(ErrorCode.CommandFailed, "RemovePortForwardAsync is not implemented by this service.")));

    Task<(OperationRecord Record, Result<string> Outcome)> EnableWirelessTcpIpAsync(
        string serial,
        int port = 5555,
        CancellationToken cancellationToken = default) =>
        Task.FromResult((new OperationRecord
        {
            Id = Guid.NewGuid(),
            Name = "Enable Legacy ADB TCP/IP Mode",
            Category = OperationCategory.Connection,
            Risk = RiskLevel.High,
            DeviceSerial = serial,
            State = OperationState.Failed,
            CreatedAt = DateTimeOffset.UtcNow,
        }, Result<string>.Failure(ErrorCode.CommandFailed, "EnableWirelessTcpIpAsync is not implemented by this service.")));

    Task<(OperationRecord Record, Result<string> Outcome)> RevertAdbToUsbAsync(
        string serial,
        CancellationToken cancellationToken = default) =>
        Task.FromResult((new OperationRecord
        {
            Id = Guid.NewGuid(),
            Name = "Revert ADB to USB Mode",
            Category = OperationCategory.Connection,
            Risk = RiskLevel.Low,
            DeviceSerial = serial,
            State = OperationState.Failed,
            CreatedAt = DateTimeOffset.UtcNow,
        }, Result<string>.Failure(ErrorCode.CommandFailed, "RevertAdbToUsbAsync is not implemented by this service.")));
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

    public Task<(OperationRecord Record, Result<string> Outcome)> TryConnectDiscoveredHostAsync(
        string pairedEndpointText,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var boundedTimeout = timeout is { } t
            ? TimeSpan.FromMilliseconds(Math.Clamp(t.TotalMilliseconds, 500, 15_000))
            : TimeSpan.FromSeconds(6);

        var definition = new OperationDefinition<string>
        {
            Name = "Auto-Connect Paired Wireless Device",
            Category = OperationCategory.Connection,
            Risk = RiskLevel.Low,
            Timeout = boundedTimeout + TimeSpan.FromSeconds(10),
            ValidateAsync = _ =>
            {
                if (!NetworkEndpoint.TryCreate(pairedEndpointText, allowDefaultPort: false, out NetworkEndpoint? _))
                {
                    return Task.FromResult(Result.Failure(
                        ErrorCode.ValidationFailed,
                        "Auto-connect requires a valid paired IP:port endpoint."));
                }

                return Task.FromResult(Result.Success());
            },
            ExecuteAsync = async ctx =>
            {
                ctx.ReportProgress(15, "Scanning mDNS for Wireless Debugging connect port...");
                var match = TryFindMatchingConnectEndpoint(pairedEndpointText, deviceRegistry.DiscoveredWirelessServices);
                var deadline = DateTimeOffset.UtcNow + boundedTimeout;

                while (match is null && DateTimeOffset.UtcNow < deadline && !ctx.CancellationToken.IsCancellationRequested)
                {
                    var discRes = await deviceRegistry.RefreshWirelessServicesAsync(ctx.CancellationToken).ConfigureAwait(false);
                    if (discRes.IsSuccess)
                    {
                        match = TryFindMatchingConnectEndpoint(pairedEndpointText, discRes.Value);
                    }

                    if (match is not null || DateTimeOffset.UtcNow >= deadline)
                    {
                        break;
                    }

                    await Task.Delay(750, ctx.CancellationToken).ConfigureAwait(false);
                }

                if (match is null || !NetworkEndpoint.TryCreate(match.Endpoint, allowDefaultPort: false, out var connectEndpoint))
                {
                    return Result<string>.Failure(
                        ErrorCode.DeviceNotFound,
                        "Device paired, but no matching _adb-tls-connect._tcp mDNS endpoint was advertised yet. Ensure Wireless Debugging stays enabled on the phone and click Scan LAN (mDNS) or Connect manually.");
                }

                ctx.ReportProgress(60, $"Connecting to {connectEndpoint.Value}...");
                var connRes = await adbClient.ConnectWirelessAsync(connectEndpoint.Value, ctx.CancellationToken).ConfigureAwait(false);
                if (!connRes.IsSuccess)
                {
                    return connRes;
                }

                ctx.LogInfo(connRes.Value);
                ctx.ReportProgress(90, "Refreshing connected device inventory...");
                await deviceRegistry.RefreshAsync(ctx.CancellationToken).ConfigureAwait(false);
                return Result<string>.Success($"Auto-connected to {connectEndpoint.Value}: {connRes.Value}");
            },
        };

        return operationEngine.RunAsync(definition, cancellationToken);
    }

    public static MdnsWirelessService? TryFindMatchingConnectEndpoint(
        string pairedEndpointText,
        IReadOnlyList<MdnsWirelessService> services)
    {
        if (services.Count == 0 || !NetworkEndpoint.TryCreate(pairedEndpointText, allowDefaultPort: false, out var pairedEndpoint))
        {
            return null;
        }

        foreach (var service in services)
        {
            if (service.Kind != WirelessServiceKind.TlsConnect)
            {
                continue;
            }

            if (NetworkEndpoint.TryCreate(service.Endpoint, allowDefaultPort: false, out var candidate)
                && string.Equals(candidate.Value.Host, pairedEndpoint.Value.Host, StringComparison.OrdinalIgnoreCase))
            {
                return service;
            }
        }

        return null;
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

    public Task<(OperationRecord Record, Result<string> Outcome)> CaptureScreenshotAsync(
        string serial,
        string destinationPngPath,
        CancellationToken cancellationToken = default)
    {
        var definition = new OperationDefinition<string>
        {
            Name = "Capture Device Screenshot",
            Category = OperationCategory.Diagnostics,
            Risk = RiskLevel.Low,
            DeviceSerial = serial,
            LockMode = DeviceLockMode.Shared,
            Timeout = TimeSpan.FromSeconds(45),
            ValidateAsync = ct =>
            {
                ct.ThrowIfCancellationRequested();
                var ready = ValidateOnlineAdbSystemDevice(serial);
                if (!ready.IsSuccess)
                {
                    return Task.FromResult(ready);
                }

                if (!TryValidateSafeArtifactDestinationPath(destinationPngPath, ".png", out var _, out var pathErr))
                {
                    return Task.FromResult(Result.Failure(ErrorCode.ValidationFailed, pathErr ?? "Choose a safe absolute destination .png file path."));
                }

                return Task.FromResult(Result.Success());
            },
            ExecuteAsync = async ctx =>
            {
                if (!TryValidateSafeArtifactDestinationPath(destinationPngPath, ".png", out var finalPath, out var pathErr))
                {
                    return Result<string>.Failure(ErrorCode.ValidationFailed, pathErr ?? "Destination screenshot path failed safety validation.");
                }

                var validatedSerial = DeviceSerial.Create(serial);
                ctx.ReportProgress(35, "Capturing device display via adb exec-out screencap -p...");
                var capture = await adbClient.CaptureScreenshotAsync(validatedSerial, ctx.CancellationToken).ConfigureAwait(false);
                if (!capture.IsSuccess)
                {
                    return Result<string>.Failure(capture.Error);
                }

                var dir = Path.GetDirectoryName(finalPath);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                ctx.ReportProgress(80, $"Writing screenshot ({capture.Value.Length:N0} bytes)...");
                await AtomicFileWriter.WriteAllBytesAsync(finalPath, capture.Value, ctx.CancellationToken).ConfigureAwait(false);

                ctx.LogInfo($"Saved PNG screenshot ({capture.Value.Length:N0} bytes) to '{finalPath}'.");
                return Result<string>.Success(finalPath);
            },
        };

        return operationEngine.RunAsync(definition, cancellationToken);
    }

    public Task<(OperationRecord Record, Result<string> Outcome)> CaptureBugreportAsync(
        string serial,
        string destinationZipPath,
        CancellationToken cancellationToken = default)
    {
        var display = deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, serial, StringComparison.Ordinal))?.DisplayName ?? serial;

        var definition = new OperationDefinition<string>
        {
            Name = "Collect Full ADB Bugreport",
            Category = OperationCategory.Diagnostics,
            Risk = RiskLevel.Low,
            DeviceSerial = serial,
            LockMode = DeviceLockMode.Shared,
            Timeout = TimeSpan.FromMinutes(10),
            Confirmation = new ConfirmationRequest
            {
                Title = "Collect Android Bugreport Archive?",
                Message = $"Collect an official 'adb bugreport' archive from '{display}'? Bugreports may take several minutes.",
                Risk = RiskLevel.Low,
                DataLossPossible = false,
                ConfirmButtonText = "Collect Bugreport",
                DeviceSerial = serial,
                DeviceName = display,
                Details =
                [
                    "Privacy notice: Android bugreports contain full kernel/system logs, dumpsys state, and identifiers that are NOT redacted.",
                    $"Destination: {destinationZipPath}",
                ],
            },
            ValidateAsync = ct =>
            {
                ct.ThrowIfCancellationRequested();
                var ready = ValidateOnlineAdbSystemDevice(serial);
                if (!ready.IsSuccess)
                {
                    return Task.FromResult(ready);
                }

                if (!TryValidateSafeArtifactDestinationPath(destinationZipPath, ".zip", out var _, out var pathErr))
                {
                    return Task.FromResult(Result.Failure(ErrorCode.ValidationFailed, pathErr ?? "Choose a safe absolute destination .zip file path."));
                }

                return Task.FromResult(Result.Success());
            },
            ExecuteAsync = async ctx =>
            {
                if (!TryValidateSafeArtifactDestinationPath(destinationZipPath, ".zip", out var finalPath, out var pathErr))
                {
                    return Result<string>.Failure(ErrorCode.ValidationFailed, pathErr ?? "Destination bugreport path failed safety validation.");
                }

                var validatedSerial = DeviceSerial.Create(serial);

                ctx.ReportProgress(10, "Running adb bugreport (this may take 1–3 minutes)...");
                var progress = new Progress<string>(line =>
                {
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        ctx.ReportProgress(50, line.Trim());
                    }
                });

                var res = await adbClient.CaptureBugreportAsync(validatedSerial, finalPath, progress, ctx.CancellationToken).ConfigureAwait(false);
                if (res.IsSuccess)
                {
                    var len = new FileInfo(res.Value).Length;
                    ctx.LogInfo($"Saved ADB bugreport ({len:N0} bytes) to '{res.Value}'.");
                }

                return res;
            },
        };

        return operationEngine.RunAsync(definition, cancellationToken);
    }

    public Task<Result<DeveloperQuickState>> GetDeveloperQuickStateAsync(
        string serial,
        CancellationToken cancellationToken = default)
    {
        var ready = ValidateOnlineAdbSystemDevice(serial);
        if (!ready.IsSuccess)
        {
            return Task.FromResult(Result<DeveloperQuickState>.Failure(ready.Error));
        }

        return adbClient.GetDeveloperQuickStateAsync(DeviceSerial.Create(serial), cancellationToken);
    }

    public Task<(OperationRecord Record, Result Outcome)> SetStayAwakeAsync(
        string serial,
        bool stayAwake,
        CancellationToken cancellationToken = default) =>
        RunDeveloperToggleAsync(
            serial,
            $"Set Stay Awake ({(stayAwake ? "On" : "Off")})",
            s => adbClient.SetStayAwakeWhilePluggedAsync(s, stayAwake, cancellationToken),
            cancellationToken);

    public Task<(OperationRecord Record, Result Outcome)> SetAnimationScaleAsync(
        string serial,
        DeveloperAnimationScale scale,
        CancellationToken cancellationToken = default) =>
        RunDeveloperToggleAsync(
            serial,
            $"Set Animation Scale ({scale})",
            s => adbClient.SetAnimationScalesAsync(s, scale, cancellationToken),
            cancellationToken);

    public Task<(OperationRecord Record, Result Outcome)> SetLayoutBoundsAsync(
        string serial,
        bool enabled,
        CancellationToken cancellationToken = default) =>
        RunDeveloperToggleAsync(
            serial,
            $"Set Layout Bounds ({(enabled ? "Show" : "Hide")})",
            s => adbClient.SetLayoutBoundsAsync(s, enabled, cancellationToken),
            cancellationToken);

    public Task<(OperationRecord Record, Result Outcome)> ResetDisplayOverridesAsync(
        string serial,
        CancellationToken cancellationToken = default) =>
        RunDeveloperToggleAsync(
            serial,
            "Reset Display Size & Density",
            s => adbClient.ResetDisplaySizeAndDensityAsync(s, cancellationToken),
            cancellationToken);

    public Task<Result<IReadOnlyList<AdbPortForwardRule>>> ListPortForwardsAsync(
        string serial,
        CancellationToken cancellationToken = default)
    {
        var ready = ValidateOnlineAdbSystemDevice(serial);
        if (!ready.IsSuccess)
        {
            return Task.FromResult(Result<IReadOnlyList<AdbPortForwardRule>>.Failure(ready.Error));
        }

        return adbClient.ListPortForwardsAsync(DeviceSerial.Create(serial), cancellationToken);
    }

    public async Task<(OperationRecord Record, Result Outcome)> AddPortForwardAsync(
        string serial,
        AdbForwardDirection direction,
        int hostPort,
        int devicePort,
        bool allowAdvancedOperations = false,
        CancellationToken cancellationToken = default)
    {
        var opName = direction == AdbForwardDirection.Forward
            ? $"Add ADB Forward (localhost:{hostPort} -> device:{devicePort})"
            : $"Add ADB Reverse (device:{devicePort} -> localhost:{hostPort})";

        var definition = new OperationDefinition<bool>
        {
            Name = opName,
            Category = OperationCategory.Maintenance,
            Risk = RiskLevel.Medium,
            DeviceSerial = serial,
            LockMode = DeviceLockMode.Shared,
            Timeout = TimeSpan.FromSeconds(25),
            ValidateAsync = _ =>
            {
                if (!allowAdvancedOperations)
                {
                    return Task.FromResult(Result.Failure(
                        ErrorCode.PermissionDenied,
                        "Switch to Advanced Mode to configure ADB port forwarding tunnels."));
                }

                var ready = ValidateOnlineAdbSystemDevice(serial);
                if (!ready.IsSuccess)
                {
                    return Task.FromResult(ready);
                }

                if (hostPort is < 1 or > 65535 || devicePort is < 1 or > 65535)
                {
                    return Task.FromResult(Result.Failure(
                        ErrorCode.ValidationFailed,
                        "TCP ports must be between 1 and 65535."));
                }

                return Task.FromResult(Result.Success());
            },
            ExecuteAsync = async ctx =>
            {
                var validated = DeviceSerial.Create(serial);
                ctx.ReportProgress(50, $"{opName}...");
                var res = await adbClient.AddPortForwardAsync(validated, direction, hostPort, devicePort, ctx.CancellationToken)
                    .ConfigureAwait(false);
                if (!res.IsSuccess)
                {
                    return Result<bool>.Failure(res.Error);
                }

                ctx.LogInfo($"{opName} succeeded.");
                return Result<bool>.Success(true);
            },
        };

        var (record, outcome) = await operationEngine.RunAsync(definition, cancellationToken).ConfigureAwait(false);
        return (record, outcome.IsSuccess ? Result.Success() : Result.Failure(outcome.Error));
    }

    public async Task<(OperationRecord Record, Result Outcome)> RemovePortForwardAsync(
        string serial,
        AdbPortForwardRule rule,
        bool allowAdvancedOperations = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rule);

        var opName = $"Remove ADB {rule.Direction} ({rule.MappingSummary})";
        var definition = new OperationDefinition<bool>
        {
            Name = opName,
            Category = OperationCategory.Maintenance,
            Risk = RiskLevel.Low,
            DeviceSerial = serial,
            LockMode = DeviceLockMode.Shared,
            Timeout = TimeSpan.FromSeconds(25),
            ValidateAsync = _ =>
            {
                if (!allowAdvancedOperations)
                {
                    return Task.FromResult(Result.Failure(
                        ErrorCode.PermissionDenied,
                        "Switch to Advanced Mode to remove ADB port forwarding tunnels."));
                }

                var ready = ValidateOnlineAdbSystemDevice(serial);
                if (!ready.IsSuccess)
                {
                    return Task.FromResult(ready);
                }

                if (!rule.CanRemoveByPort)
                {
                    return Task.FromResult(Result.Failure(
                        ErrorCode.ValidationFailed,
                        "Only numeric TCP port forwarding rules (1–65535) can be removed safely."));
                }

                return Task.FromResult(Result.Success());
            },
            ExecuteAsync = async ctx =>
            {
                var validated = DeviceSerial.Create(serial);
                ctx.ReportProgress(50, $"{opName}...");
                var res = await adbClient.RemovePortForwardAsync(validated, rule, ctx.CancellationToken)
                    .ConfigureAwait(false);
                if (!res.IsSuccess)
                {
                    return Result<bool>.Failure(res.Error);
                }

                ctx.LogInfo($"{opName} succeeded.");
                return Result<bool>.Success(true);
            },
        };

        var (record, outcome) = await operationEngine.RunAsync(definition, cancellationToken).ConfigureAwait(false);
        return (record, outcome.IsSuccess ? Result.Success() : Result.Failure(outcome.Error));
    }

    public Task<(OperationRecord Record, Result<string> Outcome)> EnableWirelessTcpIpAsync(
        string serial,
        int port = 5555,
        CancellationToken cancellationToken = default)
    {
        var targetDevice = deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, serial, StringComparison.Ordinal));
        var displayName = targetDevice?.DisplayName ?? serial;

        var definition = new OperationDefinition<string>
        {
            Name = $"Enable ADB TCP/IP Mode (port {port})",
            Category = OperationCategory.Connection,
            Risk = RiskLevel.High,
            DeviceSerial = serial,
            LockMode = DeviceLockMode.Exclusive,
            Timeout = TimeSpan.FromSeconds(30),
            Confirmation = new ConfirmationRequest
            {
                Title = "Enable Legacy ADB Over Wi-Fi (Unencrypted TCP/IP)?",
                Message = $"Switch '{displayName}' from USB ADB to TCP/IP listening on port {port}?",
                Risk = RiskLevel.High,
                DataLossPossible = false,
                ConfirmButtonText = $"Enable TCP/IP ({port})",
                DeviceSerial = serial,
                DeviceName = displayName,
                Details =
                [
                    "Transport security: Legacy 'adb tcpip' traffic is unencrypted over Wi-Fi/LAN without Android 11+ TLS pairing (Android 8–10 fallback).",
                    $"Network exposure: Use only on a trusted private Wi-Fi network — any reachable host on your LAN may attempt ADB connections to port {port}.",
                    $"Next step: After enabling, connect to '<device-ip>:{port}' in Connection Center, then unplug USB if desired.",
                    "How to revert: Click 'Revert to USB (adb usb)', run 'adb usb' while connected, or reboot the Android device.",
                ],
            },
            ValidateAsync = _ =>
            {
                if (port is < 1024 or > 65535)
                {
                    return Task.FromResult(Result.Failure(
                        ErrorCode.ValidationFailed,
                        "ADB TCP/IP port must be between 1024 and 65535 (recommended: 5555)."));
                }

                var ready = ValidateOnlineAdbSystemDevice(serial);
                if (!ready.IsSuccess)
                {
                    return Task.FromResult(ready);
                }

                var dev = deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, serial, StringComparison.Ordinal));
                if (dev is not { ConnectionType: ConnectionType.Usb })
                {
                    return Task.FromResult(Result.Failure(
                        ErrorCode.ValidationFailed,
                        "Legacy 'adb tcpip' setup must be started over an active USB ADB connection."));
                }

                return Task.FromResult(Result.Success());
            },
            ExecuteAsync = async ctx =>
            {
                var validated = DeviceSerial.Create(serial);
                ctx.ReportProgress(45, $"Switching {displayName} to ADB TCP/IP port {port}...");
                var res = await adbClient.EnableTcpIpModeAsync(validated, port, ctx.CancellationToken).ConfigureAwait(false);
                if (!res.IsSuccess)
                {
                    return res;
                }

                ctx.LogInfo($"Enabled legacy ADB TCP/IP port {port}: {res.Value}");
                ctx.ReportProgress(85, "Refreshing ADB device transports...");
                await deviceRegistry.RefreshAsync(ctx.CancellationToken).ConfigureAwait(false);
                return Result<string>.Success(
                    $"TCP/IP mode enabled on port {port} ({res.Value}). Connect via '<device-ip>:{port}'. When finished, click 'Revert to USB (adb usb)' or reboot the phone.");
            },
        };

        return operationEngine.RunAsync(definition, cancellationToken);
    }

    public Task<(OperationRecord Record, Result<string> Outcome)> RevertAdbToUsbAsync(
        string serial,
        CancellationToken cancellationToken = default)
    {
        var displayName = deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, serial, StringComparison.Ordinal))?.DisplayName ?? serial;
        var definition = new OperationDefinition<string>
        {
            Name = "Revert ADB to USB Mode (adb usb)",
            Category = OperationCategory.Connection,
            Risk = RiskLevel.Low,
            DeviceSerial = serial,
            LockMode = DeviceLockMode.Exclusive,
            Timeout = TimeSpan.FromSeconds(25),
            ValidateAsync = _ => Task.FromResult(ValidateOnlineAdbSystemDevice(serial)),
            ExecuteAsync = async ctx =>
            {
                var validated = DeviceSerial.Create(serial);
                ctx.ReportProgress(45, $"Reverting {displayName} back to USB-only ADB mode...");
                var res = await adbClient.SwitchToUsbModeAsync(validated, ctx.CancellationToken).ConfigureAwait(false);
                if (!res.IsSuccess)
                {
                    return res;
                }

                ctx.LogInfo($"Reverted ADB transport to USB mode: {res.Value}");
                ctx.ReportProgress(85, "Refreshing connected devices...");
                await deviceRegistry.RefreshAsync(ctx.CancellationToken).ConfigureAwait(false);
                return Result<string>.Success(
                    $"Reverted '{displayName}' to USB-only ADB mode ({res.Value}). Reconnect USB if managing it remotely over Wi-Fi.");
            },
        };

        return operationEngine.RunAsync(definition, cancellationToken);
    }

    private async Task<(OperationRecord Record, Result Outcome)> RunDeveloperToggleAsync(
        string serial,
        string name,
        Func<DeviceSerial, Task<Result>> action,
        CancellationToken cancellationToken)
    {
        var definition = new OperationDefinition<bool>
        {
            Name = name,
            Category = OperationCategory.Maintenance,
            Risk = RiskLevel.Low,
            DeviceSerial = serial,
            LockMode = DeviceLockMode.Shared,
            Timeout = TimeSpan.FromSeconds(25),
            ValidateAsync = _ => Task.FromResult(ValidateOnlineAdbSystemDevice(serial)),
            ExecuteAsync = async ctx =>
            {
                var validated = DeviceSerial.Create(serial);
                ctx.ReportProgress(50, $"{name}...");
                var res = await action(validated).ConfigureAwait(false);
                if (!res.IsSuccess)
                {
                    return Result<bool>.Failure(res.Error);
                }

                ctx.LogInfo($"{name} completed cleanly.");
                return Result<bool>.Success(true);
            },
        };

        var (record, outcome) = await operationEngine.RunAsync(definition, cancellationToken).ConfigureAwait(false);
        return (record, outcome.IsSuccess ? Result.Success() : Result.Failure(outcome.Error));
    }

    private Result ValidateOnlineAdbSystemDevice(string serial)
    {
        if (!DeviceSerial.TryCreate(serial, out var validatedSerial))
        {
            return Result.Failure(ErrorCode.ValidationFailed, "Invalid device serial.");
        }

        var serialStr = validatedSerial.Value.Value;
        var found = deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, serialStr, StringComparison.Ordinal));
        if (found is null)
        {
            return Result.Failure(ErrorCode.DeviceNotFound, $"Device '{serialStr}' is no longer connected.");
        }

        if (found.Engine != DeviceEngine.Adb || found.Status != DeviceStatus.Online || found.Mode != DeviceMode.System)
        {
            return Result.Failure(
                ErrorCode.ValidationFailed,
                $"This diagnostic requires an online ADB device in System mode (current state: {found.Engine} / {found.Status} / {found.Mode}).");
        }

        return Result.Success();
    }

    private static bool TryValidateSafeArtifactDestinationPath(
        string? rawPath,
        string expectedExtension,
        out string safePath,
        out string? error)
    {
        safePath = string.Empty;
        if (string.IsNullOrWhiteSpace(rawPath) || !Path.IsPathFullyQualified(rawPath))
        {
            error = $"Choose an absolute destination {expectedExtension} file path.";
            return false;
        }

        var normalized = rawPath.Trim();
        if (!normalized.EndsWith(expectedExtension, StringComparison.OrdinalIgnoreCase))
        {
            normalized += expectedExtension;
        }

        var dir = Path.GetDirectoryName(normalized);
        var fileName = Path.GetFileName(normalized);
        if (!LocalDestinationGuard.TryValidateRootDirectory(dir, out var safeDir, out error)
            || !LocalDestinationGuard.TryResolveContainedPath(safeDir, [fileName], out var resolved, out error)
            || string.IsNullOrWhiteSpace(resolved)
            || !LocalDestinationGuard.TryEnsureNoReparsePointEscape(safeDir, resolved, out error))
        {
            safePath = string.Empty;
            return false;
        }

        safePath = resolved;
        return true;
    }
}
