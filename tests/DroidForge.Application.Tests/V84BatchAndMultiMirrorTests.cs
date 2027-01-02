using System.Security.Cryptography;
using DroidForge.Application.Operations;
using DroidForge.Application.Services;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Protocols;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DroidForge.Application.Tests;

public sealed class V84BatchAndMultiMirrorTests : IDisposable
{
    private readonly string _tempDir;

    public V84BatchAndMultiMirrorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "droidforge-v84-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task MultiDeviceMirrorService_OpensConcurrentTiles_RoutesFrames_AndBroadcastsScaledTouches()
    {
        var devA = MakeOnlineAdbDevice("DEV_GRID_1", "Pixel 9");
        var devB = MakeOnlineAdbDevice("DEV_GRID_2", "Galaxy S24");
        var registry = new StubRegistry([devA, devB]);
        var settings = new StubSettingsService(new AppSettings
        {
            CompanionProfile = new CompanionHelperProfile
            {
                PackageName = "com.droidforge.companion",
                ExpectedSignerSha256 = "AA:BB",
                MinVersionCode = 80400,
            },
        });
        var decoderFactory = new StubDecoderFactory();
        var sessionClient = new StubMirrorSessionClient();
        var socketCoordinator = new MirrorSocketCoordinator();

        await using var service = new MultiDeviceMirrorService(
            registry,
            new StubCompanionVerifier(),
            new StubPackageClient(),
            settings,
            new StubFfmpegManager(),
            decoderFactory,
            sessionClient,
            NullLogger<MultiDeviceMirrorService>.Instance,
            socketCoordinator);

        // If Single Mirror already owns a device socket, Grid must fail fast with OperationConflict
        Assert.True(socketCoordinator.TryAcquire("DEV_GRID_1", "Single Mirror", out _));
        var preConflict = await service.StartTileAsync("DEV_GRID_1");
        Assert.False(preConflict.IsSuccess);
        Assert.Equal(ErrorCode.OperationConflict, preConflict.Error.Code);
        socketCoordinator.Release("DEV_GRID_1", "Single Mirror");

        var r1 = await service.StartTileAsync("DEV_GRID_1");
        var r2 = await service.StartTileAsync("DEV_GRID_2");
        Assert.True(r1.IsSuccess);
        Assert.True(r2.IsSuccess);
        Assert.Equal(2, service.ActiveSerials.Count);

        // Single Mirror cannot steal active grid tile socket
        Assert.False(socketCoordinator.TryAcquire("DEV_GRID_1", "Single Mirror", out var owner));
        Assert.Equal("Multi-Device Grid", owner);

        // Duplicate tile start returns OperationConflict
        var dup = await service.StartTileAsync("DEV_GRID_1");
        Assert.False(dup.IsSuccess);
        Assert.Equal(ErrorCode.OperationConflict, dup.Error.Code);

        // Simulate decoded frames of different resolutions on each tile
        long receivedSeqA = 0;
        long receivedSeqB = 0;
        service.TileFrameReceived += (_, e) =>
        {
            if (e.DeviceSerial == "DEV_GRID_1") receivedSeqA = e.FrameSequence;
            if (e.DeviceSerial == "DEV_GRID_2") receivedSeqB = e.FrameSequence;
        };

        await decoderFactory.Decoders[0].EmitAsync(new DecodedVideoFrame(1080, 2400, 1080 * 4, new byte[1080 * 2400 * 4]));
        await decoderFactory.Decoders[1].EmitAsync(new DecodedVideoFrame(720, 1600, 720 * 4, new byte[720 * 1600 * 4]));
        Assert.Equal(1, receivedSeqA);
        Assert.Equal(1, receivedSeqB);

        // Broadcast touch at (0.5, 0.25) scales independently per tile's active frame size
        var broadcastRes = await service.BroadcastNormalizedTouchAsync(
            ["DEV_GRID_1", "DEV_GRID_2"],
            MirrorTouchAction.Down,
            normalizedX: 0.5,
            normalizedY: 0.25,
            buttons: 1);

        Assert.True(broadcastRes.IsSuccess);
        Assert.Equal(2, broadcastRes.Value.AttemptedCount);
        Assert.Equal(2, broadcastRes.Value.SucceededCount);

        var msgA = Assert.IsType<MirrorTouchControlMessage>(Assert.Single(sessionClient.Sessions["DEV_GRID_1"].SentMessages));
        var msgB = Assert.IsType<MirrorTouchControlMessage>(Assert.Single(sessionClient.Sessions["DEV_GRID_2"].SentMessages));
        Assert.Equal((ushort)1080, msgA.ScreenWidth);
        Assert.Equal((ushort)2400, msgA.ScreenHeight);
        Assert.Equal((ushort)720, msgB.ScreenWidth);
        Assert.Equal((ushort)1600, msgB.ScreenHeight);
        Assert.Equal((ushort)32768, msgA.NormalizedX);
        Assert.Equal((ushort)32768, msgB.NormalizedX);

        // Broadcast hardware key reaches both tiles
        var keyRes = await service.BroadcastControlAsync(
            [],
            new MirrorKeyControlMessage(MirrorKeyAction.Down, 4, 0, 0, 0));
        Assert.True(keyRes.IsSuccess);
        Assert.Equal(2, keyRes.Value.SucceededCount);

        await service.StopTileAsync("DEV_GRID_1");
        Assert.False(service.IsTileActive("DEV_GRID_1"));
        Assert.True(service.IsTileActive("DEV_GRID_2"));

        await service.StopAllAsync();
        Assert.Empty(service.ActiveSerials);
    }

