using DroidForge.Application.Operations;
using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using DroidForge.Application.Validators;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DroidForge.Application.Tests;

public sealed class ScreenshotBugreportScrcpyTests : IDisposable
{
    private readonly string _tempDir;

    public ScreenshotBugreportScrcpyTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "droidforge-step34-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public async Task CaptureScreenshotAndBugreport_WriteFilesSafely_AndRequireBugreportConfirmation()
    {
        var registry = new OnlineRegistry();
        var confirm = new RecordingConfirm { ShouldConfirm = true };
        var engine = new OperationEngine(new NoOpRepo(), confirm, new DeviceLockManager(), NullLogger<OperationEngine>.Instance);
        var adbClient = new FakeCaptureAdbClient();
        var service = new DeviceMaintenanceService(engine, registry, new UnusedToolRegistry(), adbClient);

        var pngDest = Path.Combine(_tempDir, "screen.png");
        var (_, shotRes) = await service.CaptureScreenshotAsync("DEV001", pngDest);
        Assert.True(shotRes.IsSuccess);
        Assert.True(File.Exists(pngDest));
        Assert.Empty(Directory.GetFiles(_tempDir, "*.droidforge.part"));
        var savedBytes = await File.ReadAllBytesAsync(pngDest);
        Assert.Equal([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], savedBytes[..8]);

        // Bugreport declined -> does not call adbClient
        confirm.ShouldConfirm = false;
        var zipDest = Path.Combine(_tempDir, "report.zip");
        var (_, declined) = await service.CaptureBugreportAsync("DEV001", zipDest);
        Assert.False(declined.IsSuccess);
        Assert.Equal(ErrorCode.ConfirmationDeclined, declined.Error.Code);
        Assert.Equal(0, adbClient.BugreportCalls);

        // Bugreport confirmed -> succeeds
        confirm.ShouldConfirm = true;
        var (_, okBug) = await service.CaptureBugreportAsync("DEV001", zipDest);
        Assert.True(okBug.IsSuccess);
        Assert.Equal(1, adbClient.BugreportCalls);

        // Unsafe host artifact paths (reserved filename / relative / symlink) are blocked before touching disk or ADB
        var reservedShot = Path.Combine(_tempDir, "CON.png");
        var (_, badShot) = await service.CaptureScreenshotAsync("DEV001", reservedShot);
        Assert.False(badShot.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, badShot.Error.Code);

        var reservedBug = Path.Combine(_tempDir, "PRN.zip");
        var (_, badBug) = await service.CaptureBugreportAsync("DEV001", reservedBug);
        Assert.False(badBug.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, badBug.Error.Code);
        Assert.Equal(1, adbClient.BugreportCalls);
    }

