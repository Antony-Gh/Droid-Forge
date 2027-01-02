using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DroidForge.Desktop.Views;
using DroidForge.Application.Operations;
using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Protocols;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;
using DroidForge.Desktop.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DroidForge.Desktop.Tests;

public sealed class V8DesktopUiTests : IDisposable
{
    private readonly string _tempDir;

    public V8DesktopUiTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "df-v8-ui-" + Guid.NewGuid().ToString("N"));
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

    [AvaloniaFact]
    public async Task DashboardAndDeviceManager_SupportLiveTelemetryComparisonAndMultiMirrorSwitch()
    {
        var dev1 = MakeAdbDevice("PIX9A", "Pixel 9 Pro", "Google", 90, 29.5);
        var dev2 = MakeAdbDevice("SAMS24", "SM-S928B", "Samsung", 55, 33.1);
        var registry = new MultiDeviceRegistry([dev1, dev2]);
        var workspace = new WorkspaceContext { IsAdvancedMode = true };
        var dispatcher = new ImmediateDispatcher();

        using var dashVm = new DashboardViewModel(
            registry,
            new StubMaintenanceService(),
            new NoOpOperationEngine(),
            new StubDiagnosticsService(),
            new LiveLogBuffer(),
            workspace,
            dispatcher,
            new StubCompanionSessionService());

        Assert.True(dashVm.HasMultipleDevicesForComparison);
        Assert.Equal(2, dashVm.LiveTelemetryTiles.Count);
        Assert.True(dashVm.HasComparisonRows);

        await dashVm.RefreshDashboardTelemetryAsync();
        Assert.Contains(dashVm.LiveTelemetryTiles, t => t.RawSerial == "PIX9A" && t.TelemetrySource == "DFCP/1 Live" && t.ThermalSummary == "Nominal");

        dashVm.ShowComparisonDifferencesOnly = true;
        Assert.All(dashVm.ComparisonRows, r => Assert.True(r.IsDifferent));

        var mirrorSvc = new FakeCleanMirrorService();
        using var devVm = new DeviceManagerViewModel(
            registry,
            new StubMaintenanceService(),
            workspace,
            dispatcher,
            cleanMirrorService: mirrorSvc);

        Assert.True(devVm.HasMultipleMirrorTargets);
        Assert.Equal(2, devVm.OnlineMirrorTargets.Count);

        devVm.EmbeddedMirrorUseVirtualDisplay = true;
        devVm.EmbeddedMirrorVirtualDisplaySpec = "1600x900/240";
        await devVm.StartEmbeddedMirrorAsync();
        Assert.Equal("PIX9A", mirrorSvc.LastStartedSerial);
        Assert.Equal("1600x900/240", mirrorSvc.LastStartOptions?.VirtualDisplaySpec);

        await devVm.SwitchEmbeddedMirrorTargetAsync(devVm.OnlineMirrorTargets[1]);
        Assert.Equal("SAMS24", registry.SelectedDevice?.Serial);
        Assert.Equal("SAMS24", mirrorSvc.LastStartedSerial);
        Assert.True(mirrorSvc.StopCalls >= 1);

        // Multi-Device Mirror Grid & Broadcast Input (v8.4.0)
        var multiMirrorSvc = new FakeMultiMirrorService();
        using var gridVm = new DeviceManagerViewModel(
            registry,
            new StubMaintenanceService(),
            workspace,
            dispatcher,
            multiDeviceMirrorService: multiMirrorSvc);
        Assert.Equal(2, gridVm.MirrorGridTiles.Count);
        await gridVm.StartAllMirrorGridCommand.ExecuteAsync(null);
        Assert.Equal(2, gridVm.ActiveMirrorGridCount);
        Assert.True(gridVm.CanBroadcastToGrid);
        gridVm.BroadcastInputText = "hello grid";
        await gridVm.BroadcastGridTextCommand.ExecuteAsync(null);
        Assert.Single(multiMirrorSvc.BroadcastControls);
        Assert.Equal(string.Empty, gridVm.BroadcastInputText);
        await gridVm.SendGridTilePointerAsync(gridVm.MirrorGridTiles[0], MirrorTouchAction.Down, 0.5, 0.5, 1);
        Assert.Single(multiMirrorSvc.BroadcastTouches);
        await gridVm.StopAllMirrorGridCommand.ExecuteAsync(null);
        Assert.Equal(0, gridVm.ActiveMirrorGridCount);
    }

    [AvaloniaFact]
    public async Task BackupAppManagerFirmwareAndRepairViewModels_ExerciseV8Features()
    {
        var adbDev = MakeAdbDevice("PIX9A", "Pixel 9", "Google", 80, 30.0);
        var fbDev = new AndroidDevice
        {
            Serial = "FB001",
            Engine = DeviceEngine.Fastboot,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.Fastbootd,
            ConnectionType = ConnectionType.Usb,
            FastbootInfo = new FastbootDeviceInfo
            {
                Product = "tokay",
                Variables =
                [
                    new("super-partition-name", "super"),
                    new("is-userspace", "yes"),
                    new("current-slot", "b"),
                    new("is-logical:system_b", "yes"),
                    new("partition-size:system_b", "0x20000000"),
                ],
                RetrievedAt = DateTimeOffset.UtcNow,
            },
        };
        var registry = new MultiDeviceRegistry([adbDev]);
        var workspace = new WorkspaceContext { IsAdvancedMode = true };
        var dispatcher = new ImmediateDispatcher();

        // 1. BackupRestoreViewModel passphrase propagation
        var fakeBackup = new SpyBackupService();
        var picker = new FakePicker(_tempDir);
        using var bkpVm = new BackupRestoreViewModel(fakeBackup, registry, workspace, picker, new FakeOpener(), dispatcher);
        bkpVm.DestinationDirectory = _tempDir;
        bkpVm.CustomRemotePath = "/sdcard/Download";
        bkpVm.EncryptArchive = true;
        bkpVm.BackupPassphrase = "VaultPassword8";
        await bkpVm.StartBackupAsync();
        Assert.Equal("VaultPassword8", fakeBackup.LastEncryptionPassword);

        // 2. AppManagerViewModel batch export
        var fakeApps = new SpyAppManagerService(_tempDir);
        using var appVm = new AppManagerViewModel(
            fakeApps,
            registry,
            workspace,
            picker,
            dispatcher,
            localApkInspector: new StubLocalApkInspector(),
            oemCatalogService: new StubOemCatalogService());
        await appVm.RefreshPackagesAsync();
        Assert.NotEmpty(appVm.VisiblePackages);
        appVm.VisiblePackages.Single(p => p.PackageName == "com.example.one").IsSelectedForBatch = true;
        await appVm.ExportBatchSelectedApksAsync();
        Assert.Contains("com.example.one", fakeApps.ExportedPackages);

        // 3. FirmwareCenterViewModel dynamic super layout & .sha256 sidecar verification
        var fwFile = Path.Combine(_tempDir, "factory.zip");
        var fwBytes = "FACTORY-ZIP-V8"u8.ToArray();
        await File.WriteAllBytesAsync(fwFile, fwBytes);
        var sidecarFile = Path.Combine(_tempDir, "factory.zip.sha256");
        var expectedSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(fwBytes));
        await File.WriteAllTextAsync(sidecarFile, $"{expectedSha}  factory.zip\n");

        registry.ReplaceDevices([fbDev]);
        var batchDir = Path.Combine(_tempDir, "batch-rom");
        Directory.CreateDirectory(batchDir);
        await File.WriteAllBytesAsync(Path.Combine(batchDir, "boot.img"), [1, 2, 3, 4]);
        using var fwVm = new FirmwareCenterViewModel(
            new StubFirmwareService(),
            registry,
            workspace,
            picker with { NextFile = sidecarFile },
            dispatcher,
            fastbootBatchService: new FakeFastbootBatchService());
        fwVm.ImportArchivePath = fwFile;
        await fwVm.BrowseHashSidecarAsync();
        Assert.Equal(expectedSha, fwVm.ImportExpectedSha256);
        await fwVm.VerifyLocalChecksumAsync();
        Assert.Contains("VERIFIED", fwVm.FeedbackMessage, StringComparison.Ordinal);

        fwVm.InspectDynamicPartitions();
        Assert.True(fwVm.HasDynamicPartitions);
        Assert.Contains(fwVm.DynamicPartitions, p => p.PartitionName == "system_b" && p.IsLogical);

        var vbFile = Path.Combine(_tempDir, "vbmeta.img");
        var vb = new byte[256];
        System.Text.Encoding.ASCII.GetBytes("AVB0").CopyTo(vb, 0);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(vb.AsSpan(4, 4), 1);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(vb.AsSpan(28, 4), 1); // SHA256_RSA2048
        await File.WriteAllBytesAsync(vbFile, vb);
        fwVm.ImportArchivePath = vbFile;
        await fwVm.InspectLocalImageAvbAsync();
        Assert.True(fwVm.HasAvbInspection);
        Assert.Contains("SHA256RSA2048", fwVm.AvbInspectionSummary, StringComparison.Ordinal);

        await fwVm.BrowsePayloadBaseDirectoryAsync();
        Assert.Equal(_tempDir, fwVm.PayloadBaseImagesDirectory);
        fwVm.ClearPayloadBaseDirectory();
        Assert.Equal(string.Empty, fwVm.PayloadBaseImagesDirectory);

        fwVm.SetFirmwareMode("batch");
        Assert.True(fwVm.IsBatchProfileMode);
        Assert.False(fwVm.IsStandardFirmwareMode);
        fwVm.BatchDirectoryPath = batchDir;
        await fwVm.InspectBatchDirectoryCommand.ExecuteAsync(null);
        Assert.True(fwVm.HasLoadedBatchProfile);
        Assert.True(fwVm.CanExecuteBatchProfile);
        await fwVm.ExecuteBatchProfileCommand.ExecuteAsync(null);
        Assert.True(fwVm.HasBatchStepResults);
        Assert.Contains("Completed", fwVm.FeedbackMessage, StringComparison.Ordinal);

        // 4. RepairCenterViewModel Profiler, Deep-Link & UI Hierarchy v2
        registry.ReplaceDevices([adbDev]);
        var repairServiceRef = new FakeRepairServiceV8();
        using var repairVm = new RepairCenterViewModel(repairServiceRef, registry, workspace, picker, new FakeClipboard(), dispatcher);
        repairVm.SelectRightInspectorTab("dev");
        Assert.True(repairVm.IsDeveloperToolsTab);

        repairVm.ProfilePackageInput = "com.example.one";
        await repairVm.ProfileAppAsync();
        Assert.Contains("PSS", repairVm.AppProfileSummary, StringComparison.Ordinal);

        repairVm.DeepLinkUriInput = "myapp://home";
        await repairVm.LaunchDeepLinkAsync();
        Assert.Contains("Launched", repairVm.FeedbackMessage, StringComparison.Ordinal);

        await repairVm.DumpUiHierarchyAsync();
        Assert.True(repairVm.HasUiHierarchyNodes);
        repairVm.FilterClickableUiOnly = true;
        var clickableNode = Assert.Single(repairVm.UiHierarchyNodes);

        await repairVm.TapUiNodeAsync(clickableNode);
        Assert.Contains("Tapped", repairVm.FeedbackMessage, StringComparison.Ordinal);
        Assert.Equal((105, 45), ((FakeRepairServiceV8)repairServiceRef).LastTapCoord);
    }

    [AvaloniaFact]
    public async Task BackupAppManagerAndTransferQueue_ExerciseV85Features()
    {
        var adbDev = MakeAdbDevice("PIX9V85", "Pixel 9 Pro", "Google", 85, 30.0);
        var registry = new MultiDeviceRegistry([adbDev]);
        var workspace = new WorkspaceContext { IsAdvancedMode = true };
        var dispatcher = new ImmediateDispatcher();
        var picker = new FakePicker(_tempDir);

        // 1. Incremental diff backup trigger in BackupRestoreViewModel
        var spyBackup = new SpyBackupService();
        using var bkpVm = new BackupRestoreViewModel(spyBackup, registry, workspace, picker, new FakeOpener(), dispatcher);
        await bkpVm.RefreshBackupsAsync();
        Assert.NotNull(bkpVm.SelectedBackup);
        bkpVm.DestinationDirectory = _tempDir;
        bkpVm.CustomRemotePath = "/sdcard/Download";
        bkpVm.UseIncrementalBaseline = true;
        await bkpVm.StartBackupAsync();
        Assert.Equal("bkp-base", spyBackup.LastIncrementalBaseline);

        // 1b. Ciphertext-only verification badge & restore warning propagation
        await bkpVm.VerifySelectedBackupCommand.ExecuteAsync(null);
        Assert.Equal("Ciphertext Only", bkpVm.SelectedBackup.VerificationBadge);
        Assert.Contains("Ciphertext Verified Only", bkpVm.VerificationHeadline, StringComparison.Ordinal);

        await bkpVm.PreviewRestoreCommand.ExecuteAsync(null);
        await bkpVm.ExecuteRestoreCommand.ExecuteAsync(null);
        Assert.Single(bkpVm.VerificationIssues, w => w.Contains("Size-only verified", StringComparison.Ordinal));
        Assert.Contains("warning(s)", bkpVm.FeedbackMessage, StringComparison.Ordinal);

        // 2. AppManagerViewModel batch Audit & Enable
        var spyApps = new SpyAppManagerService(_tempDir);
        using var appVm = new AppManagerViewModel(
            spyApps,
            registry,
            workspace,
            picker,
            dispatcher,
            localApkInspector: new StubLocalApkInspector(),
            oemCatalogService: new StubOemCatalogService(),
            confirmationService: new ApproveConfirmation());
        appVm.SelectedScope = PackageListScope.All;
        await appVm.RefreshPackagesAsync();
        foreach (var pkg in appVm.VisiblePackages) pkg.IsSelectedForBatch = true;
        await appVm.AuditBatchSelectedCommand.ExecuteAsync(null);
        Assert.True(appVm.HasBatchAuditSummary);
        Assert.NotEmpty(appVm.BatchAuditFindings);

        await appVm.EnableBatchSelectedCommand.ExecuteAsync(null);
        Assert.Contains("com.example.disabled", spyApps.EnabledPackages);

        // 3. TransferQueueViewModel throughput (MB/s), ETA & Pause/Resume
        var t0 = new DateTimeOffset(2027, 1, 2, 8, 0, 0, TimeSpan.Zero);
        var jobId = Guid.NewGuid();
        var fakeQueue = new FakeTransferQueueService(new TransferJob
        {
            Id = jobId,
            DeviceSerial = "PIX9V85",
            Direction = TransferDirection.Download,
            SourcePath = "/sdcard/large.bin",
            DestinationPath = Path.Combine(_tempDir, "large.bin"),
            TotalBytes = 20_971_520L, // 20 MiB
            TransferredBytes = 0,
            State = TransferJobState.Running,
            CreatedAt = t0,
            UpdatedAt = t0,
        });

        using var tqVm = new TransferQueueViewModel(fakeQueue, registry, workspace, dispatcher);
        var item = Assert.Single(tqVm.VisibleJobs);
        item.ApplyUpdate(item.Job with { TransferredBytes = 0, UpdatedAt = t0 }, "Pixel 9 Pro", t0);
        item.ApplyUpdate(item.Job with { TransferredBytes = 4_194_304L, UpdatedAt = t0.AddSeconds(1) }, "Pixel 9 Pro", t0.AddSeconds(1));
        Assert.Equal("4.0 MB/s", item.SpeedDisplay);
        Assert.Equal("ETA 4s", item.EtaDisplay);

        await tqVm.PauseAllCommand.ExecuteAsync(null);
        Assert.True(tqVm.HasPausedJobs);
        Assert.Equal(TransferJobState.Paused, Assert.Single(tqVm.VisibleJobs).State);

        await tqVm.ResumeAllCommand.ExecuteAsync(null);
        Assert.Equal(TransferJobState.Queued, Assert.Single(tqVm.VisibleJobs).State);
    }

    private static AndroidDevice MakeAdbDevice(string serial, string model, string mfg, int battPct, double tempC) => new()
    {
        Serial = serial,
        Engine = DeviceEngine.Adb,
        Status = DeviceStatus.Online,
        Mode = DeviceMode.System,
        ConnectionType = ConnectionType.Usb,
        Info = new DeviceInfo
        {
            Manufacturer = mfg,
            Model = model,
            AndroidVersion = "15",
            SdkLevel = 35,
            Battery = new BatteryInfo { Level = battPct, Scale = 100, Status = BatteryChargingStatus.Charging, TemperatureCelsius = tempC },
            Storage = new StorageInfo { MountPoint = "/data", TotalBytes = 128L * 1024 * 1024 * 1024, UsedBytes = 64L * 1024 * 1024 * 1024, AvailableBytes = 64L * 1024 * 1024 * 1024 },
        },
    };

    private sealed class ImmediateDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;
        public void Post(Action action) => action();
    }

    private sealed class MultiDeviceRegistry(IReadOnlyList<AndroidDevice> initial) : IDeviceRegistry
    {
        private List<AndroidDevice> _devices = [.. initial];
        private AndroidDevice? _selected = initial.FirstOrDefault();
        public IReadOnlyList<AndroidDevice> Devices => _devices;
        public AndroidDevice? SelectedDevice => _selected;
        public ConnectionState ConnectionState => new()
        {
            AdbTool = new ToolInfo { Kind = ToolKind.Adb, Status = ToolStatus.Available, Path = "adb", Version = "37.0" },
            TotalConnectedDevices = _devices.Count,
            AuthorizedDevices = _devices.Count(d => d.Status == DeviceStatus.Online),
        };
        public IReadOnlyList<DeviceSession> Sessions => [];
        public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices => [];
        public event EventHandler? StateChanged;
        public void SelectDevice(string? serial)
        {
            _selected = _devices.FirstOrDefault(d => d.Serial == serial);
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
        public void ReplaceDevices(IReadOnlyList<AndroidDevice> next)
        {
            _devices = [.. next];
            _selected = _devices.FirstOrDefault();
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AndroidDevice>>.Success(_devices));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
    }

    private sealed class NoOpOperationEngine : IOperationEngine
    {
        public IReadOnlyList<OperationRecord> Operations => [];
        public int PersistenceFailureCount => 0;
        public OperationPersistenceFailure? LastPersistenceFailure => null;
        public event EventHandler<OperationRecord>? OperationUpdated { add { } remove { } }
        public event EventHandler? HistoryCleared { add { } remove { } }
        public event EventHandler<OperationPersistenceFailure>? PersistenceFailed { add { } remove { } }
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<(OperationRecord Record, Result Outcome)> RunAsync(OperationDefinition definition, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<T> Outcome)> RunAsync<T>(OperationDefinition<T> definition, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public bool CancelOperation(Guid operationId) => false;
        public Task ClearHistoryAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubDiagnosticsService : IDiagnosticsService
    {
        public IReadOnlyList<DeviceDiagnostic> Evaluate(ConnectionState state, IReadOnlyList<AndroidDevice> devices, bool maskSerialNumbers = true) => [];
    }

    private sealed class StubMaintenanceService : IDeviceMaintenanceService
    {
        private static OperationRecord OkOp(string n) => new() { Id = Guid.NewGuid(), Name = n, Category = OperationCategory.Maintenance, Risk = RiskLevel.Low, State = OperationState.Completed, CreatedAt = DateTimeOffset.UtcNow };
        public Task<(OperationRecord Record, Result<IReadOnlyList<AndroidDevice>> Outcome)> ScanDevicesAsync(CancellationToken cancellationToken = default) => Task.FromResult((OkOp("Scan"), Result<IReadOnlyList<AndroidDevice>>.Success([])));
        public Task<(OperationRecord Record, Result<IReadOnlyList<ToolInfo>> Outcome)> RedetectToolsAsync(CancellationToken cancellationToken = default) => Task.FromResult((OkOp("Tools"), Result<IReadOnlyList<ToolInfo>>.Success([])));
        public Task<(OperationRecord Record, Result Outcome)> StartAdbServerAsync(CancellationToken cancellationToken = default) => Task.FromResult((OkOp("Start"), Result.Success()));
        public Task<(OperationRecord Record, Result Outcome)> RestartAdbServerAsync(CancellationToken cancellationToken = default) => Task.FromResult((OkOp("Restart"), Result.Success()));
        public Task<(OperationRecord Record, Result Outcome)> RebootDeviceAsync(string serial, RebootMode mode, CancellationToken cancellationToken = default) => Task.FromResult((OkOp("Reboot"), Result.Success()));
        public Task<(OperationRecord Record, Result<IReadOnlyList<MdnsWirelessService>> Outcome)> DiscoverWirelessServicesAsync(CancellationToken cancellationToken = default) => Task.FromResult((OkOp("mDNS"), Result<IReadOnlyList<MdnsWirelessService>>.Success([])));
        public Task<(OperationRecord Record, Result<string> Outcome)> PairWirelessDeviceAsync(string endpointText, string pairingCodeText, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<string> Outcome)> ConnectWirelessDeviceAsync(string endpointText, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<string> Outcome)> DisconnectWirelessDeviceAsync(string endpointText, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class StubCompanionSessionService : ICompanionSessionService
    {
        public Task<Result<ICompanionSession>> OpenVerifiedSessionAsync(string serial, CompanionHelperProfile? profileOverride = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<ICompanionSession>.Success(new StubCompanionSession(DeviceSerial.Create(serial))));
    }

    private sealed class StubCompanionSession(DeviceSerial serial) : ICompanionSession
    {
        public DeviceSerial DeviceSerial => serial;
        public int LocalForwardPort => 27183;
        public Task<Result<long>> PingAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<long>.Success(1));
        public Task<Result<CompanionCapabilities>> GetCapabilitiesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<CompanionDeviceTelemetry>> GetTelemetryAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<CompanionDeviceTelemetry>.Success(new CompanionDeviceTelemetry(90, 29.5, 4200, "Charging", "USB", 0, "Nominal", 64L * 1024 * 1024 * 1024, 128L * 1024 * 1024 * 1024, true, true, 1735516800000)));
        public Task<Result<IReadOnlyList<PimContactEntry>>> ExportContactsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<PimCallLogEntry>>> ExportCallLogsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<PimSmsEntry>>> ExportSmsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<CompanionBackupRoot>>> GetBackupRootsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<long>> StreamBackupFileAsync(string remotePath, Stream destination, IProgress<long>? bytesProgress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeCleanMirrorService : ICleanMirrorService
    {
        public string? LastStartedSerial { get; private set; }
        public CleanMirrorStartOptions? LastStartOptions { get; private set; }
        public int StopCalls { get; private set; }
        public Result? NextStartResult { get; set; }
        public bool IsActive { get; private set; }
        public string? ActiveDeviceSerial { get; private set; }
        public MirrorAudioStatus AudioStatus { get; } = new(MirrorAudioState.Disabled, false, false, 1.0f, "Audio idle");
        public bool IsAudioMuted { get; private set; }
        public float AudioVolume { get; private set; } = 1.0f;
        public bool IsRecording { get; private set; }
        public string? ActiveRecordingPath { get; private set; }
        public event EventHandler<CleanMirrorFrameEventArgs>? FrameReceived;
        public event EventHandler<string>? SessionEnded;
        public event EventHandler<MirrorAudioStatus>? AudioStatusChanged { add { } remove { } }
        public event EventHandler<MirrorRecordingStatus>? RecordingStatusChanged { add { } remove { } }
        public void RaiseFrame(string serial, int width, int height, long sequence)
        {
            var px = new byte[width * height * 4];
            FrameReceived?.Invoke(this, new CleanMirrorFrameEventArgs(serial, new DecodedVideoFrame(width, height, width * 4, px), sequence));
        }
        public void RaiseSessionEnded(string reason)
        {
            IsActive = false;
            ActiveDeviceSerial = null;
            SessionEnded?.Invoke(this, reason);
        }
        public FfmpegStatusInfo GetFfmpegStatus() => new(true, "ffmpeg", "Test FFmpeg");
        public Task<Result<FfmpegStatusInfo>> InstallFfmpegAsync(bool lgplLicenseAccepted, FfmpegReleaseDescriptor release, IProgress<string>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<FfmpegStatusInfo>.Success(GetFfmpegStatus()));
        public Task<Result> StartAsync(string serial, CleanMirrorStartOptions? options = null, CompanionHelperProfile? profileOverride = null, CancellationToken cancellationToken = default)
        {
            if (NextStartResult is { IsSuccess: false } failure)
            {
                NextStartResult = null;
                return Task.FromResult(failure);
            }

            LastStartedSerial = serial;
            LastStartOptions = options;
            ActiveDeviceSerial = serial;
            IsActive = true;
            return Task.FromResult(Result.Success());
        }
        public Task StopAsync()
        {
            StopCalls++;
            IsActive = false;
            ActiveDeviceSerial = null;
            return Task.CompletedTask;
        }
        public Task<Result> SendControlAsync(MirrorControlMessage message, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
        public void SetAudioMuted(bool muted) => IsAudioMuted = muted;
        public void SetAudioVolume(float volume) => AudioVolume = volume;
        public Task<Result<string>> StartRecordingAsync(string outputFilePath, CancellationToken cancellationToken = default) => Task.FromResult(Result<string>.Success(outputFilePath));
        public Task<Result<MirrorRecordingResult>> StopRecordingAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<MirrorRecordingResult>.Success(new MirrorRecordingResult(string.Empty, 0, 0)));
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class SpyBackupService : IBackupService
    {
        public string? LastEncryptionPassword { get; private set; }
        public string? LastIncrementalBaseline { get; private set; }
        public IReadOnlyList<BackupSourceTarget> DefaultPresets => [new("dl", "Downloads", "/sdcard/Download", BackupPresetCategory.Downloads, "Downloads")];
        public Task<Result<IReadOnlyList<BackupRecord>>> ListBackupsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<BackupRecord>>.Success([new BackupRecord("bkp-base", "PIX9V85", "Pixel 9 Pro", "15", Path.GetTempPath(), 1, 1, 1024, new string('a', 64), DateTimeOffset.UtcNow)]));
        public Task<Result<BackupRecord>> CreateBackupAsync(string serial, string destinationRootDirectory, IReadOnlyList<string> remoteSourcePaths, IProgress<BackupProgressInfo>? progress = null, CancellationToken cancellationToken = default) =>
            CreateBackupAsync(serial, destinationRootDirectory, remoteSourcePaths, null, progress, cancellationToken);
        public Task<Result<BackupRecord>> CreateBackupAsync(string serial, string destinationRootDirectory, IReadOnlyList<string> remoteSourcePaths, string? encryptionPassword, IProgress<BackupProgressInfo>? progress = null, CancellationToken cancellationToken = default)
        {
            LastEncryptionPassword = encryptionPassword;
            return Task.FromResult(Result<BackupRecord>.Success(new BackupRecord("bkp-v8", serial, "Pixel 9", "15", destinationRootDirectory, 1, 1, 512, new string('f', 64), DateTimeOffset.UtcNow)));
        }
        public Task<Result<BackupRecord>> CreateIncrementalBackupAsync(string serial, string destinationRootDirectory, IReadOnlyList<string> remoteSourcePaths, string baseBackupIdOrPath, string? encryptionPassword = null, IProgress<BackupProgressInfo>? progress = null, CancellationToken cancellationToken = default)
        {
            LastIncrementalBaseline = baseBackupIdOrPath;
            return Task.FromResult(Result<BackupRecord>.Success(new BackupRecord("bkp-v85-inc", serial, "Pixel 9", "15", destinationRootDirectory, 1, 1, 512, new string('e', 64), DateTimeOffset.UtcNow)));
        }
        public Task<Result<BackupVerificationResult>> VerifyBackupAsync(string backupIdOrPath, IProgress<BackupProgressInfo>? progress = null, CancellationToken cancellationToken = default) =>
            VerifyBackupAsync(backupIdOrPath, null, progress, cancellationToken);
        public Task<Result<BackupVerificationResult>> VerifyBackupAsync(string backupIdOrPath, string? decryptionPassword, IProgress<BackupProgressInfo>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<BackupVerificationResult>.Success(new BackupVerificationResult(backupIdOrPath, Path.GetTempPath(), true, false, true, true, 1, 0, 0, 0, [], CiphertextVerifiedOnly: string.IsNullOrEmpty(decryptionPassword))));
        public Task<Result<BackupRestorePreview>> PreviewRestoreAsync(string serial, string backupId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<BackupRestorePreview>.Success(new BackupRestorePreview(backupId, serial, [new BackupRestorePreviewItem("sdcard/large.bin", "/sdcard/large.bin", 64_000_000, new string('a', 64), false, null)], 0, 1, 64_000_000)));
        public Task<Result<BackupRestoreSummary>> RestoreBackupAsync(string serial, string backupId, IReadOnlyList<string> selectedRelativePaths, BackupRestoreConflictMode conflictMode, IProgress<BackupProgressInfo>? progress = null, CancellationToken cancellationToken = default) =>
            RestoreBackupAsync(serial, backupId, selectedRelativePaths, conflictMode, null, progress, cancellationToken);
        public Task<Result<BackupRestoreSummary>> RestoreBackupAsync(string serial, string backupId, IReadOnlyList<string> selectedRelativePaths, BackupRestoreConflictMode conflictMode, string? decryptionPassword, IProgress<BackupProgressInfo>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<BackupRestoreSummary>.Success(new BackupRestoreSummary(backupId, serial, 1, 0, 0, 64_000_000, ["Size-only verified (> 32 MiB): sdcard/large.bin"], HashVerifiedFiles: 0, SizeOnlyVerifiedFiles: 1)));
        public Task<Result<BackupRecord>> ImportExistingBackupAsync(string backupFolderPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result> DeleteBackupAsync(string backupId, bool deleteFilesOnDisk, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class SpyAppManagerService(string outDir) : IAppManagerService
    {
        public List<string> ExportedPackages { get; } = [];
        public List<string> EnabledPackages { get; } = [];
        private static OperationRecord OkOp(string n) => new() { Id = Guid.NewGuid(), Name = n, Category = OperationCategory.Applications, Risk = RiskLevel.Low, State = OperationState.Completed, CreatedAt = DateTimeOffset.UtcNow };
        public Task<Result<IReadOnlyList<AndroidPackageSummary>>> ListPackagesAsync(string serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AndroidPackageSummary>>.Success([
                new AndroidPackageSummary { PackageName = AndroidPackageName.Create("com.example.one"), IsSystemApp = false, IsDisabled = false, InstallerPackage = "com.android.vending" },
                new AndroidPackageSummary { PackageName = AndroidPackageName.Create("com.example.disabled"), IsSystemApp = false, IsDisabled = true, InstallerPackage = "com.android.vending" },
            ]));
        public Task<Result<AndroidPackageDetails>> GetPackageDetailsAsync(string serial, AndroidPackageName packageName, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AndroidPackageDetails>.Success(new AndroidPackageDetails { PackageName = packageName, VersionName = "1.0", VersionCode = 1, TargetSdk = 22, InstallerPackage = null }));
        public Task<(OperationRecord Record, Result<string> Outcome)> InstallApksAsync(string serial, IReadOnlyList<string> localApkPaths, ApkInstallOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result Outcome)> UninstallPackageAsync(string serial, AndroidPackageSummary package, bool keepData = false, bool allowSystemUserUninstall = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result Outcome)> SetPackageEnabledAsync(string serial, AndroidPackageSummary package, bool enabled, bool allowSystemModification = false, CancellationToken cancellationToken = default)
        {
            if (enabled) EnabledPackages.Add(package.PackageName.Value);
            return Task.FromResult((OkOp("Enable"), Result.Success()));
        }
        public Task<(OperationRecord Record, Result Outcome)> ForceStopPackageAsync(string serial, AndroidPackageName packageName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<string> Outcome)> ExportApkAsync(string serial, AndroidPackageSummary package, string hostDestinationDirectory, CancellationToken cancellationToken = default)
        {
            ExportedPackages.Add(package.PackageName.Value);
            return Task.FromResult((OkOp("Export"), Result<string>.Success(Path.Combine(outDir, package.PackageName.Value + ".apk"))));
        }
    }

    private sealed class StubOemCatalogService : IOemCatalogService
    {
        public OemPackageCatalogEntry? TryGetEntry(string? packageName) => null;
        public IReadOnlyList<OemPackageCatalogEntry> GetAllEntries() => [];
        public IReadOnlyList<OemPackageCatalogEntry> GetEntriesForManufacturer(string? manufacturer) => [];
        public bool IsProtectedCriticalPackage(string? packageName) => false;
    }

    private sealed class StubLocalApkInspector : ILocalApkInspector
    {
        public Task<Result<LocalApkInspection>> InspectAsync(IReadOnlyList<string> sourcePaths, string? targetDeviceAbi = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class StubFirmwareService : IFirmwareCenterService
    {
        public Task<Result<IReadOnlyList<FirmwarePackageRecord>>> ListPackagesAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<FirmwarePackageRecord>>.Success([]));
        public Task<Result<IReadOnlyList<FirmwareHistoryEntry>>> GetHistoryAsync(string? packageId = null, CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<FirmwareHistoryEntry>>.Success([]));
        public Task<Result<(FirmwarePackageRecord Record, FirmwareArchiveInspection Inspection)>> ImportPackageAsync(FirmwareImportRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<FirmwareArchiveInspection>> InspectAndVerifyPackageAsync(string packageId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<FirmwareCompatibilityReport>> ValidateCompatibilityAsync(string serial, string packageId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<string>> FlashVerifiedPackageAsync(string serial, string packageId, bool isAdvancedMode, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result> DeletePackageAsync(string packageId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FakeRepairServiceV8 : IRepairCenterService
    {
        public (int X, int Y)? LastTapCoord { get; private set; }
        public IReadOnlyList<MaintenanceWorkflowDescriptor> MaintenanceWorkflows => [];
        public Task<Result<DeviceHealthReport>> RunHealthReportAsync(string serial, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<DeviceHealthReport>>> GetReportHistoryAsync(int limit = 25, CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<DeviceHealthReport>>.Success([]));
        public Task<Result<LogcatCaptureResult>> CaptureLogcatAsync(string serial, LogcatBuffer buffer, int maxLines, bool applyPrivacyRedaction = true, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<string>> ExecuteMaintenanceWorkflowAsync(string? serial, MaintenanceWorkflowKind kind, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<string>> ExportDiagnosticsBundleAsync(DeviceHealthReport? report, LogcatCaptureResult? logcat, string destinationFolder, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<AppRuntimeProfile>> ProfileAppAsync(string serial, string packageName, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AppRuntimeProfile>.Success(new AppRuntimeProfile(packageName, 24576, 8192, 6144, 90, 1, "5% app", null, "TOTAL PSS: 24576", DateTimeOffset.UtcNow, $"{packageName}: 24.0 MB PSS")));
        public Task<Result<UiHierarchyDumpResult>> DumpUiHierarchyAsync(string serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<UiHierarchyDumpResult>.Success(new UiHierarchyDumpResult(serial, 2, 1, [
                new UiHierarchyNode(0, "FrameLayout", null, null, null, "[0,0][1080,2400]", false, true),
                new UiHierarchyNode(1, "Button", "com.example.one:id/go", "Go", null, "[10,10][200,80]", true, true),
            ], "<hierarchy/>", DateTimeOffset.UtcNow, "Captured 2 UI node(s)")));
        public Task<Result<string>> LaunchDeepLinkAsync(string serial, string rawUri, string? targetPackage = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<string>.Success($"Starting: Intent {{ act=android.intent.action.VIEW dat={rawUri} }}"));
        public Task<Result<string>> TapUiCoordinateAsync(string serial, int x, int y, CancellationToken cancellationToken = default)
        {
            LastTapCoord = (x, y);
            return Task.FromResult(Result<string>.Success($"Tapped ({x}, {y})."));
        }
        public Task<Result<string>> TapUiNodeAsync(string serial, UiHierarchyNode node, CancellationToken cancellationToken = default)
        {
            if (AppProfilerAndUiParser.TryParseBoundsCenter(node.Bounds, out var cx, out var cy, out _, out _))
            {
                return TapUiCoordinateAsync(serial, cx, cy, cancellationToken);
            }
            return Task.FromResult(Result<string>.Failure(ErrorCode.ValidationFailed, "Invalid bounds"));
        }
    }

    private sealed record FakePicker(string Folder) : IHostFilePicker
    {
        public string? NextFile { get; init; }
        public Task<string?> PickDestinationFolderAsync(string title, CancellationToken cancellationToken = default) => Task.FromResult<string?>(Folder);
        public Task<IReadOnlyList<string>> PickFilesForUploadAsync(string title, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<string?> PickFileForUploadAsync(string title, CancellationToken cancellationToken = default) => Task.FromResult(NextFile);
        public Task<string?> PickSaveFileAsync(string title, string suggestedFileName, string defaultExtension, string filterLabel, CancellationToken cancellationToken = default) => Task.FromResult<string?>(Path.Combine(Folder, suggestedFileName));
    }

    private sealed class FakeOpener : IHostFileOpener
    {
        public Task<Result> OpenFileAsync(string localFilePath, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
    }

    private sealed class FakeMultiMirrorService : IMultiDeviceMirrorService
    {
        private readonly HashSet<string> _active = new(StringComparer.Ordinal);
        public List<MirrorControlMessage> BroadcastControls { get; } = [];
        public List<(IReadOnlyCollection<string> Serials, MirrorTouchAction Action, double Nx, double Ny)> BroadcastTouches { get; } = [];
        public IReadOnlyCollection<string> ActiveSerials => _active.ToList();
        public bool IsTileActive(string serial) => _active.Contains(serial);
        public MultiDeviceTileState? GetTileState(string serial) => null;
        public event EventHandler<CleanMirrorFrameEventArgs>? TileFrameReceived;
        public event EventHandler<MultiDeviceTileStatusChangedEventArgs>? TileStateChanged { add { } remove { } }
        public void RaiseFrame(string serial, int width, int height, long sequence, byte fill = 0x7F)
        {
            var pixels = new byte[width * height * 4];
            Array.Fill(pixels, fill);
            TileFrameReceived?.Invoke(this, new CleanMirrorFrameEventArgs(
                serial,
                new DecodedVideoFrame(width, height, width * 4, pixels),
                sequence));
        }
        public Task<Result> StartTileAsync(string serial, CleanMirrorStartOptions? options = null, CancellationToken cancellationToken = default)
        {
            _active.Add(serial);
            return Task.FromResult(Result.Success());
        }
        public Task StopTileAsync(string serial) { _active.Remove(serial); return Task.CompletedTask; }
        public Task StopAllAsync() { _active.Clear(); return Task.CompletedTask; }
        public Task<Result<MultiDeviceBroadcastResult>> BroadcastControlAsync(IReadOnlyCollection<string> targetSerials, MirrorControlMessage message, CancellationToken cancellationToken = default)
        {
            BroadcastControls.Add(message);
            return Task.FromResult(Result<MultiDeviceBroadcastResult>.Success(new MultiDeviceBroadcastResult(targetSerials.Count, targetSerials.Count, [])));
        }
        public Task<Result<MultiDeviceBroadcastResult>> BroadcastNormalizedTouchAsync(IReadOnlyCollection<string> targetSerials, MirrorTouchAction action, double normalizedX, double normalizedY, ushort buttons = 0, long pointerId = 0, CancellationToken cancellationToken = default)
        {
            BroadcastTouches.Add((targetSerials, action, normalizedX, normalizedY));
            return Task.FromResult(Result<MultiDeviceBroadcastResult>.Success(new MultiDeviceBroadcastResult(targetSerials.Count, targetSerials.Count, [])));
        }
        public Task<Result<MultiDeviceBroadcastResult>> BroadcastNormalizedScrollAsync(IReadOnlyCollection<string> targetSerials, double normalizedX, double normalizedY, double wheelDeltaY, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<MultiDeviceBroadcastResult>.Success(new MultiDeviceBroadcastResult(targetSerials.Count, targetSerials.Count, [])));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public void Dispose() { }
    }

    private sealed class FakeFastbootBatchService : IFastbootBatchService
    {
        public Task<Result<FastbootBatchProfile>> InspectDirectoryAsync(string directoryPath, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<FastbootBatchProfile>.Success(new FastbootBatchProfile(
                "tokay-batch",
                directoryPath,
                null,
                "tokay",
                null,
                "tokay-v84",
                [new FastbootBatchStep(1, "step-1", FastbootBatchStepKind.FlashPartition, "boot", "boot.img", Path.Combine(directoryPath, "boot.img"), new string('a', 64), true, true, "OK")],
                [],
                DateTimeOffset.UtcNow)));
        public string SerializeProfileJson(FastbootBatchProfile profile) => "{}";
        public Result<FastbootBatchProfile> DeserializeProfileJson(string json) => throw new NotSupportedException();
        public Task<Result<FastbootBatchExecutionReport>> ExecuteBatchAsync(string serial, FastbootBatchProfile profile, bool isAdvancedMode, IProgress<string>? statusProgress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<FastbootBatchExecutionReport>.Success(new FastbootBatchExecutionReport(
                profile.Name,
                serial,
                true,
                1,
                1,
                [new FastbootBatchStepResult(1, FastbootBatchStepKind.FlashPartition, "flash boot", true, "OK", TimeSpan.FromMilliseconds(15))],
                $"Completed 1/1 batch step(s) for '{profile.Name}'.",
                DateTimeOffset.UtcNow)));
    }

    private sealed class FakeClipboard : IClipboardService
    {
        public Task<bool> SetTextAsync(string text, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private sealed class ApproveConfirmation : IConfirmationService
    {
        public Task<bool> ConfirmAsync(ConfirmationRequest request, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private sealed class FakeTransferQueueService(TransferJob initial) : ITransferQueueService
    {
        private readonly List<TransferJob> _jobs = [initial];
        public IReadOnlyList<TransferJob> Jobs => _jobs;
        public event EventHandler<TransferJob>? JobUpdated;
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void StartQueuedJobs() { }
        public Task<Result<TransferJob>> EnqueueDownloadAsync(string serial, RemotePath remoteSource, string hostDestinationDirectory, string? hostFileNameOverride = null, TransferConflictPolicy conflictPolicy = TransferConflictPolicy.Skip, string? expectedSha256 = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<TransferJob>> EnqueueUploadAsync(string serial, string hostSourceFile, RemotePath remoteDestinationDirectory, string? remoteFileNameOverride = null, TransferConflictPolicy conflictPolicy = TransferConflictPolicy.Skip, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> CancelJobAsync(Guid jobId, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<bool> PauseJobAsync(Guid jobId, CancellationToken cancellationToken = default)
        {
            var idx = _jobs.FindIndex(j => j.Id == jobId);
            if (idx < 0) return Task.FromResult(false);
            _jobs[idx] = _jobs[idx] with { State = TransferJobState.Paused };
            JobUpdated?.Invoke(this, _jobs[idx]);
            return Task.FromResult(true);
        }
        public Task<Result<TransferJob>> ResumeJobAsync(Guid jobId, CancellationToken cancellationToken = default)
        {
            var idx = _jobs.FindIndex(j => j.Id == jobId);
            if (idx < 0) return Task.FromResult(Result<TransferJob>.Failure(ErrorCode.ValidationFailed, "Missing"));
            _jobs[idx] = _jobs[idx] with { State = TransferJobState.Queued };
            JobUpdated?.Invoke(this, _jobs[idx]);
            return Task.FromResult(Result<TransferJob>.Success(_jobs[idx]));
        }
        public async Task<int> PauseAllAsync(CancellationToken cancellationToken = default) => await PauseJobAsync(_jobs[0].Id, cancellationToken) ? 1 : 0;
        public async Task<int> ResumeAllAsync(CancellationToken cancellationToken = default) => (await ResumeJobAsync(_jobs[0].Id, cancellationToken)).IsSuccess ? 1 : 0;
        public Task<Result<TransferJob>> RetryJobAsync(Guid jobId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<int> ClearTerminalJobsAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<TransferJob?> WaitForJobAsync(Guid jobId, CancellationToken cancellationToken = default) => Task.FromResult<TransferJob?>(_jobs[0]);
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [AvaloniaFact]
    public async Task DeviceManagerView_GridTileRepaintsAfterFrame1AndRightClickDoesNotLeakTouchDown()
    {
        var dev1 = MakeAdbDevice("GRID01", "Pixel Grid 1", "Google", 88, 29.0);
        var dev2 = MakeAdbDevice("GRID02", "Pixel Grid 2", "Google", 77, 30.0);
        var registry = new MultiDeviceRegistry([dev1, dev2]);
        var workspace = new WorkspaceContext { IsAdvancedMode = true };
        var dispatcher = new ImmediateDispatcher();
        var multiMirrorSvc = new FakeMultiMirrorService();

        using var vm = new DeviceManagerViewModel(
            registry,
            new StubMaintenanceService(),
            workspace,
            dispatcher,
            multiDeviceMirrorService: multiMirrorSvc);
        vm.IsMultiMirrorGridExpanded = true;

        var view = new DeviceManagerView { DataContext = vm };
        var window = new Window
        {
            Width = 1200,
            Height = 900,
            Content = view,
        };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        try
        {
            await vm.StartAllMirrorGridCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();

            var tile0 = vm.MirrorGridTiles[0];
            var tile1 = vm.MirrorGridTiles[1];
            Assert.Equal(2, view.GridTileFrameSubscriptionCount);
            Assert.True(tile0.HasFrameRenderedSubscribers);
            Assert.True(tile1.HasFrameRenderedSubscribers);

            // Frame #1 creates bitmap; Frame #2 at identical resolution reuses WriteableBitmap and must notify attached Image
            var renderedCount = 0;
            EventHandler countHandler = (_, _) => renderedCount++;
            tile0.FrameRendered += countHandler;
            multiMirrorSvc.RaiseFrame("GRID01", 8, 8, 1, fill: 0x11);
            var firstBitmap = tile0.Bitmap;
            Assert.NotNull(firstBitmap);

            multiMirrorSvc.RaiseFrame("GRID01", 8, 8, 2, fill: 0x22);
            Assert.Same(firstBitmap, tile0.Bitmap);
            Assert.Equal(2, renderedCount);
            Assert.Contains("#2", tile0.TelemetryText, StringComparison.Ordinal);
            tile0.FrameRendered -= countHandler;

            var gridImages = view.GetVisualDescendants()
                .OfType<Image>()
                .Where(i => i.Tag is MirrorGridTileViewModel)
                .ToList();
            Assert.Equal(2, gridImages.Count);
            var firstGridImage = Assert.Single(gridImages, i => ReferenceEquals(i.Tag, tile0));
            firstGridImage.BringIntoView();
            Dispatcher.UIThread.RunJobs();

            var centerInWindow = firstGridImage.TranslatePoint(
                new Point(firstGridImage.Bounds.Width / 2, firstGridImage.Bounds.Height / 2),
                window);
            Assert.True(centerInWindow.HasValue);

            // Right-click emits Android Back hardware key ("4") with zero unmatched TouchDown events
            window.MouseDown(centerInWindow.Value, MouseButton.Right);
            window.MouseUp(centerInWindow.Value, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();

            Assert.Empty(multiMirrorSvc.BroadcastTouches);
            Assert.Equal(2, multiMirrorSvc.BroadcastControls.Count);
            var backDown = Assert.IsType<MirrorKeyControlMessage>(multiMirrorSvc.BroadcastControls[0]);
            var backUp = Assert.IsType<MirrorKeyControlMessage>(multiMirrorSvc.BroadcastControls[1]);
            Assert.Equal(MirrorKeyAction.Down, backDown.Action);
            Assert.Equal(4, backDown.AndroidKeyCode);
            Assert.Equal(MirrorKeyAction.Up, backUp.Action);
            Assert.Equal(4, backUp.AndroidKeyCode);

            // Left-click emits balanced Down then Up
            window.MouseDown(centerInWindow.Value, MouseButton.Left);
            window.MouseUp(centerInWindow.Value, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(2, multiMirrorSvc.BroadcastTouches.Count);
            Assert.Equal(MirrorTouchAction.Down, multiMirrorSvc.BroadcastTouches[0].Action);
            Assert.Equal(MirrorTouchAction.Up, multiMirrorSvc.BroadcastTouches[1].Action);

            // Detaching the view must remove all FrameRendered subscriptions with no leaks
            window.Content = null;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, view.GridTileFrameSubscriptionCount);
            Assert.False(tile0.HasFrameRenderedSubscribers);
            Assert.False(tile1.HasFrameRenderedSubscribers);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task DeviceManagerView_SingleMirrorIgnoresStaleFrames_SyncsPopoutAndClearsTelemetryOnRestartFailure()
    {
        var dev1 = MakeAdbDevice("SING01", "Pixel Single", "Google", 88, 29.0);
        var registry = new MultiDeviceRegistry([dev1]);
        var workspace = new WorkspaceContext { IsAdvancedMode = true };
        var dispatcher = new ImmediateDispatcher();
        var cleanMirrorSvc = new FakeCleanMirrorService();

        using var vm = new DeviceManagerViewModel(
            registry,
            new StubMaintenanceService(),
            workspace,
            dispatcher,
            cleanMirrorService: cleanMirrorSvc);

        var view = new DeviceManagerView { DataContext = vm };
        var window = new Window { Width = 1200, Height = 900, Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        try
        {
            await vm.StartEmbeddedMirrorAsync();
            Assert.True(vm.IsEmbeddedMirrorActive);

            // Frame from another/stale serial is ignored cleanly
            cleanMirrorSvc.RaiseFrame("OTHER_SERIAL", 16, 16, 99);
            Assert.Null(vm.EmbeddedMirrorBitmap);

            // Frame from active serial updates bitmap and telemetry
            cleanMirrorSvc.RaiseFrame("SING01", 16, 16, 1);
            Assert.NotNull(vm.EmbeddedMirrorBitmap);
            Assert.True(vm.HasEmbeddedMirrorTelemetry);
            Assert.Contains("16×16", vm.EmbeddedMirrorTelemetryText, StringComparison.Ordinal);

            // Verify MirrorPopoutWindow exposes volume slider & text input controls
            var standalonePopout = new MirrorPopoutWindow { DataContext = vm };
            standalonePopout.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                Assert.True(vm.IsEmbeddedMirrorPoppedOut);
                var slider = standalonePopout.FindControl<Slider>("PopoutAudioVolumeSlider");
                Assert.NotNull(slider);
                Assert.True(standalonePopout.GetVisualDescendants().OfType<Button>().Any());
                Assert.NotEmpty(standalonePopout.GetVisualDescendants().OfType<TextBox>());
            }
            finally
            {
                standalonePopout.Close();
                Dispatcher.UIThread.RunJobs();
            }

            Assert.False(vm.IsEmbeddedMirrorPoppedOut);

            // Request popout via view command, then simulate unexpected session end -> auto-closes view's popout
            vm.RequestEmbeddedMirrorPopoutCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.IsEmbeddedMirrorPoppedOut);
            cleanMirrorSvc.RaiseSessionEnded("USB disconnected.");
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.IsEmbeddedMirrorActive);
            Assert.False(vm.IsEmbeddedMirrorPoppedOut);
            Assert.False(vm.HasEmbeddedMirrorTelemetry);
            Assert.True(vm.HasEmbeddedMirrorError);

            // Re-start then fail audio output switch -> clears stale telemetry cleanly
            await vm.StartEmbeddedMirrorAsync();
            cleanMirrorSvc.RaiseFrame("SING01", 16, 16, 2);
            Assert.True(vm.HasEmbeddedMirrorTelemetry);
            cleanMirrorSvc.NextStartResult = Result.Failure(ErrorCode.ConnectionRefused, "ADB socket refused.");
            await vm.SetMirrorAudioOutputAsync("phone");
            Assert.False(vm.IsEmbeddedMirrorActive);
            Assert.False(vm.HasEmbeddedMirrorTelemetry);
            Assert.Equal(string.Empty, vm.EmbeddedMirrorTelemetryText);
            Assert.True(vm.HasEmbeddedMirrorError);
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public async Task AvaloniaImageThumbnailDecoder_RefusesUnqualifiedFfmpegPath()
    {
        var vidPath = Path.Combine(_tempDir, "sample.mp4");
        await File.WriteAllBytesAsync(vidPath, [0x00, 0x00, 0x00, 0x18]);

        // Even with no configured FFmpeg manager, decoder must NOT execute bare "ffmpeg.exe" / "ffmpeg"
        var decoder = new AvaloniaImageThumbnailDecoder(ffmpegToolManager: null);
        Assert.Null(decoder.DecodeVideoThumbnail(vidPath, 96));
        Assert.Null(AvaloniaImageThumbnailDecoder.TryExtractWithFfmpeg("ffmpeg.exe", vidPath, 96));
    }
}