    [Fact]
    public async Task FastbootBatchProfileService_ParsesScripts_BlocksUnsafeWipes_AndExecutesAuditedSequence()
    {
        var dirSafe = Path.Combine(_tempDir, "safe-stock");
        Directory.CreateDirectory(dirSafe);
        var bootBytes = new byte[] { 0x41, 0x4E, 0x44, 0x52, 0x01, 0x02, 0x03, 0x04 };
        var dtboBytes = new byte[] { 0x44, 0x54, 0x42, 0x4F, 0x09, 0x08, 0x07, 0x06 };
        await File.WriteAllBytesAsync(Path.Combine(dirSafe, "boot.img"), bootBytes);
        await File.WriteAllBytesAsync(Path.Combine(dirSafe, "dtbo.img"), dtboBytes);
        await File.WriteAllTextAsync(Path.Combine(dirSafe, "android-info.txt"), "require board=komodo\nrequire version-bootloader=kmd-1.5\n");
        await File.WriteAllTextAsync(Path.Combine(dirSafe, "flash-all.sh"), """
            #!/bin/sh
            fastboot flash dtbo dtbo.img
            fastboot reboot-bootloader
            fastboot flash boot boot.img
            """);

        var fastbootDev = new AndroidDevice
        {
            Serial = "FB_V84_01",
            Engine = DeviceEngine.Fastboot,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.Bootloader,
            ConnectionType = ConnectionType.Usb,
            FastbootInfo = new FastbootDeviceInfo
            {
                Product = "komodo",
                BootloaderVersion = "kmd-1.5",
                LockState = BootloaderLockState.Unlocked,
                CurrentSlot = "a",
                SlotCount = 2,
                Variables = [],
            },
        };

        var registry = new StubRegistry([fastbootDev]);
        var flashClient = new FakeFastbootFlashClient();
        var fastbootClient = new FakeFastbootClient("komodo", "kmd-1.5", BootloaderLockState.Unlocked);
        var repo = new InMemoryFirmwareRepository();
        var opEngine = new OperationEngine(
            new InMemoryOperationRepository(),
            new AlwaysApproveConfirmation(),
            new DeviceLockManager(),
            NullLogger<OperationEngine>.Instance,
            TimeProvider.System);
        var service = new FastbootBatchProfileService(repo, fastbootClient, flashClient, registry, opEngine, TimeProvider.System, NullLogger<FastbootBatchProfileService>.Instance);

        var inspectRes = await service.InspectDirectoryAsync(dirSafe);
        Assert.True(inspectRes.IsSuccess);
        var profile = inspectRes.Value;
        Assert.Equal("komodo", profile.TargetBoard);
        Assert.Equal("kmd-1.5", profile.RequiredBootloaderVersion);
        Assert.DoesNotContain(profile.Issues, i => i.IsBlocking);
        Assert.Equal(3, profile.Steps.Count);
        Assert.Equal(FastbootBatchStepKind.FlashPartition, profile.Steps[0].Kind);
        Assert.Equal(FastbootBatchStepKind.RebootBootloader, profile.Steps[1].Kind);
        Assert.Equal(FastbootBatchStepKind.FlashPartition, profile.Steps[2].Kind);

        // JSON round-trip preserves and re-validates containment
        var json = service.SerializeProfileJson(profile);
        var reloaded = service.DeserializeProfileJson(json);
        Assert.True(reloaded.IsSuccess);
        Assert.Equal(3, reloaded.Value.Steps.Count);

        // Requires Advanced Mode
        var denied = await service.ExecuteBatchAsync("FB_V84_01", profile, isAdvancedMode: false);
        Assert.False(denied.IsSuccess);
        Assert.Equal(ErrorCode.PermissionDenied, denied.Error.Code);

        // Succeeds in Advanced Mode and runs in exact order
        var execRes = await service.ExecuteBatchAsync("FB_V84_01", profile, isAdvancedMode: true);
        Assert.True(execRes.IsSuccess);
        Assert.Equal(3, execRes.Value.CompletedSteps);
        Assert.Equal(["dtbo", "REBOOT", "boot"], flashClient.Events);

        // Tamper with boot.img after inspection -> Anti-TOCTOU SHA-256 verification blocks flash
        await File.WriteAllBytesAsync(Path.Combine(dirSafe, "boot.img"), [0xFF, 0xEE, 0xDD]);
        var tamperRes = await service.ExecuteBatchAsync("FB_V84_01", profile, isAdvancedMode: true);
        Assert.False(tamperRes.IsSuccess);
        Assert.Equal(ErrorCode.VerificationFailed, tamperRes.Error.Code);

        // Script containing -w or non-allowlisted partition flags blocking issues fail-closed
        var dirUnsafe = Path.Combine(_tempDir, "unsafe-stock");
        Directory.CreateDirectory(dirUnsafe);
        await File.WriteAllBytesAsync(Path.Combine(dirUnsafe, "boot.img"), bootBytes);
        await File.WriteAllBytesAsync(Path.Combine(dirUnsafe, "xbl.img"), [0x01, 0x02]);
        await File.WriteAllTextAsync(Path.Combine(dirUnsafe, "flash-all.bat"), """
            fastboot flash xbl xbl.img
            fastboot -w flash boot boot.img
            """);

        var unsafeInspect = await service.InspectDirectoryAsync(dirUnsafe);
        Assert.True(unsafeInspect.IsSuccess);
        Assert.Contains(unsafeInspect.Value.Issues, i => i.IsBlocking && i.Code == "NonAllowlistedPartition");
        Assert.Contains(unsafeInspect.Value.Issues, i => i.IsBlocking && i.Code == "DestructiveFlagBlocked");

        var unsafeRun = await service.ExecuteBatchAsync("FB_V84_01", unsafeInspect.Value, isAdvancedMode: true);
        Assert.False(unsafeRun.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, unsafeRun.Error.Code);

        // When Preserve Userdata (stripUserdataWipeFlag: true) is explicitly opted-in, -w downgrades to non-blocking UserdataWipeStripped
        var dirWipeOnly = Path.Combine(_tempDir, "wipe-strip-stock");
        Directory.CreateDirectory(dirWipeOnly);
        await File.WriteAllBytesAsync(Path.Combine(dirWipeOnly, "boot.img"), bootBytes);
        await File.WriteAllTextAsync(Path.Combine(dirWipeOnly, "flash-all.bat"), "fastboot -w flash boot boot.img\n");

        var strippedInspect = await service.InspectDirectoryAsync(dirWipeOnly, stripUserdataWipeFlag: true);
        Assert.True(strippedInspect.IsSuccess);
        Assert.DoesNotContain(strippedInspect.Value.Issues, i => i.IsBlocking);
        Assert.Contains(strippedInspect.Value.Issues, i => !i.IsBlocking && i.Code == "UserdataWipeStripped");
    }