    [Fact]
    public async Task EnableWirelessTcpIpAndRevertUsb_RequiresHighRiskConfirmationAndUsbTransport()
    {
        var registry = new OnlineRegistry();
        var confirm = new RecordingConfirm { ShouldConfirm = false };
        var engine = new OperationEngine(new NoOpRepo(), confirm, new DeviceLockManager(), NullLogger<OperationEngine>.Instance);
        var adbClient = new FakeCaptureAdbClient();
        var service = new DeviceMaintenanceService(engine, registry, new UnusedToolRegistry(), adbClient);

        // 1. Declining confirmation blocks adb tcpip 5555
        var (_, declined) = await service.EnableWirelessTcpIpAsync("DEV001", 5555);
        Assert.False(declined.IsSuccess);
        Assert.Equal(ErrorCode.ConfirmationDeclined, declined.Error.Code);
        Assert.Equal(RiskLevel.High, confirm.LastRequest?.Risk);
        Assert.Contains(confirm.LastRequest!.Details, d => d.Contains("unencrypted", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(adbClient.TcpIpPorts);

        // 2. Confirming switches USB device to TCP/IP 5555 and includes revert guidance
        confirm.ShouldConfirm = true;
        var (_, enabled) = await service.EnableWirelessTcpIpAsync("DEV001", 5555);
        Assert.True(enabled.IsSuccess);
        Assert.Equal([5555], adbClient.TcpIpPorts);
        Assert.Contains("adb usb", enabled.Value, StringComparison.OrdinalIgnoreCase);

        // 3. Reverting runs adb usb
        var (_, reverted) = await service.RevertAdbToUsbAsync("DEV001");
        Assert.True(reverted.IsSuccess);
        Assert.Equal(1, adbClient.SwitchToUsbCalls);

        // 4. Port out of bounds fails before confirmation
        confirm.CallCount = 0;
        var (_, badPort) = await service.EnableWirelessTcpIpAsync("DEV001", 80);
        Assert.False(badPort.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, badPort.Error.Code);
        Assert.Equal(0, confirm.CallCount);

        // 5. Missing/offline device fails on RevertAdbToUsbAsync
        var (_, missingRevert) = await service.RevertAdbToUsbAsync("MISSING");
        Assert.False(missingRevert.IsSuccess);
        Assert.Equal(ErrorCode.DeviceNotFound, missingRevert.Error.Code);

        // 6. Non-USB (WirelessTcp) device cannot initialize adb tcpip
        var wifiRegistry = new OnlineRegistry(ConnectionType.WirelessTcp, "192.168.1.50:5555");
        var wifiService = new DeviceMaintenanceService(
            new OperationEngine(new NoOpRepo(), confirm, new DeviceLockManager(), NullLogger<OperationEngine>.Instance),
            wifiRegistry,
            new UnusedToolRegistry(),
            adbClient);
        var (_, nonUsb) = await wifiService.EnableWirelessTcpIpAsync("192.168.1.50:5555", 5555);
        Assert.False(nonUsb.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, nonUsb.Error.Code);
    }

    [Fact]
    public async Task ScrcpyService_ManagesPerDeviceSessionsAndPreventsDuplicateLaunches()
    {
        var registry = new OnlineRegistry();
        var engine = new OperationEngine(new NoOpRepo(), new RecordingConfirm(), new DeviceLockManager(), NullLogger<OperationEngine>.Instance);
        var launcher = new FakeScrcpyLauncher();
        var service = new ScrcpyService(launcher, registry, engine);

        var (_, started) = await service.StartMirroringAsync("DEV001", new ScrcpyLaunchOptions { MaxSize = 1440, MaxFps = 60, ReadOnly = true });
        Assert.True(started.IsSuccess);
        Assert.NotNull(service.GetActiveSession("DEV001"));

        // Duplicate start blocked
        var (_, dup) = await service.StartMirroringAsync("DEV001");
        Assert.False(dup.IsSuccess);
        Assert.Equal(ErrorCode.OperationConflict, dup.Error.Code);

        // Stop clears active session
        Assert.True(service.StopMirroring("DEV001"));
        Assert.Null(service.GetActiveSession("DEV001"));
        Assert.Contains(started.Value.ProcessId, launcher.StoppedPids);

        // SettingsValidator handles ScrcpyPathOverride across Windows/Linux/macOS
        var bad = new AppSettings { ScrcpyPathOverride = "relative/scrcpy" };
        Assert.False(SettingsValidator.Validate(bad).IsSuccess);
        var qualifiedScrcpy = Path.Combine(Path.GetTempPath(), "scrcpy", OperatingSystem.IsWindows() ? "scrcpy.exe" : "scrcpy");
        var good = new AppSettings { ScrcpyPathOverride = qualifiedScrcpy };
        Assert.True(SettingsValidator.Validate(good).IsSuccess);
    }

    [Fact]
    public async Task DeviceMaintenanceService_PortForwardingRequiresAdvancedMode_AndValidatesPorts()
    {
        var registry = new OnlineRegistry();
        var engine = new OperationEngine(new NoOpRepo(), new RecordingConfirm { ShouldConfirm = true }, new DeviceLockManager(), NullLogger<OperationEngine>.Instance);
        var adbClient = new FakeCaptureAdbClient();
        var service = new DeviceMaintenanceService(engine, registry, new UnusedToolRegistry(), adbClient);

        var (_, blocked) = await service.AddPortForwardAsync("DEV001", AdbForwardDirection.Forward, 8080, 8080, allowAdvancedOperations: false);
        Assert.False(blocked.IsSuccess);
        Assert.Equal(ErrorCode.PermissionDenied, blocked.Error.Code);

        var (_, invalidPort) = await service.AddPortForwardAsync("DEV001", AdbForwardDirection.Forward, 0, 8080, allowAdvancedOperations: true);
        Assert.False(invalidPort.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, invalidPort.Error.Code);

        var (_, added) = await service.AddPortForwardAsync("DEV001", AdbForwardDirection.Forward, 8080, 8081, allowAdvancedOperations: true);
        Assert.True(added.IsSuccess);

        var listed = await service.ListPortForwardsAsync("DEV001");
        Assert.True(listed.IsSuccess);
        var rule = Assert.Single(listed.Value);
        Assert.Equal(8080, rule.HostPort);
        Assert.Equal(8081, rule.DevicePort);

        var (_, removed) = await service.RemovePortForwardAsync("DEV001", rule, allowAdvancedOperations: true);
        Assert.True(removed.IsSuccess);
        Assert.Empty((await service.ListPortForwardsAsync("DEV001")).Value);
    }

    private sealed class FakeScrcpyLauncher : IScrcpyLauncher
    {
        public List<int> StoppedPids { get; } = [];

        public Result<IReadOnlyList<string>> BuildArguments(DeviceSerial serial, string? windowTitle, ScrcpyLaunchOptions options) =>
            Result<IReadOnlyList<string>>.Success(["--serial", serial.Value]);

        public Task<Result<ScrcpySessionInfo>> LaunchAsync(DeviceSerial serial, string? windowTitle, ScrcpyLaunchOptions options, Action<int>? onExited = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<ScrcpySessionInfo>.Success(new ScrcpySessionInfo(4242, serial.Value, @"C:\Tools\scrcpy.exe", false, null, DateTimeOffset.UtcNow)));

        public bool StopSession(int processId)
        {
            StoppedPids.Add(processId);
            return true;
        }
    }

    private sealed class FakeCaptureAdbClient : IAdbClient
    {
        public int BugreportCalls { get; private set; }
        public Task<Result<IReadOnlyList<DeviceListEntry>>> ListDevicesAsync(CancellationToken ct = default) => Task.FromResult(Result<IReadOnlyList<DeviceListEntry>>.Success([]));
        public Task<Result<IReadOnlyList<DeviceProperty>>> GetPropertiesAsync(DeviceSerial serial, CancellationToken ct = default) => Task.FromResult(Result<IReadOnlyList<DeviceProperty>>.Success([]));
        public Task<Result<BatteryInfo>> GetBatteryAsync(DeviceSerial serial, CancellationToken ct = default) => Task.FromResult(Result<BatteryInfo>.Failure(ErrorCode.CommandFailed, "unused"));
        public Task<Result<StorageInfo>> GetStorageAsync(DeviceSerial serial, CancellationToken ct = default) => Task.FromResult(Result<StorageInfo>.Failure(ErrorCode.CommandFailed, "unused"));
        public Task<Result<StorageInfo>> GetSharedStorageAsync(DeviceSerial serial, CancellationToken ct = default) => Task.FromResult(Result<StorageInfo>.Failure(ErrorCode.CommandFailed, "unused"));
        public Task<Result<string?>> GetUserDeviceNameAsync(DeviceSerial serial, CancellationToken ct = default) => Task.FromResult(Result<string?>.Success(null));
        public Task<Result<string?>> GetKernelVersionAsync(DeviceSerial serial, CancellationToken ct = default) => Task.FromResult(Result<string?>.Success(null));
        public Task<Result<TimeSpan>> GetUptimeAsync(DeviceSerial serial, CancellationToken ct = default) => Task.FromResult(Result<TimeSpan>.Success(TimeSpan.Zero));
        public Task<Result> RebootAsync(DeviceSerial serial, RebootMode mode, CancellationToken ct = default) => Task.FromResult(Result.Success());
        public Task<Result<string>> CheckMdnsAsync(CancellationToken ct = default) => Task.FromResult(Result<string>.Success("mdns"));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> ListMdnsServicesAsync(CancellationToken ct = default) => Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
        public Task<Result<string>> PairWirelessAsync(NetworkEndpoint endpoint, PairingCode code, CancellationToken ct = default) => Task.FromResult(Result<string>.Success("ok"));
        public Task<Result<string>> ConnectWirelessAsync(NetworkEndpoint endpoint, CancellationToken ct = default) => Task.FromResult(Result<string>.Success("ok"));
        public Task<Result<string>> DisconnectWirelessAsync(NetworkEndpoint endpoint, CancellationToken ct = default) => Task.FromResult(Result<string>.Success("ok"));
        public Task<Result> StartServerAsync(CancellationToken ct = default) => Task.FromResult(Result.Success());
        public Task<Result> KillServerAsync(CancellationToken ct = default) => Task.FromResult(Result.Success());

        public Task<Result<byte[]>> CaptureScreenshotAsync(DeviceSerial serial, CancellationToken ct = default) =>
            Task.FromResult(Result<byte[]>.Success([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00]));

        public async Task<Result<string>> CaptureBugreportAsync(DeviceSerial serial, string hostDestinationZipPath, IProgress<string>? progress = null, CancellationToken ct = default)
        {
            BugreportCalls++;
            await File.WriteAllBytesAsync(hostDestinationZipPath, [0x50, 0x4B, 0x05, 0x06], ct);
            return Result<string>.Success(hostDestinationZipPath);
        }

        private readonly List<AdbPortForwardRule> _forwards = [];

        public Task<Result<IReadOnlyList<AdbPortForwardRule>>> ListPortForwardsAsync(DeviceSerial serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AdbPortForwardRule>>.Success(_forwards.ToArray()));

        public Task<Result> AddPortForwardAsync(DeviceSerial serial, AdbForwardDirection direction, int hostPort, int devicePort, CancellationToken cancellationToken = default)
        {
            _forwards.Add(new AdbPortForwardRule(direction, hostPort, devicePort, $"tcp:{hostPort}", $"tcp:{devicePort}"));
            return Task.FromResult(Result.Success());
        }

        public Task<Result> RemovePortForwardAsync(DeviceSerial serial, AdbPortForwardRule rule, CancellationToken cancellationToken = default)
        {
            _forwards.Remove(rule);
            return Task.FromResult(Result.Success());
        }

        public List<int> TcpIpPorts { get; } = [];
        public int SwitchToUsbCalls { get; private set; }

        public Task<Result<string>> EnableTcpIpModeAsync(DeviceSerial serial, int port = 5555, CancellationToken cancellationToken = default)
        {
            TcpIpPorts.Add(port);
            return Task.FromResult(Result<string>.Success($"restarting in TCP mode port: {port}"));
        }

        public Task<Result<string>> SwitchToUsbModeAsync(DeviceSerial serial, CancellationToken cancellationToken = default)
        {
            SwitchToUsbCalls++;
            return Task.FromResult(Result<string>.Success("restarting in USB mode"));
        }
    }

    private sealed class RecordingConfirm : IConfirmationService
    {
        public bool ShouldConfirm { get; set; } = true;
        public int CallCount { get; set; }
        public ConfirmationRequest? LastRequest { get; private set; }
        public Task<bool> ConfirmAsync(ConfirmationRequest request, CancellationToken ct = default)
        {
            CallCount++;
            LastRequest = request;
            return Task.FromResult(ShouldConfirm);
        }
    }

    private sealed class NoOpRepo : IOperationRepository
    {
        public Task SaveAsync(OperationRecord r, CancellationToken ct = default) => Task.CompletedTask;
        public Task<OperationRecord?> GetAsync(Guid id, CancellationToken ct = default) => Task.FromResult<OperationRecord?>(null);
        public Task<IReadOnlyList<OperationRecord>> GetRecentAsync(int limit = 100, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<OperationRecord>>([]);
        public Task<int> MarkInterruptedAsync(DateTimeOffset recoveredAt, CancellationToken ct = default) => Task.FromResult(0);
        public Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct = default) => Task.FromResult(0);
        public Task<int> DeleteAllAsync(CancellationToken ct = default) => Task.FromResult(0);
    }

    private sealed class UnusedToolRegistry : IToolRegistry
    {
        public event EventHandler? ToolsChanged { add { } remove { } }
        public ToolInfo Get(ToolKind kind) => ToolInfo.NotChecked(kind);
        public Task<IReadOnlyList<ToolInfo>> DetectAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ToolInfo>>([]);
    }

    private sealed class OnlineRegistry(
        ConnectionType connectionType = ConnectionType.Usb,
        string serial = "DEV001") : IDeviceRegistry
    {
        public IReadOnlyList<AndroidDevice> Devices { get; } =
        [
            new AndroidDevice { Serial = serial, Engine = DeviceEngine.Adb, Status = DeviceStatus.Online, Mode = DeviceMode.System, ConnectionType = connectionType },
        ];
        public AndroidDevice? SelectedDevice => Devices[0];
        public ConnectionState ConnectionState { get; } = new();
        public IReadOnlyList<DeviceSession> Sessions => [];
        public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices => [];
        public event EventHandler? StateChanged { add { } remove { } }
        public void SelectDevice(string? serial) { }
        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken ct = default) => Task.FromResult(Result<IReadOnlyList<AndroidDevice>>.Success(Devices));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken ct = default) => Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
    }
}
