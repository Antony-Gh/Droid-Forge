using Avalonia.Headless.XUnit;
using DroidForge.Application.Operations;
using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;
using DroidForge.Desktop.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DroidForge.Desktop.Tests;

public sealed class Stage7RootAndOdinTests : IDisposable
{
    private readonly string _tempDir;

    public Stage7RootAndOdinTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "df-stage7-ui-" + Guid.NewGuid().ToString("N"));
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
    public async Task DeviceManagerAndRepairAndBackupViewModels_SupportRootFlows()
    {
        var device = new AndroidDevice
        {
            Serial = "PIX9V7",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
            RawState = "device",
        };
        var registry = new SingleDeviceRegistry(device);
        var workspace = new WorkspaceContext { IsAdvancedMode = true };
        var dispatcher = new ImmediateTestDispatcher();
        var picker = new FakePicker(_tempDir);
        var rootService = new FakeRootAccessService("PIX9V7");

        using var devVm = new DeviceManagerViewModel(
            registry,
            new DummyMaintenanceService(),
            workspace,
            dispatcher,
            filePicker: picker,
            rootAccessService: rootService);

        await devVm.ProbeRootAsync();
        Assert.True(devVm.IsRootSuPresent);
        Assert.False(devVm.IsRootVerified);

        await devVm.VerifyRootAccessAsync();
        Assert.True(devVm.IsRootVerified);
        Assert.Single(devVm.RootModules);

        await devVm.InspectRootSecurityAndAvbAsync();
        Assert.True(devVm.HasSecurityDiagnostics);
        Assert.Contains("Zygisk ON", devVm.RootZygiskBadge, StringComparison.Ordinal);
        Assert.Contains("orange", devVm.RootAvbBadge, StringComparison.Ordinal);
        Assert.Contains("_a", devVm.RootBootSlotBadge, StringComparison.Ordinal);
        Assert.True(devVm.HasRootDenyListEntries);

        await devVm.ToggleRootModuleEnabledAsync(devVm.RootModules[0]);
        Assert.True(rootService.ModuleToggleCalled);

        await devVm.ExtractRootPartitionAsync();
        Assert.Contains("init_boot_a", devVm.LastRootDumpSummary, StringComparison.Ordinal);

        // Repair Center Kernel dmesg capture
        using var repairVm = new RepairCenterViewModel(
            new DummyRepairService(),
            registry,
            workspace,
            picker,
            new DummyClipboard(),
            dispatcher,
            rootAccessService: rootService);

        Assert.True(repairVm.CanCaptureDmesg);
        await repairVm.CaptureDmesgAsync();
        Assert.Contains("dmesg test line", repairVm.FilteredLogcatText, StringComparison.Ordinal);

        // Backup & Restore private /data/user/0 backup
        using var backupVm = new BackupRestoreViewModel(
            new DummyBackupService(),
            registry,
            workspace,
            picker,
            new DummyOpener(),
            dispatcher,
            rootAccessService: rootService);

        backupVm.RootBackupPackageId = "com.example.testapp";
        Assert.True(backupVm.CanRunRootAppBackup);
        await backupVm.BackupAppWithPrivateDataAsync();
        Assert.Contains("com.example.testapp", backupVm.RootAppStatusText, StringComparison.Ordinal);

        // File Manager Root Browser mode (read-only by default; toggleable Root Writes)
        using var fmVm = new FileManagerViewModel(
            new DummyFileManagerService(),
            new DummyTransferQueueService(),
            registry,
            workspace,
            picker,
            dispatcher,
            rootAccessService: rootService);

        Assert.True(fmVm.IsRootVerified);
        Assert.True(fmVm.CanToggleRootBrowser);
        await fmVm.ToggleRootBrowserAsync();
        Assert.True(fmVm.IsRootBrowserActive);
        Assert.False(fmVm.IsRootWriteEnabled);
        Assert.False(fmVm.CanCreateDirectory);
        Assert.Contains(fmVm.Entries, e => e.Name == "data" && e.IsDirectory);

        await fmVm.ToggleRootWriteAsync();
        Assert.True(fmVm.IsRootWriteEnabled);
    }

    [AvaloniaFact]
    public async Task FirmwareCenterViewModel_SamsungOdinModeInspectsValidatesAndFlashes()
    {
        var tarPath = Path.Combine(_tempDir, "AP_SM-S928B_TEST.tar");
        await File.WriteAllBytesAsync(tarPath, [0, 0]);

        var device = new AndroidDevice
        {
            Serial = "SAM928UI",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
            RawState = "device",
        };
        var registry = new SingleDeviceRegistry(device);
        var workspace = new WorkspaceContext { IsAdvancedMode = true };
        var dispatcher = new ImmediateTestDispatcher();
        var picker = new FakePicker(_tempDir) { NextFile = tarPath };
        var odinService = new FakeSamsungOdinService();

        using var fwVm = new FirmwareCenterViewModel(
            new DummyFirmwareService(),
            registry,
            workspace,
            picker,
            dispatcher,
            odinService);

        Assert.True(fwVm.IsStandardFirmwareMode);
        fwVm.SetFirmwareMode("odin");
        Assert.True(fwVm.IsSamsungOdinMode);

        await fwVm.ReadSamsungInfoAsync();
        Assert.Contains("EUX", fwVm.SamsungDiagnosticsBanner, StringComparison.Ordinal);

        await fwVm.BrowseOdinSlotAsync("AP");
        Assert.NotNull(fwVm.OdinApPackage);

        await fwVm.DetectDownloadModeAsync();
        await fwVm.ValidateOdinPlanAsync();
        Assert.True(fwVm.CanFlashOdin);

        await fwVm.FlashOdinFirmwareAsync();
        Assert.True(odinService.Flashed);
    }

    [AvaloniaFact]
    public async Task FirmwareCenterViewModel_UpdatesPitDiffAndHeimdallReadinessBanner()
    {
        var tarPath = Path.Combine(_tempDir, "BL_S928BXXU4BXK2_TEST.tar");
        await File.WriteAllBytesAsync(tarPath, [0, 0]);

        var device = new AndroidDevice
        {
            Serial = "SAM928PIT",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
            RawState = "device",
        };
        var registry = new SingleDeviceRegistry(device);
        var workspace = new WorkspaceContext { IsAdvancedMode = true };
        var dispatcher = new ImmediateTestDispatcher();
        var picker = new FakePicker(_tempDir) { NextFile = tarPath };
        var odinService = new FakeSamsungOdinService();

        using var fwVm = new FirmwareCenterViewModel(
            new DummyFirmwareService(),
            registry,
            workspace,
            picker,
            dispatcher,
            odinService);

        Assert.False(string.IsNullOrWhiteSpace(fwVm.HeimdallReadinessBanner));

        await fwVm.DetectDownloadModeAsync();
        Assert.Contains("Print PIT", fwVm.HeimdallReadinessBanner, StringComparison.OrdinalIgnoreCase);

        await fwVm.BrowseOdinSlotAsync("BL");
        Assert.Contains("SW REV U4", fwVm.OdinBlDisplay, StringComparison.Ordinal);

        await fwVm.PrintPitAsync();
        Assert.Contains("Parsed 1 PIT entries: BOOT", fwVm.SamsungPitOutputText, StringComparison.Ordinal);

        await fwVm.ValidateOdinPlanAsync();
        Assert.True(fwVm.CanFlashOdin);
        Assert.Contains("Partition Name: BOOT", odinService.LastCapturedPitOutput, StringComparison.Ordinal);

        await fwVm.FlashOdinFirmwareAsync();
        Assert.True(odinService.Flashed);
        Assert.Contains("Partition Name: BOOT", odinService.LastFlashCapturedPitOutput, StringComparison.Ordinal);

        // RecoveryCenterViewModel invalidates prior OtaValidation when ExpectedSha256 changes
        var otaZipPath = Path.Combine(_tempDir, "ota-invalidate.zip");
        using (var zip = System.IO.Compression.ZipFile.Open(otaZipPath, System.IO.Compression.ZipArchiveMode.Create))
        {
            using var entryStream = zip.CreateEntry("payload.bin").Open();
            entryStream.Write("OTA-PAYLOAD"u8);
        }

        using var recVm = new RecoveryCenterViewModel(
            new DummyRecoveryService(),
            registry,
            workspace,
            picker,
            dispatcher);
        recVm.OtaPackagePath = otaZipPath;
        await recVm.ValidateOtaAsync();
        Assert.NotNull(recVm.OtaValidation);

        recVm.ExpectedSha256 = new string('1', 64);
        Assert.Null(recVm.OtaValidation);

        // UnlockCenterViewModel exposes RebootToBootloaderCommand wired to IDeviceMaintenanceService
        var rebootSpy = new RebootSpyMaintenanceService();
        using var unlockVm = new UnlockCenterViewModel(
            new DummyUnlockService(),
            registry,
            workspace,
            dispatcher,
            rebootSpy);
        Assert.True(unlockVm.CanRebootToBootloader);
        await unlockVm.RebootToBootloaderCommand.ExecuteAsync(null);
        Assert.Equal(("SAM928PIT", RebootMode.Bootloader), rebootSpy.LastReboot);
    }

    [AvaloniaFact]
    public async Task FirmwareCenterViewModel_InspectsOtaPayloadAndExtractsBootPartitionsAsync()
    {
        var otaPkg = new FirmwarePackageRecord(
            Id: "ota-pkg-1",
            Manufacturer: "Google",
            Model: "husky",
            HardwareVariant: null,
            Region: "GLOBAL",
            BuildNumber: "AP2A.241205.013",
            ArchivePath: Path.Combine(_tempDir, "husky-ota.zip"),
            SizeBytes: 123456,
            Sha256: new string('a', 64),
            ImportedAt: DateTimeOffset.UtcNow);
        var fakeService = new PayloadStubFirmwareService(otaPkg);
        var registry = new SingleDeviceRegistry(new AndroidDevice
        {
            Serial = "PIX8PRO",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
            RawState = "device",
        });
        var picker = new FakePicker(_tempDir);
        using var fwVm = new FirmwareCenterViewModel(
            fakeService,
            registry,
            new WorkspaceContext(),
            picker,
            new ImmediateTestDispatcher());

        fwVm.SelectedPackage = otaPkg;
        Assert.False(fwVm.CanExtractPayloadPartitions);

        await fwVm.InspectSelectedPackageCommand.ExecuteAsync(null);
        Assert.True(fwVm.CanExtractPayloadPartitions);

        await fwVm.ExtractPayloadBootPartitionsCommand.ExecuteAsync(null);
        Assert.Equal(["init_boot", "boot", "vendor_boot"], fakeService.LastExtractedPartitions);
        Assert.Contains("init_boot", fwVm.FeedbackMessage, StringComparison.Ordinal);
    }

    private sealed class PayloadStubFirmwareService(FirmwarePackageRecord pkg) : IFirmwareCenterService
    {
        public IReadOnlyList<string> LastExtractedPartitions { get; private set; } = [];
        public Task<Result<IReadOnlyList<FirmwarePackageRecord>>> ListPackagesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<FirmwarePackageRecord>>.Success([pkg]));
        public Task<Result<IReadOnlyList<FirmwareHistoryEntry>>> GetHistoryAsync(string? packageId = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<FirmwareHistoryEntry>>.Success([]));
        public Task<Result<(FirmwarePackageRecord Record, FirmwareArchiveInspection Inspection)>> ImportPackageAsync(FirmwareImportRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<FirmwareArchiveInspection>> InspectAndVerifyPackageAsync(string packageId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<FirmwareArchiveInspection>.Success(new FirmwareArchiveInspection(
                pkg.ArchivePath,
                FirmwareArchiveKind.OtaPayloadZip,
                pkg.SizeBytes,
                pkg.Sha256,
                "husky",
                pkg.BuildNumber,
                "2026-12-05",
                null,
                false,
                true,
                [
                    new FirmwarePartitionEntry("payload.bin/init_boot.img", "init_boot", 8 * 1024 * 1024, true),
                    new FirmwarePartitionEntry("payload.bin/boot.img", "boot", 64 * 1024 * 1024, true),
                    new FirmwarePartitionEntry("payload.bin/vendor_boot.img", "vendor_boot", 64 * 1024 * 1024, true),
                ],
                ["Parsed CrAU v2 manifest"])));
        public Task<Result<PayloadExtractionResult>> ExtractPayloadPartitionsAsync(string packageId, IReadOnlyCollection<string> partitionNames, string outputDirectory, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        {
            LastExtractedPartitions = [.. partitionNames];
            progress?.Report(1.0);
            var outputs = partitionNames.ToDictionary(p => p, p => Path.Combine(outputDirectory, $"{p}.img"), StringComparer.OrdinalIgnoreCase);
            return Task.FromResult(Result<PayloadExtractionResult>.Success(new PayloadExtractionResult(pkg.ArchivePath, outputs, [.. partitionNames])));
        }
        public Task<Result<FirmwareCompatibilityReport>> ValidateCompatibilityAsync(string serial, string packageId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<string>> FlashVerifiedPackageAsync(string serial, string packageId, bool isAdvancedMode, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result> DeletePackageAsync(string packageId, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
    }

    [AvaloniaFact]
    public async Task AppManagerViewModel_VerifiesRootInspectsPrivatePrefsAndDbAndBackupsData()
    {
        var device = new AndroidDevice
        {
            Serial = "PIX9APPPRIV",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
            RawState = "device",
        };
        var registry = new SingleDeviceRegistry(device);
        var workspace = new WorkspaceContext { IsAdvancedMode = true };
        var dispatcher = new ImmediateTestDispatcher();
        var picker = new FakePicker(_tempDir);
        var rootService = new FakeRootAccessService("PIX9APPPRIV");

        using var vm = new AppManagerViewModel(
            new DummyAppManagerService(),
            registry,
            workspace,
            picker,
            dispatcher,
            rootAccessService: rootService);

        await vm.RefreshPackagesAsync();
        var pkg = Assert.Single(vm.VisiblePackages);
        vm.SelectedPackage = pkg;

        Assert.True(vm.ShowRootAppInspectorCard);
        Assert.True(vm.CanVerifyRootForAppManager);
        await vm.VerifyRootForAppManagerAsync();
        Assert.True(vm.IsRootVerified);
        Assert.True(vm.CanUseRootPrivateAppActions);

        await vm.LoadSelectedAppPrivateFilesAsync();
        Assert.Single(vm.RootSharedPrefFiles);
        Assert.Single(vm.RootDatabaseFiles);
        Assert.Contains(vm.RootSharedPrefEntries, e => e.Key == "theme" && e.Value == "dark");
        Assert.Contains(vm.RootSqliteSchemaObjects, t => t.Name == "sessions");

        await vm.BackupSelectedAppWithRootDataAsync();
        Assert.Contains("Backed up com.example.demo", vm.RootPrivateStatusBanner, StringComparison.Ordinal);

        await vm.RestoreAppWithRootDataAsync();
        Assert.Contains("restorecon ok", vm.RootPrivateStatusBanner, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task DeviceManagerViewModel_GuidedBootPatchingStagesPushesPullsAndWrapsForOdin()
    {
        var stockImg = Path.Combine(_tempDir, "init_boot.img");
        await File.WriteAllBytesAsync(stockImg, [.. "ANDROID!"u8, .. new byte[64]]);

        var device = new AndroidDevice
        {
            Serial = "PIX9PATCH",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
            RawState = "device",
            Info = new DeviceInfo { Manufacturer = "Google", Model = "Pixel 9", SdkLevel = 35, ActiveSlot = "_a" },
        };
        var registry = new SingleDeviceRegistry(device);
        var workspace = new WorkspaceContext { IsAdvancedMode = true };
        var dispatcher = new ImmediateTestDispatcher();
        var picker = new FakePicker(_tempDir) { NextFile = stockImg };
        var staging = new FakeBootPatchStagingService(stockImg, Path.Combine(_tempDir, "magisk_patched-28100.img"));

        using var devVm = new DeviceManagerViewModel(
            registry,
            new DummyMaintenanceService(),
            workspace,
            dispatcher,
            filePicker: picker,
            bootPatchStagingService: staging);

        Assert.True(devVm.HasBootPatchStaging);
        Assert.Contains("init_boot_a", devVm.BootPatchGuidanceSummary, StringComparison.Ordinal);

        await devVm.PrepareStockBootForPatchingAsync();
        Assert.NotNull(devVm.StagedStockBootImage);
        Assert.True(devVm.CanPushStockBoot);

        await devVm.PushStockBootToPhoneAsync();
        Assert.True(staging.Pushed);
        Assert.Contains("/sdcard/Download/", devVm.BootPatchStepSummary, StringComparison.Ordinal);

        await devVm.PullPatchedBootFromPhoneAsync();
        Assert.NotNull(devVm.PulledPatchedBootImage);
        Assert.True(devVm.CanPackagePatchedForOdin);
        Assert.True(devVm.CanStagePatchedInFirmware);

        await devVm.PackagePatchedBootForOdinAsync();
        Assert.NotNull(devVm.PackagedPatchedOdinTar);
        Assert.Contains("Odin Package Ready", devVm.BootPatchStepSummary, StringComparison.Ordinal);

        await devVm.StagePatchedBootInFirmwareCenterAsync();
        Assert.True(staging.StagedInLibrary);
    }

    [AvaloniaFact]
    public async Task FirmwareCenterViewModel_SelectsNativeLokeTransportAndPropagatesToValidationAndFlash()
    {
        var tarPath = Path.Combine(_tempDir, "AP_SM-S928B_LOKE.tar");
        await File.WriteAllBytesAsync(tarPath, [0, 0]);

        var registry = new SingleDeviceRegistry(new AndroidDevice
        {
            Serial = "SAMLOKEUI",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
            RawState = "device",
        });
        var workspace = new WorkspaceContext { IsAdvancedMode = true };
        var odinService = new FakeSamsungOdinService();
        using var fwVm = new FirmwareCenterViewModel(
            new DummyFirmwareService(),
            registry,
            workspace,
            new FakePicker(_tempDir) { NextFile = tarPath },
            new ImmediateTestDispatcher(),
            odinService);

        fwVm.SetFirmwareMode("odin");
        fwVm.SelectedOdinTransport = SamsungOdinTransportMode.NativeLokeUsb;
        await fwVm.DetectDownloadModeAsync();
        Assert.Equal(SamsungOdinTransportMode.NativeLokeUsb, odinService.LastTransportMode);

        await fwVm.BrowseOdinSlotAsync("AP");
        await fwVm.ValidateOdinPlanAsync();
        Assert.True(fwVm.CanFlashOdin);
        Assert.Equal(SamsungOdinTransportMode.NativeLokeUsb, odinService.LastTransportMode);

        await fwVm.FlashOdinFirmwareAsync();
        Assert.True(odinService.Flashed);
        Assert.Equal(SamsungOdinTransportMode.NativeLokeUsb, odinService.LastTransportMode);
    }

    private sealed class FakeBootPatchStagingService(string stockPath, string patchedPath) : IBootPatchStagingService
    {
        public bool Pushed { get; private set; }
        public bool StagedInLibrary { get; private set; }

        public BootPatchGuidance GetGuidanceForSelectedDevice() =>
            BootImageInspector.RecommendPartitionTarget(35, "Google", true, "_a", true);

        public Task<Result<BootImageInspection>> PrepareStockBootImageAsync(string sourceFilePath, string workingDirectory, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<BootImageInspection>.Success(new BootImageInspection(stockPath, Path.GetFileName(stockPath), 4096, new string('a', 64), "Android Boot/InitBoot (ANDROID! v4)", 4, false, null, "init_boot", ["OK"])));

        public Task<Result<string>> PushImageToDeviceDownloadAsync(string serial, string localImagePath, CancellationToken cancellationToken = default)
        {
            Pushed = true;
            return Task.FromResult(Result<string>.Success($"/sdcard/Download/{Path.GetFileName(localImagePath)}"));
        }

        public Task<Result<BootImageInspection>> PullLatestPatchedImageAsync(string serial, string localDestinationDirectory, CancellationToken cancellationToken = default)
        {
            Directory.CreateDirectory(localDestinationDirectory);
            File.WriteAllBytes(patchedPath, [.. "ANDROID!"u8, .. new byte[64]]);
            return Task.FromResult(Result<BootImageInspection>.Success(new BootImageInspection(patchedPath, Path.GetFileName(patchedPath), 4096, new string('b', 64), "Android Boot/InitBoot (ANDROID! v4)", 4, true, "magisk_patched filename", "init_boot", ["Patched"])));
        }

        public Task<Result<OdinTarPackagedImage>> PackageForSamsungOdinTarAsync(string patchedImagePath, string outputDirectory, bool appendMd5Footer = true, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<OdinTarPackagedImage>.Success(new OdinTarPackagedImage(patchedImagePath, Path.Combine(outputDirectory, "AP_PATCHED_init_boot.tar.md5"), "init_boot.img", 8192, new string('c', 32), appendMd5Footer)));

        public Task<Result<FirmwarePackageRecord>> StageImageInFirmwareLibraryAsync(string imagePath, string? manufacturer, string? model, CancellationToken cancellationToken = default)
        {
            StagedInLibrary = true;
            return Task.FromResult(Result<FirmwarePackageRecord>.Success(new FirmwarePackageRecord("id1", manufacturer ?? "Google", model ?? "Pixel 9", null, null, "ROOT_PATCHED", imagePath, 4096, new string('b', 64), DateTimeOffset.UtcNow)));
        }
    }

    private sealed class ImmediateTestDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;
        public void Post(Action action) => action();
    }

    private sealed class SingleDeviceRegistry(AndroidDevice device) : IDeviceRegistry
    {
        public IReadOnlyList<AndroidDevice> Devices { get; } = [device];
        public AndroidDevice? SelectedDevice => device;
        public ConnectionState ConnectionState => new();
        public IReadOnlyList<DeviceSession> Sessions => [];
        public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices => [];
        public event EventHandler? StateChanged { add { } remove { } }
        public void SelectDevice(string? serial) { }
        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<AndroidDevice>>.Success(Devices));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
    }

    private sealed class FakePicker(string folder) : IHostFilePicker
    {
        public string? NextFile { get; set; }
        public Task<string?> PickDestinationFolderAsync(string title, CancellationToken cancellationToken = default) => Task.FromResult<string?>(folder);
        public Task<IReadOnlyList<string>> PickFilesForUploadAsync(string title, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<string?> PickFileForUploadAsync(string title, CancellationToken cancellationToken = default) => Task.FromResult(NextFile);
        public Task<string?> PickSaveFileAsync(string title, string suggestedFileName, string defaultExtension, string filterLabel, CancellationToken cancellationToken = default) => Task.FromResult<string?>(Path.Combine(folder, suggestedFileName));
    }

    private sealed class DummyClipboard : IClipboardService
    {
        public Task<bool> SetTextAsync(string text, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private sealed class DummyOpener : IHostFileOpener
    {
        public Task<Result> OpenFileAsync(string localFilePath, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
    }

    private sealed class FakeRootAccessService(string serial) : IRootAccessService
    {
        private RootCapabilities _cached = new(serial, true, false, RootProvider.Magisk, "/debug_ramdisk/su", null, "Enforcing", null, DateTimeOffset.UtcNow);
        public bool ModuleToggleCalled { get; private set; }
        public event EventHandler<RootCapabilities>? CapabilitiesChanged;
        public RootCapabilities? GetCachedCapabilities(string s) => string.Equals(s, serial, StringComparison.Ordinal) ? _cached : null;

        public Task<Result<RootCapabilities>> ProbeCapabilitiesAsync(string s, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<RootCapabilities>.Success(_cached));

        public Task<Result<RootCapabilities>> VerifyRootAccessAsync(string s, CancellationToken cancellationToken = default)
        {
            _cached = _cached with { IsRootGranted = true, ManagerVersion = "28.1", UidSummary = "uid=0(root)" };
            CapabilitiesChanged?.Invoke(this, _cached);
            return Task.FromResult(Result<RootCapabilities>.Success(_cached));
        }

        public Task<Result<IReadOnlyList<RootModuleInfo>>> ListModulesAsync(string s, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<RootModuleInfo>>.Success([new RootModuleInfo("mod1", "Sample Module", "1.0", "Author", "Desc", true, false, false, "/data/adb/modules/mod1")]));

        public Task<Result> SetModuleEnabledAsync(string s, string moduleId, bool enabled, bool isAdvancedMode, CancellationToken cancellationToken = default)
        {
            ModuleToggleCalled = true;
            return Task.FromResult(Result.Success());
        }

        public Task<Result> SetModulePendingRemoveAsync(string s, string moduleId, bool pendingRemove, bool isAdvancedMode, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
        public Task<Result<string>> InstallModuleZipAsync(string s, string localZipPath, bool isAdvancedMode, CancellationToken cancellationToken = default) => Task.FromResult(Result<string>.Success("OK"));
        public Task<Result<RootPartitionDumpResult>> ExtractPartitionImageAsync(string s, RootPartitionTarget target, string localDestinationDirectory, bool isAdvancedMode, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<RootPartitionDumpResult>.Success(new RootPartitionDumpResult(s, target, "init_boot_a", "/dev/block/by-name/init_boot_a", Path.Combine(localDestinationDirectory, "init_boot_a.img"), 2048, new string('c', 64), DateTimeOffset.UtcNow)));
        public Task<Result<RootAppBackupResult>> BackupAppAndPrivateDataAsync(string s, string packageName, string localDestinationRootDirectory, bool isAdvancedMode, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<RootAppBackupResult>.Success(new RootAppBackupResult(s, packageName, localDestinationRootDirectory, null, "data.tar", "root-app-manifest.json", 4096, new string('d', 64), 10123, DateTimeOffset.UtcNow)));
        public Task<Result<RootAppRestoreResult>> RestoreAppAndPrivateDataAsync(string s, string backupDirectory, bool restoreApk, bool isAdvancedMode, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<RootAppRestoreResult>.Success(new RootAppRestoreResult(s, "com.example", backupDirectory, restoreApk, true, "chown -R 10123:10123", "restorecon ok", DateTimeOffset.UtcNow)));
        public Task<Result<IReadOnlyList<AdbSyncEntry>>> ListRootDirectoryAsync(string s, RemotePath path, bool isAdvancedMode, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AdbSyncEntry>>.Success([
                new AdbSyncEntry { Name = "data", FullPath = "/data", Mode = 0x41ED, Size = 0 },
            ]));
        public Task<Result<byte[]>> ReadRootFileBytesAsync(string s, RemotePath path, int maxBytes, bool isAdvancedMode, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<byte[]>.Success([]));
        public Task<Result> RootCreateDirectoryAsync(string s, RemotePath path, bool isAdvancedMode, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
        public Task<Result> RootRenameAsync(string s, RemotePath sourcePath, RemotePath destinationPath, bool isAdvancedMode, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());

        public Task<Result<RootSecurityDiagnostics>> InspectSecurityAndBootDiagnosticsAsync(string s, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<RootSecurityDiagnostics>.Success(new RootSecurityDiagnostics(
                DeviceSerial: s,
                Provider: RootProvider.Magisk,
                ZygiskEnabled: true,
                DenyListEnforced: true,
                DenyListEntries: ["com.example.bank"],
                VerifiedBootState: "orange",
                VbmetaDeviceState: "unlocked",
                BootloaderLockedProp: "0",
                VerityMode: "enforcing",
                SupportsAbSlots: true,
                ActiveSlotSuffix: "_a",
                DynamicPartitions: true,
                BootCtlCurrentSlotSummary: "slot 0 (_a)",
                UsedRootPrivileges: true,
                CapturedAt: DateTimeOffset.UtcNow,
                Summary: "AVB=orange (vbmeta:unlocked), A/B slot=_a; Magisk: Zygisk=enabled, DenyList=enforced (1 rule(s))")));
        public Task<Result> RootDeleteAsync(string s, RemotePath path, bool recursive, bool isAdvancedMode, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
        public Task<Result<KernelDmesgCaptureResult>> CaptureKernelDmesgAsync(string s, bool applyPrivacyRedaction = true, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<KernelDmesgCaptureResult>.Success(new KernelDmesgCaptureResult(s, 1, applyPrivacyRedaction, 0, DateTimeOffset.UtcNow, "dmesg test line")));

        public Task<Result<RootAppPrivateFilesListing>> InspectAppPrivateFilesAsync(string s, string packageName, bool isAdvancedMode, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<RootAppPrivateFilesListing>.Success(new RootAppPrivateFilesListing(
                packageName,
                $"/data/user/0/{packageName}",
                [new AdbSyncEntry { Name = "prefs.xml", FullPath = $"/data/user/0/{packageName}/shared_prefs/prefs.xml", Mode = 0x81A4, Size = 256 }],
                [new AdbSyncEntry { Name = "main.db", FullPath = $"/data/user/0/{packageName}/databases/main.db", Mode = 0x81A4, Size = 4096 }])));

        public Task<Result<RootSharedPrefFilePreview>> ReadAppSharedPrefsFileAsync(string s, RemotePath filePath, bool isAdvancedMode, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<RootSharedPrefFilePreview>.Success(new RootSharedPrefFilePreview(
                filePath.Value,
                Path.GetFileName(filePath.Value),
                1,
                [new RootSharedPrefEntry("string", "theme", "dark")])));

        public Task<Result<RootSqliteDbPreview>> ReadAppSqlitePreviewAsync(string s, RemotePath filePath, bool isAdvancedMode, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<RootSqliteDbPreview>.Success(new RootSqliteDbPreview(
                filePath.Value,
                Path.GetFileName(filePath.Value),
                4096,
                4096,
                "UTF-8",
                true,
                3,
                [new RootSqliteTableInfo("table", "sessions", "sessions", "CREATE TABLE sessions (id INTEGER PRIMARY KEY)")])));
    }

    private sealed class RebootSpyMaintenanceService : IDeviceMaintenanceService
    {
        public (string Serial, RebootMode Mode)? LastReboot { get; private set; }
        private static OperationRecord OkOp(string name) => new() { Id = Guid.NewGuid(), Name = name, Category = OperationCategory.Maintenance, Risk = RiskLevel.Low, State = OperationState.Completed, CreatedAt = DateTimeOffset.UtcNow };
        public Task<(OperationRecord Record, Result<IReadOnlyList<AndroidDevice>> Outcome)> ScanDevicesAsync(CancellationToken cancellationToken = default) => Task.FromResult((OkOp("Scan"), Result<IReadOnlyList<AndroidDevice>>.Success([])));
        public Task<(OperationRecord Record, Result<IReadOnlyList<ToolInfo>> Outcome)> RedetectToolsAsync(CancellationToken cancellationToken = default) => Task.FromResult((OkOp("Tools"), Result<IReadOnlyList<ToolInfo>>.Success([])));
        public Task<(OperationRecord Record, Result Outcome)> StartAdbServerAsync(CancellationToken cancellationToken = default) => Task.FromResult((OkOp("StartAdb"), Result.Success()));
        public Task<(OperationRecord Record, Result Outcome)> RestartAdbServerAsync(CancellationToken cancellationToken = default) => Task.FromResult((OkOp("RestartAdb"), Result.Success()));
        public Task<(OperationRecord Record, Result Outcome)> RebootDeviceAsync(string serial, RebootMode mode, CancellationToken cancellationToken = default)
        {
            LastReboot = (serial, mode);
            return Task.FromResult((OkOp("Reboot"), Result.Success()));
        }
        public Task<(OperationRecord Record, Result<IReadOnlyList<MdnsWirelessService>> Outcome)> DiscoverWirelessServicesAsync(CancellationToken cancellationToken = default) => Task.FromResult((OkOp("mDNS"), Result<IReadOnlyList<MdnsWirelessService>>.Success([])));
        public Task<(OperationRecord Record, Result<string> Outcome)> PairWirelessDeviceAsync(string endpointText, string pairingCodeText, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<string> Outcome)> ConnectWirelessDeviceAsync(string endpointText, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<string> Outcome)> DisconnectWirelessDeviceAsync(string endpointText, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class DummyRecoveryService : IRecoveryCenterService
    {
        public IReadOnlyList<RecoveryEntryGuide> EntryGuides => [];
        public Task<Result<OtaPackageValidation>> ValidateOtaPackageAsync(string localZipPath, string? expectedSha256 = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<OtaPackageValidation>.Success(new OtaPackageValidation(
                localZipPath,
                128,
                new string('a', 64),
                true,
                true,
                false,
                "komodo",
                "AP2A",
                "2026-01-05",
                ["OK"])));
        public Task<Result<string>> SideloadOtaPackageAsync(string serial, string localZipPath, string? expectedSha256 = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<RecoveryLogResult>> ReadRecoveryLogAsync(string serial, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result> RebootToRecoveryModeAsync(string serial, bool sideloadMode, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class DummyUnlockService : IUnlockCenterService
    {
        public IReadOnlyList<OemUnlockGuide> OemGuides => [];
        public Task<Result<BootloaderUnlockStatus>> InspectBootloaderStatusAsync(string serial, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<string>> ExecuteAuditedUnlockAsync(string serial, bool isAdvancedMode, bool acknowledgedDataErasure, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FakeSamsungOdinService : ISamsungOdinService
    {
        public bool Flashed { get; private set; }
        public string? LastCapturedPitOutput { get; private set; }
        public string? LastFlashCapturedPitOutput { get; private set; }
        public SamsungOdinTransportMode LastTransportMode { get; private set; } = SamsungOdinTransportMode.Auto;
        public Task<Result<SamsungOdinSlotPackage>> InspectSlotPackageAsync(SamsungOdinSlot slot, string archivePath, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<SamsungOdinSlotPackage>.Success(new SamsungOdinSlotPackage(
                slot == SamsungOdinSlot.Unknown ? SamsungOdinSlot.AP : slot,
                archivePath,
                1024,
                true,
                true,
                "abc",
                "abc",
                false,
                [new SamsungOdinPartitionEntry("boot.img", "BOOT", 512, false, true)],
                ["OK"],
                SwRevBinary: SamsungFirmwareSafetyParser.TryParseSwRevBinaryBit(Path.GetFileName(archivePath), out var sw) ? sw : null)));
        public Task<Result<SamsungDeviceDiagnostics>> ReadSamsungDiagnosticsAsync(string serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<SamsungDeviceDiagnostics>.Success(new SamsungDeviceDiagnostics(serial, "SM-S928B", "e3q", "EUX", "S928BXXU1", "S928BXXU1", "S928BXXU1", 0, "EUX", true, DateTimeOffset.UtcNow)));
        public Task<Result> RebootToDownloadModeAsync(string serial, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
        public Task<Result<SamsungDownloadDeviceInfo>> DetectDownloadModeDeviceAsync(CancellationToken cancellationToken = default) =>
            DetectDownloadModeDeviceAsync(SamsungOdinTransportMode.Auto, cancellationToken);
        public Task<Result<SamsungDownloadDeviceInfo>> DetectDownloadModeDeviceAsync(SamsungOdinTransportMode transportMode, CancellationToken cancellationToken = default)
        {
            LastTransportMode = transportMode;
            return Task.FromResult(Result<SamsungDownloadDeviceInfo>.Success(new SamsungDownloadDeviceInfo(true, transportMode.ToString(), "VID_04E8", "Samsung Download Mode Ready", true, "2.1.0", "heimdall", DateTimeOffset.UtcNow)));
        }
        public Task<Result<string>> ReadPitAsync(string? outputPitPath = null, CancellationToken cancellationToken = default) =>
            ReadPitAsync(outputPitPath, SamsungOdinTransportMode.Auto, cancellationToken);
        public Task<Result<string>> ReadPitAsync(string? outputPitPath, SamsungOdinTransportMode transportMode, CancellationToken cancellationToken = default)
        {
            LastTransportMode = transportMode;
            return Task.FromResult(Result<string>.Success("--- Entry #0 ---\nIdentifier: 1\nPartition Name: BOOT\nFlash Filename: boot.img"));
        }
        public Task<Result<SamsungOdinValidationReport>> ValidateOdinPlanAsync(IReadOnlyList<SamsungOdinSlotPackage> loadedSlots, SamsungDeviceDiagnostics? samsungDiagnostics, SamsungDownloadDeviceInfo? downloadInfo, CancellationToken cancellationToken = default) =>
            ValidateOdinPlanAsync(loadedSlots, samsungDiagnostics, downloadInfo, capturedPitOutput: null, SamsungOdinTransportMode.Auto, cancellationToken);
        public Task<Result<SamsungOdinValidationReport>> ValidateOdinPlanAsync(IReadOnlyList<SamsungOdinSlotPackage> loadedSlots, SamsungDeviceDiagnostics? samsungDiagnostics, SamsungDownloadDeviceInfo? downloadInfo, string? capturedPitOutput, CancellationToken cancellationToken = default) =>
            ValidateOdinPlanAsync(loadedSlots, samsungDiagnostics, downloadInfo, capturedPitOutput, SamsungOdinTransportMode.Auto, cancellationToken);
        public Task<Result<SamsungOdinValidationReport>> ValidateOdinPlanAsync(IReadOnlyList<SamsungOdinSlotPackage> loadedSlots, SamsungDeviceDiagnostics? samsungDiagnostics, SamsungDownloadDeviceInfo? downloadInfo, string? capturedPitOutput, SamsungOdinTransportMode transportMode, CancellationToken cancellationToken = default)
        {
            LastCapturedPitOutput = capturedPitOutput;
            LastTransportMode = transportMode;
            return Task.FromResult(Result<SamsungOdinValidationReport>.Success(new SamsungOdinValidationReport(true, false, loadedSlots.Count, 7, 0, 0, [], DateTimeOffset.UtcNow, TransportMode: transportMode)));
        }
        public Task<Result<string>> FlashOdinPackagesAsync(IReadOnlyList<SamsungOdinSlotPackage> loadedSlots, SamsungDeviceDiagnostics? samsungDiagnostics, bool noReboot, bool isAdvancedMode, CancellationToken cancellationToken = default) =>
            FlashOdinPackagesAsync(loadedSlots, samsungDiagnostics, noReboot, isAdvancedMode, SamsungOdinTransportMode.Auto, cancellationToken);
        public Task<Result<string>> FlashOdinPackagesAsync(IReadOnlyList<SamsungOdinSlotPackage> loadedSlots, SamsungDeviceDiagnostics? samsungDiagnostics, bool noReboot, bool isAdvancedMode, SamsungOdinTransportMode transportMode, CancellationToken cancellationToken = default) =>
            FlashOdinPackagesAsync(loadedSlots, samsungDiagnostics, noReboot, isAdvancedMode, transportMode, capturedPitOutput: null, progress: null, cancellationToken);
        public Task<Result<string>> FlashOdinPackagesAsync(IReadOnlyList<SamsungOdinSlotPackage> loadedSlots, SamsungDeviceDiagnostics? samsungDiagnostics, bool noReboot, bool isAdvancedMode, SamsungOdinTransportMode transportMode, IProgress<SamsungFlashProgress>? progress, CancellationToken cancellationToken = default) =>
            FlashOdinPackagesAsync(loadedSlots, samsungDiagnostics, noReboot, isAdvancedMode, transportMode, capturedPitOutput: null, progress, cancellationToken);
        public Task<Result<string>> FlashOdinPackagesAsync(IReadOnlyList<SamsungOdinSlotPackage> loadedSlots, SamsungDeviceDiagnostics? samsungDiagnostics, bool noReboot, bool isAdvancedMode, SamsungOdinTransportMode transportMode, string? capturedPitOutput, IProgress<SamsungFlashProgress>? progress, CancellationToken cancellationToken = default)
        {
            LastTransportMode = transportMode;
            LastFlashCapturedPitOutput = capturedPitOutput;
            Flashed = true;
            progress?.Report(new SamsungFlashProgress(100, 100, "AP", 100.0, "Done"));
            return Task.FromResult(Result<string>.Success("OK"));
        }
    }

    private sealed class DummyMaintenanceService : IDeviceMaintenanceService
    {
        private static OperationRecord OkOp(string name) => new() { Id = Guid.NewGuid(), Name = name, Category = OperationCategory.Maintenance, Risk = RiskLevel.Low, State = OperationState.Completed, CreatedAt = DateTimeOffset.UtcNow };
        public Task<(OperationRecord Record, Result<IReadOnlyList<AndroidDevice>> Outcome)> ScanDevicesAsync(CancellationToken cancellationToken = default) => Task.FromResult((OkOp("Scan"), Result<IReadOnlyList<AndroidDevice>>.Success([])));
        public Task<(OperationRecord Record, Result<IReadOnlyList<ToolInfo>> Outcome)> RedetectToolsAsync(CancellationToken cancellationToken = default) => Task.FromResult((OkOp("Tools"), Result<IReadOnlyList<ToolInfo>>.Success([])));
        public Task<(OperationRecord Record, Result Outcome)> StartAdbServerAsync(CancellationToken cancellationToken = default) => Task.FromResult((OkOp("StartAdb"), Result.Success()));
        public Task<(OperationRecord Record, Result Outcome)> RestartAdbServerAsync(CancellationToken cancellationToken = default) => Task.FromResult((OkOp("RestartAdb"), Result.Success()));
        public Task<(OperationRecord Record, Result Outcome)> RebootDeviceAsync(string serial, RebootMode mode, CancellationToken cancellationToken = default) => Task.FromResult((OkOp("Reboot"), Result.Success()));
        public Task<(OperationRecord Record, Result<IReadOnlyList<MdnsWirelessService>> Outcome)> DiscoverWirelessServicesAsync(CancellationToken cancellationToken = default) => Task.FromResult((OkOp("mDNS"), Result<IReadOnlyList<MdnsWirelessService>>.Success([])));
        public Task<(OperationRecord Record, Result<string> Outcome)> PairWirelessDeviceAsync(string endpointText, string pairingCodeText, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<string> Outcome)> ConnectWirelessDeviceAsync(string endpointText, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<string> Outcome)> DisconnectWirelessDeviceAsync(string endpointText, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class DummyFileManagerService : IFileManagerService
    {
        public Task<Result<IReadOnlyList<StorageRootEntry>>> DiscoverStorageRootsAsync(string serial, bool includeAdvancedRoots = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<StorageRootEntry>>.Success([]));
        public Task<Result<DirectoryListingResult>> ListDirectoryAsync(string serial, RemotePath path, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<DirectoryListingResult>.Success(new DirectoryListingResult
            {
                Path = path,
                Entries = [],
                Capability = new DirectoryCapabilityInfo { Path = path, AccessState = PathAccessState.Accessible, CanBrowse = true },
            }));
        public Task<Result<AdbSyncEntry>> StatPathAsync(string serial, RemotePath path, bool followSymlinks = false, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<RemotePath> Outcome)> CreateDirectoryAsync(string serial, RemotePath parentDirectory, string folderName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<RemotePath> Outcome)> RenameAsync(string serial, RemotePath sourcePath, string newName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<int> Outcome)> DeleteAsync(string serial, IReadOnlyList<RemotePath> targetPaths, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class DummyTransferQueueService : ITransferQueueService
    {
        public IReadOnlyList<TransferJob> Jobs => [];
        public event EventHandler<TransferJob>? JobUpdated { add { } remove { } }
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void StartQueuedJobs() { }
        public Task<Result<TransferJob>> EnqueueDownloadAsync(string serial, RemotePath remoteSource, string hostDestinationDirectory, string? hostFileNameOverride = null, TransferConflictPolicy conflictPolicy = TransferConflictPolicy.Skip, string? expectedSha256 = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<TransferJob>> EnqueueUploadAsync(string serial, string hostSourceFile, RemotePath remoteDestinationDirectory, string? remoteFileNameOverride = null, TransferConflictPolicy conflictPolicy = TransferConflictPolicy.Skip, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> CancelJobAsync(Guid jobId, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<Result<TransferJob>> RetryJobAsync(Guid jobId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<int> ClearTerminalJobsAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<TransferJob?> WaitForJobAsync(Guid jobId, CancellationToken cancellationToken = default) => Task.FromResult<TransferJob?>(null);
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DummyRepairService : IRepairCenterService
    {
        public IReadOnlyList<MaintenanceWorkflowDescriptor> MaintenanceWorkflows => [];
        public Task<Result<DeviceHealthReport>> RunHealthReportAsync(string serial, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<DeviceHealthReport>>> GetReportHistoryAsync(int limit = 25, CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<DeviceHealthReport>>.Success([]));
        public Task<Result<LogcatCaptureResult>> CaptureLogcatAsync(string serial, LogcatBuffer buffer, int maxLines, bool applyPrivacyRedaction = true, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<string>> ExecuteMaintenanceWorkflowAsync(string? serial, MaintenanceWorkflowKind kind, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<string>> ExportDiagnosticsBundleAsync(DeviceHealthReport? report, LogcatCaptureResult? logcat, string destinationFolder, CancellationToken cancellationToken = default) => Task.FromResult(Result<string>.Success(destinationFolder));
    }

    private sealed class DummyBackupService : IBackupService
    {
        public IReadOnlyList<BackupSourceTarget> DefaultPresets => [];
        public Task<Result<IReadOnlyList<BackupRecord>>> ListBackupsAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<BackupRecord>>.Success([]));
        public Task<Result<BackupRecord>> CreateBackupAsync(string serial, string destinationRootDirectory, IReadOnlyList<string> remoteSourcePaths, IProgress<BackupProgressInfo>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<BackupVerificationResult>> VerifyBackupAsync(string backupIdOrPath, IProgress<BackupProgressInfo>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<BackupRestorePreview>> PreviewRestoreAsync(string serial, string backupId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<BackupRestoreSummary>> RestoreBackupAsync(string serial, string backupId, IReadOnlyList<string> selectedRelativePaths, BackupRestoreConflictMode conflictMode, IProgress<BackupProgressInfo>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<BackupRecord>> ImportExistingBackupAsync(string backupFolderPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result> DeleteBackupAsync(string backupId, bool deleteFilesOnDisk, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class DummyFirmwareService : IFirmwareCenterService
    {
        public Task<Result<IReadOnlyList<FirmwarePackageRecord>>> ListPackagesAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<FirmwarePackageRecord>>.Success([]));
        public Task<Result<IReadOnlyList<FirmwareHistoryEntry>>> GetHistoryAsync(string? packageId = null, CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<FirmwareHistoryEntry>>.Success([]));
        public Task<Result<(FirmwarePackageRecord Record, FirmwareArchiveInspection Inspection)>> ImportPackageAsync(FirmwareImportRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<FirmwareArchiveInspection>> InspectAndVerifyPackageAsync(string packageId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<FirmwareCompatibilityReport>> ValidateCompatibilityAsync(string serial, string packageId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<string>> FlashVerifiedPackageAsync(string serial, string packageId, bool isAdvancedMode, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result> DeletePackageAsync(string packageId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class DummyAppManagerService : IAppManagerService
    {
        private static readonly AndroidPackageSummary DemoPkg = new()
        {
            PackageName = AndroidPackageName.Create("com.example.demo"),
            IsSystemApp = false,
            IsDisabled = false,
            InstallerPackage = "com.android.vending",
        };
        private static OperationRecord OkOp(string name) => new() { Id = Guid.NewGuid(), Name = name, Category = OperationCategory.Applications, Risk = RiskLevel.Low, State = OperationState.Completed, CreatedAt = DateTimeOffset.UtcNow };
        public Task<Result<IReadOnlyList<AndroidPackageSummary>>> ListPackagesAsync(string serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AndroidPackageSummary>>.Success([DemoPkg]));
        public Task<Result<AndroidPackageDetails>> GetPackageDetailsAsync(string serial, AndroidPackageName packageName, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AndroidPackageDetails>.Success(new AndroidPackageDetails { PackageName = packageName, VersionName = "1.0.0", VersionCode = 1 }));
        public Task<(OperationRecord Record, Result<string> Outcome)> InstallApksAsync(string serial, IReadOnlyList<string> localApkPaths, ApkInstallOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult((OkOp("Install"), Result<string>.Success("OK")));
        public Task<(OperationRecord Record, Result Outcome)> UninstallPackageAsync(string serial, AndroidPackageSummary package, bool keepData = false, bool allowSystemUserUninstall = false, CancellationToken cancellationToken = default) =>
            Task.FromResult((OkOp("Uninstall"), Result.Success()));
        public Task<(OperationRecord Record, Result Outcome)> SetPackageEnabledAsync(string serial, AndroidPackageSummary package, bool enabled, bool allowSystemModification = false, CancellationToken cancellationToken = default) =>
            Task.FromResult((OkOp("Toggle"), Result.Success()));
        public Task<(OperationRecord Record, Result Outcome)> ForceStopPackageAsync(string serial, AndroidPackageName packageName, CancellationToken cancellationToken = default) =>
            Task.FromResult((OkOp("ForceStop"), Result.Success()));
        public Task<(OperationRecord Record, Result<string> Outcome)> ExportApkAsync(string serial, AndroidPackageSummary package, string hostDestinationDirectory, CancellationToken cancellationToken = default) =>
            Task.FromResult((OkOp("Export"), Result<string>.Success(hostDestinationDirectory)));
    }
}
