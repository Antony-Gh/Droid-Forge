using System.IO.Compression;
using System.Text;
using DroidForge.Application.Operations;
using DroidForge.Application.Services;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DroidForge.Application.Tests;

public sealed class RecoveryAndUnlockServiceTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "droidforge-rec-tests-" + Guid.NewGuid().ToString("N"));

    public RecoveryAndUnlockServiceTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task RecoveryCenter_ValidatesOtaZipAndSideloadsOnlyInSideloadMode()
    {
        var otaPath = Path.Combine(_tempDir, "ota-shiba.zip");
        using (var zip = ZipFile.Open(otaPath, ZipArchiveMode.Create))
        {
            using (var s = zip.CreateEntry("payload.bin").Open()) s.Write("PAYLOAD"u8.ToArray());
            using (var s = zip.CreateEntry("META-INF/com/android/metadata").Open())
                s.Write(Encoding.UTF8.GetBytes("pre-device=shiba\npost-build=AP2A\npost-security-patch-level=2026-04-05\n"));
        }

        var recoveryClient = new FakeRecoveryClient();
        var sideloadDevice = new AndroidDevice
        {
            Serial = "REC001",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.Sideload,
            ConnectionType = ConnectionType.Usb,
        };
        var service = CreateRecoveryService(recoveryClient, sideloadDevice, confirmAll: true);

        var val = await service.ValidateOtaPackageAsync(otaPath);
        Assert.True(val.IsSuccess);
        Assert.True(val.Value.IsValidOtaZip);
        Assert.True(val.Value.HasPayloadBin);
        Assert.Equal("shiba", val.Value.TargetDevice);

        var sideloadRes = await service.SideloadOtaPackageAsync("REC001", otaPath);
        Assert.True(sideloadRes.IsSuccess);
        Assert.Equal(1, recoveryClient.SideloadCalls);
    }

    [Fact]
    public async Task RecoveryCenter_RejectsSideloadWhenDeviceIsNotInSideloadMode()
    {
        var otaPath = Path.Combine(_tempDir, "ota.zip");
        using (var zip = ZipFile.Open(otaPath, ZipArchiveMode.Create))
        {
            using var s = zip.CreateEntry("payload.bin").Open();
            s.Write("PAYLOAD"u8.ToArray());
        }

        var systemDevice = new AndroidDevice
        {
            Serial = "REC002",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
        };
        var service = CreateRecoveryService(new FakeRecoveryClient(), systemDevice, confirmAll: true);

        var res = await service.SideloadOtaPackageAsync("REC002", otaPath);
        Assert.False(res.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, res.Error.Code);
    }

    [Fact]
    public async Task UnlockCenter_EnforcesAdvancedModeDataLossAckAndOemUnlockAbility()
    {
        var fbDevice = new AndroidDevice
        {
            Serial = "ULK001",
            Engine = DeviceEngine.Fastboot,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.Bootloader,
            ConnectionType = ConnectionType.Usb,
            FastbootInfo = new FastbootDeviceInfo { Product = "shiba", LockState = BootloaderLockState.Locked, SecureBoot = true },
        };

        // 1. OEM unlock ability = 0 -> blocked!
        var blockedClient = new FakeUnlockClient { UnlockAbility = false };
        var blockedService = CreateUnlockService(blockedClient, fbDevice, confirmAll: true);
        var blockedRes = await blockedService.ExecuteAuditedUnlockAsync("ULK001", isAdvancedMode: true, acknowledgedDataErasure: true);
        Assert.False(blockedRes.IsSuccess);
        Assert.Equal(ErrorCode.PermissionDenied, blockedRes.Error.Code);
        Assert.Equal(0, blockedClient.UnlockCalls);

        // 2. OEM unlock ability = 1, missing Advanced Mode -> blocked!
        var allowedClient = new FakeUnlockClient { UnlockAbility = true };
        var allowedService = CreateUnlockService(allowedClient, fbDevice, confirmAll: true);
        var noAdv = await allowedService.ExecuteAuditedUnlockAsync("ULK001", isAdvancedMode: false, acknowledgedDataErasure: true);
        Assert.False(noAdv.IsSuccess);

        // 3. Missing data-loss acknowledgment -> blocked!
        var noAck = await allowedService.ExecuteAuditedUnlockAsync("ULK001", isAdvancedMode: true, acknowledgedDataErasure: false);
        Assert.False(noAck.IsSuccess);

        // 4. All gates satisfied -> sends official fastboot flashing unlock
        var ok = await allowedService.ExecuteAuditedUnlockAsync("ULK001", isAdvancedMode: true, acknowledgedDataErasure: true);
        Assert.True(ok.IsSuccess);
        Assert.Equal(1, allowedClient.UnlockCalls);
    }

    [Fact]
    public async Task UnlockCenter_DoesNotFalseAbortOnDisplayNameFallbackAndFailsClosedOnAbilityQueryError()
    {
        var unknownProductDev = new AndroidDevice
        {
            Serial = "ULK_FB2",
            Engine = DeviceEngine.Fastboot,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.Bootloader,
            ConnectionType = ConnectionType.Usb,
            Info = new DeviceInfo { Model = "Google Pixel 9 Pro" },
            FastbootInfo = new FastbootDeviceInfo { Product = string.Empty, LockState = BootloaderLockState.Locked },
        };

        var unlockingClient = new FakeUnlockClient { UnlockAbility = true };
        var engine = new OperationEngine(new InMemoryOpRepo(), new AutoConfirm(true), new DeviceLockManager(), NullLogger<OperationEngine>.Instance, TimeProvider.System);
        var serviceWithLiveProduct = new UnlockCenterService(
            new StubFastbootClient(new FastbootDeviceInfo { Product = "komodo", LockState = BootloaderLockState.Locked }),
            unlockingClient,
            new SingleRegistry(unknownProductDev),
            engine);

        var okRes = await serviceWithLiveProduct.ExecuteAuditedUnlockAsync("ULK_FB2", isAdvancedMode: true, acknowledgedDataErasure: true);
        Assert.True(okRes.IsSuccess, okRes.IsSuccess ? "" : okRes.Error.Message);
        Assert.Equal(1, unlockingClient.UnlockCalls);

        // Live QueryUnlockAbilityAsync error aborts instead of proceeding blind
        var preOkThenFailClient = new FailSecondQueryUnlockClient();
        var failAbilityService = new UnlockCenterService(
            new StubFastbootClient(new FastbootDeviceInfo { Product = "komodo", LockState = BootloaderLockState.Locked }),
            preOkThenFailClient,
            new SingleRegistry(unknownProductDev),
            engine);
        var failRes = await failAbilityService.ExecuteAuditedUnlockAsync("ULK_FB2", isAdvancedMode: true, acknowledgedDataErasure: true);
        Assert.False(failRes.IsSuccess);
        Assert.Equal(ErrorCode.VerificationFailed, failRes.Error.Code);
        Assert.Equal(0, preOkThenFailClient.UnlockCalls);
    }

    private sealed class FailSecondQueryUnlockClient : IFastbootUnlockClient
    {
        private int _calls;
        public int UnlockCalls { get; private set; }
        public Task<Result<bool?>> QueryUnlockAbilityAsync(DeviceSerial serial, CancellationToken cancellationToken = default)
        {
            _calls++;
            return Task.FromResult(_calls == 1
                ? Result<bool?>.Success(true)
                : Result<bool?>.Failure(ErrorCode.Timeout, "USB timed out during live ability query."));
        }
        public Task<Result<string>> ExecuteFlashingUnlockAsync(DeviceSerial serial, CancellationToken cancellationToken = default)
        {
            UnlockCalls++;
            return Task.FromResult(Result<string>.Success("OKAY"));
        }
    }

    private static RecoveryCenterService CreateRecoveryService(IAdbRecoveryClient recoveryClient, AndroidDevice device, bool confirmAll)
    {
        var engine = new OperationEngine(new InMemoryOpRepo(), new AutoConfirm(confirmAll), new DeviceLockManager(), NullLogger<OperationEngine>.Instance, TimeProvider.System);
        return new RecoveryCenterService(new StubAdbClient(), recoveryClient, new SingleRegistry(device), engine, TimeProvider.System);
    }

    private static UnlockCenterService CreateUnlockService(IFastbootUnlockClient unlockClient, AndroidDevice device, bool confirmAll)
    {
        var engine = new OperationEngine(new InMemoryOpRepo(), new AutoConfirm(confirmAll), new DeviceLockManager(), NullLogger<OperationEngine>.Instance, TimeProvider.System);
        return new UnlockCenterService(new StubFastbootClient(device.FastbootInfo), unlockClient, new SingleRegistry(device), engine);
    }

    private sealed class FakeRecoveryClient : IAdbRecoveryClient
    {
        public int SideloadCalls { get; private set; }
        public Task<Result<string>> SideloadPackageAsync(DeviceSerial serial, string localZipPath, CancellationToken cancellationToken = default)
        {
            SideloadCalls++;
            return Task.FromResult(Result<string>.Success("Total xfer: 1.00x"));
        }
        public Task<Result<string>> ReadRecoveryLogAsync(DeviceSerial serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<string>.Success("recovery log ok"));
    }

    private sealed class FakeUnlockClient : IFastbootUnlockClient
    {
        public bool? UnlockAbility { get; set; }
        public int UnlockCalls { get; private set; }
        public Task<Result<bool?>> QueryUnlockAbilityAsync(DeviceSerial serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<bool?>.Success(UnlockAbility));
        public Task<Result<string>> ExecuteFlashingUnlockAsync(DeviceSerial serial, CancellationToken cancellationToken = default)
        {
            UnlockCalls++;
            return Task.FromResult(Result<string>.Success("OKAY"));
        }
    }

    private sealed class StubFastbootClient(FastbootDeviceInfo? info) : IFastbootClient
    {
        public Task<Result<IReadOnlyList<FastbootDeviceEntry>>> ListDevicesAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<FastbootDeviceEntry>>.Success([]));
        public Task<Result<FastbootDeviceInfo>> GetBootloaderInfoAsync(DeviceSerial serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(info is not null ? Result<FastbootDeviceInfo>.Success(info) : Result<FastbootDeviceInfo>.Failure(ErrorCode.CommandFailed, "none"));
        public Task<Result> RebootAsync(DeviceSerial serial, RebootMode mode, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
    }

    private sealed class StubAdbClient : IAdbClient
    {
        public Task<Result<IReadOnlyList<DeviceListEntry>>> ListDevicesAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<DeviceListEntry>>.Success([]));
        public Task<Result<IReadOnlyList<DeviceProperty>>> GetPropertiesAsync(DeviceSerial serial, CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<DeviceProperty>>.Success([]));
        public Task<Result<BatteryInfo>> GetBatteryAsync(DeviceSerial serial, CancellationToken cancellationToken = default) => Task.FromResult(Result<BatteryInfo>.Failure(ErrorCode.CommandFailed, "unused"));
        public Task<Result<StorageInfo>> GetStorageAsync(DeviceSerial serial, CancellationToken cancellationToken = default) => Task.FromResult(Result<StorageInfo>.Failure(ErrorCode.CommandFailed, "unused"));
        public Task<Result<StorageInfo>> GetSharedStorageAsync(DeviceSerial serial, CancellationToken cancellationToken = default) => Task.FromResult(Result<StorageInfo>.Failure(ErrorCode.CommandFailed, "unused"));
        public Task<Result<string?>> GetUserDeviceNameAsync(DeviceSerial serial, CancellationToken cancellationToken = default) => Task.FromResult(Result<string?>.Success(null));
        public Task<Result<string?>> GetKernelVersionAsync(DeviceSerial serial, CancellationToken cancellationToken = default) => Task.FromResult(Result<string?>.Success(null));
        public Task<Result<TimeSpan>> GetUptimeAsync(DeviceSerial serial, CancellationToken cancellationToken = default) => Task.FromResult(Result<TimeSpan>.Success(TimeSpan.Zero));
        public Task<Result> RebootAsync(DeviceSerial serial, RebootMode mode, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
        public Task<Result<string>> CheckMdnsAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<string>.Success("ok"));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> ListMdnsServicesAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
        public Task<Result<string>> PairWirelessAsync(NetworkEndpoint endpoint, PairingCode code, CancellationToken cancellationToken = default) => Task.FromResult(Result<string>.Success("ok"));
        public Task<Result<string>> ConnectWirelessAsync(NetworkEndpoint endpoint, CancellationToken cancellationToken = default) => Task.FromResult(Result<string>.Success("ok"));
        public Task<Result<string>> DisconnectWirelessAsync(NetworkEndpoint endpoint, CancellationToken cancellationToken = default) => Task.FromResult(Result<string>.Success("ok"));
        public Task<Result> StartServerAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
        public Task<Result> KillServerAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
    }

    private sealed class InMemoryOpRepo : IOperationRepository
    {
        public Task SaveAsync(OperationRecord operation, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<OperationRecord>> GetRecentAsync(int limit, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<OperationRecord>>([]);
        public Task<OperationRecord?> GetAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<OperationRecord?>(null);
        public Task<int> MarkInterruptedAsync(DateTimeOffset now, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<int> DeleteAllAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
    }

    private sealed class AutoConfirm(bool approve) : IConfirmationService
    {
        public Task<bool> ConfirmAsync(ConfirmationRequest request, CancellationToken cancellationToken = default) => Task.FromResult(approve);
    }

    private sealed class SingleRegistry(AndroidDevice device) : IDeviceRegistry
    {
        public IReadOnlyList<AndroidDevice> Devices => [device];
        public AndroidDevice? SelectedDevice => device;
        public ConnectionState ConnectionState { get; } = new() { AdbTool = ToolInfo.NotChecked(ToolKind.Adb), FastbootTool = ToolInfo.NotChecked(ToolKind.Fastboot) };
        public IReadOnlyList<DeviceSession> Sessions => [];
        public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices => [];
        public event EventHandler? StateChanged { add { } remove { } }
        public void SelectDevice(string? serial1) { }
        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<AndroidDevice>>.Success(Devices));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
    }
}