    [Fact]
    public async Task FastbootBatchProfileService_EnforcesMissingSha256ShellOperatorsUnsafeFlagsSlotSuffixAndSerialParity()
    {
        Assert.True(FirmwareArchiveInspector.IsAllowlistedPartitionName("boot_a"));
        Assert.True(FirmwareArchiveInspector.IsAllowlistedPartitionName("vbmeta_b"));
        Assert.False(FirmwareArchiveInspector.IsAllowlistedPartitionName("_a"));
        Assert.False(FirmwareArchiveInspector.IsAllowlistedPartitionName("xbl_a"));

        var dir = Path.Combine(_tempDir, "sec-batch");
        Directory.CreateDirectory(dir);
        var bootBytes = new byte[] { 0x41, 0x4E, 0x44, 0x52, 0x01, 0x02, 0x03, 0x04 };
        await File.WriteAllBytesAsync(Path.Combine(dir, "boot.img"), bootBytes);
        await File.WriteAllTextAsync(Path.Combine(dir, "flash-all.sh"), """
            fastboot flash boot_a boot.img
            fastboot flash boot boot.img && echo pwned
            fastboot --disable-verity flash vbmeta boot.img
            """);

        var fastbootDev = new AndroidDevice
        {
            Serial = "FB_SEC_01",
            Engine = DeviceEngine.Fastboot,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.Bootloader,
            ConnectionType = ConnectionType.Usb,
        };
        var registry = new StubRegistry([fastbootDev]);
        var flashClient = new FakeFastbootFlashClient();
        var fastbootClient = new FakeFastbootClient("komodo", "kmd-1.5", BootloaderLockState.Unlocked);
        var opEngine = new OperationEngine(
            new InMemoryOperationRepository(),
            new AlwaysApproveConfirmation(),
            new DeviceLockManager(),
            NullLogger<OperationEngine>.Instance,
            TimeProvider.System);
        var service = new FastbootBatchProfileService(new InMemoryFirmwareRepository(), fastbootClient, flashClient, registry, opEngine, TimeProvider.System, NullLogger<FastbootBatchProfileService>.Instance);

        var inspected = await service.InspectDirectoryAsync(dir);
        Assert.True(inspected.IsSuccess);
        Assert.Contains(inspected.Value.Steps, s => s.PartitionName == "boot_a" && s.IsAllowlisted);
        Assert.Contains(inspected.Value.Issues, i => i.IsBlocking && i.Code == "ShellOperatorBlocked");
        Assert.Contains(inspected.Value.Issues, i => i.IsBlocking && i.Code == "UnsafeFlagBlocked");

        // Null ExpectedSha256 in deserialized JSON must produce blocking MissingExpectedSha256 & fail ExecuteBatchAsync
        var cleanProfile = new FastbootBatchProfile(
            "manual",
            dir,
            null,
            "komodo",
            null,
            "b1",
            [new FastbootBatchStep(1, "step-1", FastbootBatchStepKind.FlashPartition, "boot_a", "boot.img", Path.Combine(dir, "boot.img"), null, true, true, null)],
            [],
            DateTimeOffset.UtcNow);
        var json = service.SerializeProfileJson(cleanProfile);
        var reloaded = service.DeserializeProfileJson(json);
        Assert.True(reloaded.IsSuccess);
        Assert.Contains(reloaded.Value.Issues, i => i.IsBlocking && i.Code == "MissingExpectedSha256");

        var missingShaRun = await service.ExecuteBatchAsync("FB_SEC_01", cleanProfile, isAdvancedMode: true);
        Assert.False(missingShaRun.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, missingShaRun.Error.Code);

        // With valid SHA-256, ReportedSerial mismatch aborts before flashing
        fastbootClient.OverrideReportedSerial = "OTHER_SERIAL";
        var sha = Convert.ToHexStringLower(SHA256.HashData(bootBytes));
        var validProfile = cleanProfile with
        {
            Steps = [cleanProfile.Steps[0] with { ExpectedSha256 = sha }],
        };
        var mismatchRun = await service.ExecuteBatchAsync("FB_SEC_01", validProfile, isAdvancedMode: true);
        Assert.False(mismatchRun.IsSuccess);
        Assert.Equal(ErrorCode.VerificationFailed, mismatchRun.Error.Code);
        Assert.Empty(flashClient.Events);
    }

