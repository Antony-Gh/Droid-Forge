using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;
using DroidForge.Desktop.ViewModels;
using DroidForge.Platform.Abstractions;
using Xunit;

namespace DroidForge.Desktop.Tests;

public sealed class Stage2SecurityAndStateTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "droidforge-stage2-" + Guid.NewGuid().ToString("N"));

    public Stage2SecurityAndStateTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public async Task FirmwareCenterViewModel_ClearsCompatibilityReport_WhenDeviceChangesOrDisconnects()
    {
        var devA = MakeDevice("FB_A", "Pixel 8", DeviceEngine.Fastboot, DeviceMode.Bootloader, BootloaderLockState.Unlocked);
        var devB = MakeDevice("FB_B", "Pixel 9", DeviceEngine.Fastboot, DeviceMode.Bootloader, BootloaderLockState.Unlocked);

        var registry = new MutableRegistry([devA, devB]);
        registry.SelectDevice("FB_A");

        var pkg = new FirmwarePackageRecord(
            "pkg-1", "Google", "shiba", null, "GLOBAL", "AP2A",
            Path.Combine(_tempDir, "fw.zip"), 1024, new string('a', 64), DateTimeOffset.UtcNow);
        var fwService = new StubFirmwareService(pkg);
        var workspace = new WorkspaceContext { IsAdvancedMode = true };

        using var vm = new FirmwareCenterViewModel(fwService, registry, workspace, new NullPicker(), new ImmediateSyncDispatcher());
        vm.SelectedPackage = pkg;

        await vm.RunCompatibilityCheckCommand.ExecuteAsync(null);
        Assert.NotNull(vm.CompatibilityReport);
        Assert.True(vm.CanFlash);

        // Switching directly to another online Bootloader device must invalidate Device A's compatibility report!
        registry.SelectDevice("FB_B");
        Assert.Null(vm.CompatibilityReport);
        Assert.Empty(vm.CompatibilityChecks);
        Assert.False(vm.CanFlash);
    }

    [Fact]
    public async Task UnlockCenterViewModel_ClearsBootloaderStatusAndErasureAck_WhenDeviceChanges()
    {
        var devA = MakeDevice("FB_A", "Pixel 8", DeviceEngine.Fastboot, DeviceMode.Bootloader, BootloaderLockState.Locked);
        var devB = MakeDevice("FB_B", "Pixel 9", DeviceEngine.Fastboot, DeviceMode.Bootloader, BootloaderLockState.Locked);

        var registry = new MutableRegistry([devA, devB]);
        registry.SelectDevice("FB_A");

        var unlockService = new StubUnlockService();
        var workspace = new WorkspaceContext { IsAdvancedMode = true };

        using var vm = new UnlockCenterViewModel(unlockService, registry, workspace, new ImmediateSyncDispatcher());
        await vm.InspectBootloaderCommand.ExecuteAsync(null);
        vm.AcknowledgedDataErasure = true;
        Assert.NotNull(vm.BootloaderStatus);
        Assert.True(vm.CanExecuteUnlock);

        // Switching to Device B must reset BootloaderStatus and AcknowledgedDataErasure immediately!
        registry.SelectDevice("FB_B");
        Assert.Null(vm.BootloaderStatus);
        Assert.False(vm.AcknowledgedDataErasure);
        Assert.False(vm.CanExecuteUnlock);
    }

    [Fact]
    public async Task BackupRestoreViewModel_ClearsRestorePreview_WhenDeviceChanges()
    {
        var devA = MakeDevice("ADB_A", "Phone A", DeviceEngine.Adb, DeviceMode.System, BootloaderLockState.Unknown);
        var devB = MakeDevice("ADB_B", "Phone B", DeviceEngine.Adb, DeviceMode.System, BootloaderLockState.Unknown);

        var registry = new MutableRegistry([devA, devB]);
        registry.SelectDevice("ADB_A");

        var backupRecord = new BackupRecord(
            "bk-1", "ADB_A", "Phone A", "14", _tempDir, 1, 1, 100, new string('b', 64), DateTimeOffset.UtcNow);
        var backupSvc = new StubBackupServiceWithPreview(backupRecord);
        var workspace = new WorkspaceContext();

        using var vm = new BackupRestoreViewModel(
            backupSvc, registry, workspace, new NullPicker(), new NullOpener(), new ImmediateSyncDispatcher());
        await vm.RefreshBackupsCommand.ExecuteAsync(null);
        vm.SelectedBackup = vm.Backups.Single();

        await vm.PreviewRestoreCommand.ExecuteAsync(null);
        Assert.True(vm.HasRestorePreview);
        Assert.Single(vm.RestoreItems);
        Assert.True(vm.CanExecuteRestore);

        // Switching to Device B must clear Device A's restore preview!
        registry.SelectDevice("ADB_B");
        Assert.False(vm.HasRestorePreview);
        Assert.Empty(vm.RestoreItems);
        Assert.False(vm.CanExecuteRestore);
    }

    [Fact]
    public void SettingsViewModel_SyncsFields_WhenSettingsChangedExternally()
    {
        var settings = new FakeSettingsService();
        var workspace = new WorkspaceContext();
        using var vm = new SettingsViewModel(
            settings,
            new StubMaintenance(),
            new StubPlatform(_tempDir),
            workspace,
            dispatcher: new ImmediateSyncDispatcher());

        Assert.Equal(5, vm.AutoRefreshIntervalSeconds);
        Assert.Equal(AppThemeMode.Dark, vm.ThemeMode);

        settings.RaiseExternalChange(new AppSettings
        {
            AutoRefreshIntervalSeconds = 12,
            ThemeMode = AppThemeMode.Light,
            MaskSerialNumbers = false,
            StartInAdvancedMode = true,
        });

        Assert.Equal(12, vm.AutoRefreshIntervalSeconds);
        Assert.Equal(AppThemeMode.Light, vm.ThemeMode);
        Assert.False(vm.MaskSerialNumbers);
        Assert.True(vm.StartInAdvancedMode);
    }

    private sealed class FakeSettingsService : ISettingsService
    {
        public AppSettings Current { get; private set; } = new();
        public event EventHandler<AppSettings>? SettingsChanged;
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<Result> UpdateAsync(AppSettings newSettings, CancellationToken cancellationToken = default)
        {
            Current = newSettings;
            SettingsChanged?.Invoke(this, newSettings);
            return Task.FromResult(Result.Success());
        }
        public Task<Result> ResetToDefaultsAsync(CancellationToken cancellationToken = default)
        {
            Current = new AppSettings();
            SettingsChanged?.Invoke(this, Current);
            return Task.FromResult(Result.Success());
        }
        public void RaiseExternalChange(AppSettings next)
        {
            Current = next;
            SettingsChanged?.Invoke(this, next);
        }
    }

    private sealed class StubMaintenance : IDeviceMaintenanceService
    {
        private static OperationRecord MakeOp() => new() { Id = Guid.NewGuid(), Name = "M", Category = OperationCategory.Maintenance, Risk = RiskLevel.Low, State = OperationState.Completed, CreatedAt = DateTimeOffset.UtcNow };
        public Task<(OperationRecord Record, Result<IReadOnlyList<AndroidDevice>> Outcome)> ScanDevicesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<IReadOnlyList<ToolInfo>> Outcome)> RedetectToolsAsync(CancellationToken cancellationToken = default) => Task.FromResult((MakeOp(), Result<IReadOnlyList<ToolInfo>>.Success([])));
        public Task<(OperationRecord Record, Result Outcome)> StartAdbServerAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result Outcome)> RestartAdbServerAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result Outcome)> RebootDeviceAsync(string serial, RebootMode mode, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<IReadOnlyList<MdnsWirelessService>> Outcome)> DiscoverWirelessServicesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<string> Outcome)> PairWirelessDeviceAsync(string endpointText, string pairingCodeText, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<string> Outcome)> ConnectWirelessDeviceAsync(string endpointText, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<string> Outcome)> DisconnectWirelessDeviceAsync(string endpointText, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class StubPlatform(string dir) : DroidForge.Platform.Abstractions.IPlatformService
    {
        public OperatingSystemKind OperatingSystem => OperatingSystemKind.Windows;
        public string OperatingSystemDescription => "Test";
        public string ApplicationDataDirectory => dir;
        public string? LegacyApplicationDataDirectory => null;
        public bool UsingLegacyEnvironmentOverride => false;
        public string LogDirectory => Path.Combine(dir, "logs");
        public string DatabasePath => Path.Combine(dir, "db.sqlite");
        public string SettingsPath => Path.Combine(dir, "settings.json");
        public string GetExecutableFileName(string baseName) => baseName + ".exe";
        public IReadOnlyList<ToolSearchLocation> GetToolSearchLocations(ToolKind kind) => [];
        public IReadOnlyList<string> GetConnectionTroubleshootingHints() => [];
        public IReadOnlyList<string> GetKnownLimitations() => [];
    }

    private static AndroidDevice MakeDevice(
        string serial,
        string model,
        DeviceEngine engine,
        DeviceMode mode,
        BootloaderLockState lockState) => new()
        {
            Serial = serial,
            Engine = engine,
            Status = DeviceStatus.Online,
            Mode = mode,
            ConnectionType = ConnectionType.Usb,
            Info = new DeviceInfo { Manufacturer = "Google", Model = model },
            FastbootInfo = engine == DeviceEngine.Fastboot
                ? new FastbootDeviceInfo { Product = model, LockState = lockState }
                : null,
        };

    private sealed class ImmediateSyncDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;
        public void Post(Action action) => action();
    }

    private sealed class NullPicker : IHostFilePicker
    {
        public Task<string?> PickFileForUploadAsync(string title, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<string?> PickDestinationFolderAsync(string title, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
    }

    private sealed class NullOpener : IHostFileOpener
    {
        public Task<Result> OpenFileAsync(string localFilePath, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
    }

    private sealed class MutableRegistry(IReadOnlyList<AndroidDevice> devices) : IDeviceRegistry
    {
        private readonly List<AndroidDevice> _devices = [.. devices];
        public IReadOnlyList<AndroidDevice> Devices => _devices;
        public AndroidDevice? SelectedDevice { get; private set; }
        public ConnectionState ConnectionState => new() { TotalConnectedDevices = _devices.Count };
        public IReadOnlyList<DeviceSession> Sessions => [];
        public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices => [];
        public event EventHandler? StateChanged;

        public void SelectDevice(string? serial)
        {
            SelectedDevice = _devices.FirstOrDefault(d => d.Serial == serial);
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public void InvalidateCache() { }
        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AndroidDevice>>.Success(_devices));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
    }

    private sealed class StubFirmwareService(FirmwarePackageRecord pkg) : IFirmwareCenterService
    {
        public Task<Result<IReadOnlyList<FirmwarePackageRecord>>> ListPackagesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<FirmwarePackageRecord>>.Success([pkg]));
        public Task<Result<IReadOnlyList<FirmwareHistoryEntry>>> GetHistoryAsync(string? packageId = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<FirmwareHistoryEntry>>.Success([]));
        public Task<Result<(FirmwarePackageRecord Record, FirmwareArchiveInspection Inspection)>> ImportPackageAsync(FirmwareImportRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<Result<FirmwareArchiveInspection>> InspectAndVerifyPackageAsync(string packageId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<Result<FirmwareCompatibilityReport>> ValidateCompatibilityAsync(string serial, string packageId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<FirmwareCompatibilityReport>.Success(new FirmwareCompatibilityReport(
                pkg.Id, serial, CanFlash: true, PassCount: 1, WarningCount: 0, BlockCount: 0,
                [new FirmwareCompatibilityCheck(1, "Board", FirmwareCheckStatus.Pass, "Matches")],
                DateTimeOffset.UtcNow)));
        public Task<Result<string>> FlashVerifiedPackageAsync(string serial, string packageId, bool isAdvancedMode, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<string>.Success("Flashed"));
        public Task<Result> DeletePackageAsync(string packageId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());
    }

    private sealed class StubUnlockService : IUnlockCenterService
    {
        public IReadOnlyList<OemUnlockGuide> OemGuides => [];
        public Task<Result<BootloaderUnlockStatus>> InspectBootloaderStatusAsync(string serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<BootloaderUnlockStatus>.Success(new BootloaderUnlockStatus(
                serial, "Pixel", BootloaderLockState.Locked, SecureBoot: true, UnlockAllowedByOem: true, IsInBootloaderMode: true, "Eligible", [])));
        public Task<Result<string>> ExecuteAuditedUnlockAsync(string serial, bool isAdvancedMode, bool acknowledgedDataErasure, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<string>.Success("Unlocked"));
    }

    private sealed class StubBackupServiceWithPreview(BackupRecord record) : IBackupService
    {
        public IReadOnlyList<BackupSourceTarget> DefaultPresets => [];
        public Task<Result<IReadOnlyList<BackupRecord>>> ListBackupsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<BackupRecord>>.Success([record]));
        public Task<Result<BackupRecord>> CreateBackupAsync(string serial, string destinationRootDirectory, IReadOnlyList<string> remoteSourcePaths, IProgress<BackupProgressInfo>? progress = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<Result<BackupVerificationResult>> VerifyBackupAsync(string backupIdOrPath, IProgress<BackupProgressInfo>? progress = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<Result<BackupRestorePreview>> PreviewRestoreAsync(string serial, string backupId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<BackupRestorePreview>.Success(new BackupRestorePreview(
                backupId, serial,
                [new BackupRestorePreviewItem("sdcard/a.txt", "/sdcard/a.txt", 100, new string('c', 64), false, null)],
                ExistingCount: 0, NewCount: 1, TotalBytes: 100)));
        public Task<Result<BackupRestoreSummary>> RestoreBackupAsync(string serial, string backupId, IReadOnlyList<string> selectedRelativePaths, BackupRestoreConflictMode conflictMode, IProgress<BackupProgressInfo>? progress = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<Result<BackupRecord>> ImportExistingBackupAsync(string backupFolderPath, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<Result> DeleteBackupAsync(string backupId, bool deleteFilesOnDisk, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());
    }
}