    private static AndroidDevice MakeOnlineAdbDevice(string serial, string model) => new()
    {
        Serial = serial,
        Engine = DeviceEngine.Adb,
        Status = DeviceStatus.Online,
        Mode = DeviceMode.System,
        ConnectionType = ConnectionType.Usb,
        Info = new DeviceInfo { Manufacturer = "Google", Model = model, AndroidVersion = "15", SdkLevel = 35 },
    };

    private sealed class AlwaysApproveConfirmation : IConfirmationService
    {
        public Task<bool> ConfirmAsync(ConfirmationRequest request, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private sealed class StubRegistry(IReadOnlyList<AndroidDevice> devices) : IDeviceRegistry
    {
        public IReadOnlyList<AndroidDevice> Devices { get; } = devices;
        public AndroidDevice? SelectedDevice => Devices.FirstOrDefault();
        public ConnectionState ConnectionState => new();
        public IReadOnlyList<DeviceSession> Sessions => [];
        public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices => [];
        public event EventHandler? StateChanged { add { } remove { } }
        public void SelectDevice(string? serial) { }
        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<AndroidDevice>>.Success(Devices));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
    }

    private sealed class StubSettingsService(AppSettings initial) : ISettingsService
    {
        public AppSettings Current { get; private set; } = initial;
        public event EventHandler<AppSettings>? SettingsChanged { add { } remove { } }
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<Result> UpdateAsync(AppSettings newSettings, CancellationToken cancellationToken = default) { Current = newSettings; return Task.FromResult(Result.Success()); }
    }

    private sealed class StubCompanionVerifier : ICompanionVerificationService
    {
        public Task<Result<CompanionVerificationResult>> InspectCompanionAsync(string serial, CompanionHelperProfile? profile, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<CompanionVerificationResult>.Success(new CompanionVerificationResult(
                CompanionVerificationState.Verified,
                CompanionVerificationSource.DumpsysSignatures,
                "Verified",
                [],
                InstalledVersionCode: 80400,
                InstalledVersionName: "8.4.0",
                ObservedSignerSha256: profile?.ExpectedSignerSha256)));
    }

    private sealed class StubPackageClient : IAdbPackageClient
    {
        public Task<Result<IReadOnlyList<AndroidPackageSummary>>> ListPackagesAsync(DeviceSerial serial, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<AndroidPackageDetails>> GetPackageDetailsAsync(DeviceSerial serial, AndroidPackageName packageName, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AndroidPackageDetails>.Success(new AndroidPackageDetails { PackageName = packageName, BaseApkPath = "/data/app/com.droidforge.companion/base.apk" }));
        public Task<Result<string>> InstallApkAsync(DeviceSerial serial, string localApkPath, ApkInstallOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<string>> InstallSplitApksAsync(DeviceSerial serial, IReadOnlyList<string> localApkPaths, ApkInstallOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result> UninstallPackageAsync(DeviceSerial serial, AndroidPackageName packageName, bool keepData = false, bool forCurrentUserOnly = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result> SetPackageEnabledAsync(DeviceSerial serial, AndroidPackageName packageName, bool enabled, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result> ForceStopPackageAsync(DeviceSerial serial, AndroidPackageName packageName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<string>>> GetPackageApkPathsAsync(DeviceSerial serial, AndroidPackageName packageName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class StubFfmpegManager : IFfmpegToolManager
    {
        public string InstallDirectory => Path.GetTempPath();
        public FfmpegStatusInfo DetectInstalled() => new(true, "ffmpeg.exe", "Managed");
        public Task<Result<FfmpegStatusInfo>> DownloadAndInstallAsync(bool lgplLicenseAccepted, FfmpegReleaseDescriptor release, IProgress<string>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class StubDecoderFactory : IMirrorVideoDecoderFactory
    {
        public List<StubDecoder> Decoders { get; } = [];
        public IMirrorVideoDecoder Create()
        {
            var dec = new StubDecoder();
            Decoders.Add(dec);
            return dec;
        }
    }

    private sealed class StubDecoder : IMirrorVideoDecoder
    {
        private Func<DecodedVideoFrame, ValueTask>? _onFrame;
        public Task<Result> StartAsync(string ffmpegExecutablePath, string videoCodec, Func<DecodedVideoFrame, ValueTask> onFrame, CancellationToken cancellationToken = default)
        {
            _onFrame = onFrame;
            return Task.FromResult(Result.Success());
        }
        public ValueTask EmitAsync(DecodedVideoFrame frame) => _onFrame!(frame);
        public Task<Result> FeedEncodedPacketAsync(ReadOnlyMemory<byte> encodedBytes, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubMirrorSessionClient : IMirrorSessionClient
    {
        public Dictionary<string, FakeMirrorSession> Sessions { get; } = [];
        public Task<Result<IMirrorSession>> OpenSessionAsync(DeviceSerial serial, string baseApkPath, CompanionToken token, CleanMirrorStartOptions? options = null, CancellationToken cancellationToken = default)
        {
            var session = new FakeMirrorSession(serial);
            Sessions[serial.Value] = session;
            return Task.FromResult<Result<IMirrorSession>>(Result<IMirrorSession>.Success(session));
        }
    }

    private sealed class FakeMirrorSession(DeviceSerial serial) : IMirrorSession
    {
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public DeviceSerial DeviceSerial { get; } = serial;
        public int LocalForwardPort => 27183;
        public List<MirrorControlMessage> SentMessages { get; } = [];
        public Task<Result> SendControlAsync(MirrorControlMessage message, CancellationToken cancellationToken = default)
        {
            SentMessages.Add(message);
            return Task.FromResult(Result.Success());
        }
        public async Task<Result> ReadMediaPacketsAsync(Func<MirrorMediaPacket, CancellationToken, ValueTask> onPacket, CancellationToken cancellationToken = default)
        {
            using var reg = cancellationToken.Register(() => _closed.TrySetResult());
            await _closed.Task.ConfigureAwait(false);
            return Result.Success();
        }
        public ValueTask DisposeAsync()
        {
            _closed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeFastbootClient(string product, string blVersion, BootloaderLockState lockState) : IFastbootClient
    {
        public string? OverrideReportedSerial { get; set; }
        public Task<Result<IReadOnlyList<FastbootDeviceEntry>>> ListDevicesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<FastbootDeviceInfo>> GetBootloaderInfoAsync(DeviceSerial serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<FastbootDeviceInfo>.Success(new FastbootDeviceInfo { Product = product, ReportedSerial = OverrideReportedSerial, BootloaderVersion = blVersion, LockState = lockState, CurrentSlot = "a", SlotCount = 2 }));
        public Task<Result> RebootAsync(DeviceSerial serial, RebootMode mode, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
    }

    private sealed class FakeFastbootFlashClient : IFastbootFlashClient
    {
        public List<string> Events { get; } = [];
        public Task<Result<string>> FlashPartitionAsync(DeviceSerial serial, string partitionName, string localImagePath, CancellationToken cancellationToken = default)
        {
            if (Events.Count == 1) Events.Add("REBOOT");
            Events.Add(partitionName);
            return Task.FromResult(Result<string>.Success($"Flashed {partitionName}"));
        }
        public Task<Result<string>> FlashUpdateZipAsync(DeviceSerial serial, string localZipPath, CancellationToken cancellationToken = default)
        {
            Events.Add("update-zip");
            return Task.FromResult(Result<string>.Success("Updated zip"));
        }
    }

    private sealed class InMemoryOperationRepository : IOperationRepository
    {
        public Task SaveAsync(OperationRecord operation, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<OperationRecord>> GetRecentAsync(int limit, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<OperationRecord>>([]);
        public Task<OperationRecord?> GetAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<OperationRecord?>(null);
        public Task<int> MarkInterruptedAsync(DateTimeOffset now, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<int> DeleteAllAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
    }

    private sealed class InMemoryFirmwareRepository : IFirmwareRepository
    {
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<FirmwarePackageRecord>> GetAllPackagesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<FirmwarePackageRecord>>([]);
        public Task<FirmwarePackageRecord?> GetPackageByIdAsync(string id, CancellationToken cancellationToken = default) => Task.FromResult<FirmwarePackageRecord?>(null);
        public Task UpsertPackageAsync(FirmwarePackageRecord record, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeletePackageAsync(string id, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<FirmwareHistoryEntry>> GetHistoryAsync(string? packageId = null, int limit = 100, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<FirmwareHistoryEntry>>([]);
        public Task RecordHistoryAsync(FirmwareHistoryEntry entry, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
