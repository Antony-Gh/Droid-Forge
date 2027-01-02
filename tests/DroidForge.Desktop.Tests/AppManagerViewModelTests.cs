using Avalonia;
using Avalonia.Media;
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
using Microsoft.Extensions.Logging;
using Xunit;

namespace DroidForge.Desktop.Tests;

public sealed class AppManagerViewModelTests
{
    [Fact]
    public async Task AppManagerViewModel_ListsFiltersInspectsInstallsExportsAndManagesPackages()
    {
        var service = new FakeAppManagerService();
        var registry = new OnlineRegistry();
        var workspace = new WorkspaceContext { IsAdvancedMode = false };
        var picker = new ApkTestPicker();
        var clipboard = new TestClipboard();
        var iconService = new TestAppIconService();
        var iconDecoder = new TestIconDecoder();
        using var vm = new AppManagerViewModel(service, registry, workspace, picker, new ImmediateDispatcher(), clipboard, iconService, iconDecoder);
        iconService.AttachVm(vm);

        Assert.True(vm.IsDeviceAvailable);
        await vm.RefreshPackagesCommand.ExecuteAsync(null);

        // Default scope is User
        Assert.Equal(1, vm.UserAppCount);
        Assert.Equal(2, vm.SystemAppCount);
        Assert.Equal(1, vm.DisabledAppCount);
        Assert.Equal(3, vm.TotalPackageCount);
        Assert.Single(vm.VisiblePackages);
        Assert.Equal("com.example.reader", vm.VisiblePackages[0].PackageName);

        // Wait briefly for lazy app icon extraction and verify IsLoadingIcon transitioned cleanly
        for (var i = 0; i < 150 && !vm.VisiblePackages[0].HasIcon; i++)
        {
            await Task.Delay(20);
        }

        Assert.True(vm.VisiblePackages[0].HasIcon);
        Assert.False(vm.VisiblePackages[0].IsLoadingIcon);
        Assert.Contains(true, iconService.ObservedLoadingStates);

        // Selecting a user package loads rich details (size, ABI, signing, SDK) and enables actions
        vm.SelectedPackage = vm.VisiblePackages[0];
        for (var i = 0; i < 150 && vm.SelectedDetails is null; i++)
        {
            await Task.Delay(20);
        }

        Assert.NotNull(vm.SelectedDetails);
        Assert.Contains("3.1.4", vm.DetailsVersionDisplay, StringComparison.Ordinal);
        Assert.Equal("arm64-v8a", vm.DetailsCpuAbiDisplay);
        Assert.Contains("v3", vm.DetailsSigningDisplay, StringComparison.Ordinal);
        Assert.Contains("Android 14", vm.DetailsSdkDisplay, StringComparison.Ordinal);
        Assert.True(vm.CanOpenSelectedApp);
        Assert.True(vm.CanExportApk);
        Assert.True(vm.HasSelectedAppOps);
        Assert.Equal("FINE_LOCATION", Assert.Single(vm.SelectedAppOps).Operation);
        Assert.True(vm.CanUninstallSelected);
        Assert.True(vm.CanToggleEnableSelected);
        Assert.True(vm.HasSelectedApkPaths);

        // Open App launches the selected package
        await vm.OpenSelectedAppCommand.ExecuteAsync(null);
        Assert.Contains("com.example.reader", service.Launched);

        // Permission filter narrows permissions cleanly
        Assert.Single(vm.SelectedPermissions);
        vm.PermissionSearchQuery = "CAMERA";
        Assert.Empty(vm.SelectedPermissions);
        vm.PermissionSearchQuery = string.Empty;
        Assert.Single(vm.SelectedPermissions);

        // AppOps filter narrows by operation name or mode while preserving HasAnySelectedAppOps
        Assert.True(vm.HasAnySelectedAppOps);
        vm.AppOpsSearchQuery = "CAMERA";
        Assert.Empty(vm.SelectedAppOps);
        Assert.False(vm.HasSelectedAppOps);
        Assert.True(vm.HasAnySelectedAppOps);
        Assert.Equal("0 / 1 operation(s)", vm.DetailsAppOpsSummary);
        vm.AppOpsSearchQuery = "allow";
        Assert.Single(vm.SelectedAppOps);
        vm.AppOpsSearchQuery = string.Empty;
        Assert.Equal("1 operation(s)", vm.DetailsAppOpsSummary);

        // Copy package name & full app info
        await vm.CopyPackageNameCommand.ExecuteAsync(null);
        Assert.Equal("com.example.reader", clipboard.Text);
        await vm.CopyAppInfoCommand.ExecuteAsync(null);
        Assert.Contains("arm64-v8a", clipboard.Text, StringComparison.Ordinal);

        // Switch to System scope -> critical system package cannot be uninstalled even in Advanced Mode
        vm.SelectScopeCommand.Execute("System");
        Assert.Equal(2, vm.VisiblePackages.Count);
        vm.SelectedPackage = vm.VisiblePackages.Single(p => p.PackageName == "com.android.systemui");
        Assert.False(vm.CanUninstallSelected);

        // Non-critical system app requires Advanced Mode for Uninstall/Disable
        vm.SelectedPackage = vm.VisiblePackages.Single(p => p.PackageName == "com.vendor.demo");
        Assert.False(vm.CanUninstallSelected);
        workspace.IsAdvancedMode = true;
        Assert.True(vm.CanUninstallSelected);

        // Install split APK bundle
        picker.NextApks = [@"E:\apks\base.apk", @"E:\apks\split_arm64.apk"];
        await vm.InstallApkCommand.ExecuteAsync(null);
        Assert.Single(service.InstalledBundles);
        Assert.Equal(2, service.InstalledBundles[0].Count);
        Assert.True(vm.IsFeedbackSuccess);

        // Export APK
        vm.SelectScopeCommand.Execute("User");
        vm.SelectedPackage = vm.VisiblePackages[0];
        picker.NextExportFolder = @"E:\exports";
        await vm.ExportSelectedApkCommand.ExecuteAsync(null);
        Assert.Single(service.ExportedPackages);
        Assert.Equal("com.example.reader", service.ExportedPackages[0]);

        // Force stop & Uninstall
        await vm.ForceStopSelectedCommand.ExecuteAsync(null);
        Assert.Contains("com.example.reader", service.ForceStopped);

        await vm.UninstallSelectedCommand.ExecuteAsync(null);
        Assert.Contains("com.example.reader", service.Uninstalled);

        // Advanced Mode: removing a non-critical system package pre-fills RestoreSystemPackageIdInput and Restore restores it
        workspace.IsAdvancedMode = true;
        service.PackagesOverride =
        [
            new AndroidPackageSummary { PackageName = AndroidPackageName.Create("com.vendor.demo"), BaseApkPath = "/product/app/Demo/Demo.apk", IsSystemApp = true, IsDisabled = false },
        ];
        await vm.RefreshPackagesCommand.ExecuteAsync(null);
        vm.SelectScopeCommand.Execute("System");
        vm.SelectedPackage = vm.VisiblePackages[0];
        await vm.UninstallSelectedCommand.ExecuteAsync(null);
        Assert.Equal("com.vendor.demo", vm.RestoreSystemPackageIdInput);
        Assert.True(vm.CanRestoreSystemPackage);

        await vm.RestoreSystemPackageCommand.ExecuteAsync(null);
        Assert.Contains("com.vendor.demo", service.Restored);
        Assert.Equal(string.Empty, vm.RestoreSystemPackageIdInput);
        Assert.True(vm.IsFeedbackSuccess);
    }

    [Fact]
    public async Task AppManagerViewModel_AllowsOpeningDeepSleepingAppAndDecodesVectorIconPayload()
    {
        var vectorBytes = ApkVectorIconCodec.Encode(new ApkVectorIcon
        {
            ViewportWidth = 108f,
            ViewportHeight = 108f,
            IsAdaptiveIcon = true,
            BackgroundColorArgb = 0xFF0077FFu,
            Layers =
            [
                new ApkVectorLayer
                {
                    Root = new ApkVectorGroup
                    {
                        Paths = [new ApkVectorPath { PathData = "M24,24h60v60h-60z", FillColorArgb = 0xFFFFFFFFu }],
                    },
                },
            ],
        });

        var service = new FakeAppManagerService
        {
            PackagesOverride =
            [
                new AndroidPackageSummary
                {
                    PackageName = AndroidPackageName.Create("ai.x.grok"),
                    BaseApkPath = "/data/app/ai.x.grok/base.apk",
                    InstallerPackage = "com.android.vending",
                    IsSystemApp = false,
                    IsDisabled = false,
                    IsSleeping = true,
                },
            ],
        };
        var registry = new OnlineRegistry();
        var workspace = new WorkspaceContext { IsAdvancedMode = false };
        var picker = new ApkTestPicker();
        var iconService = new TestAppIconService { PayloadOverride = vectorBytes, LabelOverride = "Grok" };
        var iconDecoder = new TestIconDecoder();
        using var vm = new AppManagerViewModel(service, registry, workspace, picker, new ImmediateDispatcher(), null, iconService, iconDecoder);

        await vm.RefreshPackagesCommand.ExecuteAsync(null);
        var grok = Assert.Single(vm.VisiblePackages);
        Assert.True(grok.IsSleeping);
        Assert.False(grok.IsDisabled);
        Assert.Equal("Sleeping", grok.StatusLabel);

        for (var i = 0; i < 150 && !grok.HasIcon; i++)
        {
            await Task.Delay(20);
        }

        Assert.True(grok.HasIcon);
        Assert.Equal("Grok", grok.ShortName);

        vm.SelectedPackage = grok;
        Assert.True(vm.CanOpenSelectedApp);

        await vm.OpenSelectedAppCommand.ExecuteAsync(null);
        Assert.Contains("ai.x.grok", service.Launched);
        Assert.False(grok.IsSleeping);
        Assert.Equal("Enabled", grok.StatusLabel);
    }

    [Fact]
    public async Task AppManagerViewModel_SupportsPreInstallInspectorArchivedScopeClearDataAndPermissionToggles()
    {
        var service = new FakeAppManagerService
        {
            PackagesOverride =
            [
                new AndroidPackageSummary { PackageName = AndroidPackageName.Create("com.example.reader"), BaseApkPath = "/data/app/com.example.reader/base.apk", IsSystemApp = false },
                new AndroidPackageSummary { PackageName = AndroidPackageName.Create("com.example.archived"), IsSystemApp = false, IsArchived = true },
            ],
        };
        var registry = new OnlineRegistry();
        var workspace = new WorkspaceContext { IsAdvancedMode = false };
        var picker = new ApkTestPicker { NextApks = [@"E:\apks\bundle.apks"] };
        var fakeInspector = new FakeLocalApkInspector();
        using var vm = new AppManagerViewModel(service, registry, workspace, picker, new ImmediateDispatcher(), null, null, null, fakeInspector);

        await vm.RefreshPackagesCommand.ExecuteAsync(null);
        Assert.Equal(1, vm.ArchivedAppCount);
        vm.SelectScopeCommand.Execute("Archived");
        var archivedPkg = Assert.Single(vm.VisiblePackages);
        Assert.Equal("Archived", archivedPkg.StatusLabel);

        vm.SelectScopeCommand.Execute("User");
        vm.SelectedPackage = vm.VisiblePackages.Single(p => p.PackageName == "com.example.reader");
        for (var i = 0; i < 150 && vm.SelectedDetails is null; i++)
        {
            await Task.Delay(20);
        }

        // Toggle permission & Clear data
        var permItem = Assert.Single(vm.SelectedPermissionItems);
        Assert.True(permItem.IsGranted);
        await vm.TogglePermissionCommand.ExecuteAsync(permItem);
        Assert.Contains(("com.example.reader", "android.permission.INTERNET", false), service.PermissionChanges);

        await vm.ClearSelectedDataCommand.ExecuteAsync(null);
        Assert.Contains("com.example.reader", service.ClearedData);

        // Pre-install APK Inspector opens before installing and supports Cancel + Confirm
        await vm.InstallApkCommand.ExecuteAsync(null);
        Assert.True(vm.IsInstallInspectorOpen);
        Assert.Equal(".apks Bundle", vm.PendingInstallKindLabel);
        Assert.Empty(service.InstalledBundles);

        vm.CancelPendingInstallCommand.Execute(null);
        Assert.False(vm.IsInstallInspectorOpen);
        Assert.Empty(service.InstalledBundles);

        await vm.InstallApkCommand.ExecuteAsync(null);
        Assert.True(vm.IsInstallInspectorOpen);
        await vm.ConfirmPendingInstallCommand.ExecuteAsync(null);
        Assert.False(vm.IsInstallInspectorOpen);
        Assert.Single(service.InstalledBundles);
    }

    [Fact]
    public async Task AppManagerViewModel_BatchCatalogSelectionSavesProfileAndExecutesConfirmedDebloat()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "droidforge-batch-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var service = new FakeAppManagerService
            {
                PackagesOverride =
                [
                    new AndroidPackageSummary { PackageName = AndroidPackageName.Create("com.android.systemui"), IsSystemApp = true, IsDisabled = false },
                    new AndroidPackageSummary { PackageName = AndroidPackageName.Create("com.miui.msa.global"), IsSystemApp = true, IsDisabled = false },
                    new AndroidPackageSummary { PackageName = AndroidPackageName.Create("com.google.android.feedback"), IsSystemApp = true, IsDisabled = false },
                    new AndroidPackageSummary { PackageName = AndroidPackageName.Create("com.example.userapp"), IsSystemApp = false, IsDisabled = false },
                ],
            };

            var registry = new OnlineRegistry();
            var workspace = new WorkspaceContext { IsAdvancedMode = true };
            var picker = new ApkTestPicker { NextExportFolder = tempDir };
            var confirmation = new BatchConfirmationStub { Approve = true };

            using var vm = new AppManagerViewModel(
                service,
                registry,
                workspace,
                picker,
                new ImmediateDispatcher(),
                fleetExecutionService: null,
                confirmationService: confirmation);

            await vm.RefreshPackagesCommand.ExecuteAsync(null);
            Assert.Equal(2, vm.CatalogAppCount);

            // Auto-select Safe-tier OEM catalog entries (never selects com.android.systemui)
            vm.SelectSafeCatalogPackagesCommand.Execute(null);
            Assert.True(vm.FilterCatalogOnly);
            Assert.Equal(2, vm.BatchSelectedCount);
            Assert.True(vm.HasBatchSelection);
            Assert.True(vm.CanBatchDebloat);

            // Save batch as validated JSON profile
            await vm.SaveBatchAsProfileCommand.ExecuteAsync(null);
            var exportedProfileFile = Assert.Single(Directory.GetFiles(tempDir, "*.json"));
            var parsedProfile = DeviceProfileSerializer.ParseAndValidate(await File.ReadAllTextAsync(exportedProfileFile));
            Assert.True(parsedProfile.IsSuccess);
            Assert.Contains("com.miui.msa.global", parsedProfile.Value.DisablePackages);
            Assert.Contains("com.google.android.feedback", parsedProfile.Value.DisablePackages);
            Assert.DoesNotContain("com.android.systemui", parsedProfile.Value.DisablePackages);

            // Confirm and execute batch disable
            await vm.DisableBatchSelectedCommand.ExecuteAsync(null);
            Assert.Equal(1, confirmation.CallCount);
            Assert.Contains(("com.miui.msa.global", false), service.EnabledToggles);
            Assert.Contains(("com.google.android.feedback", false), service.EnabledToggles);
            Assert.Equal(0, vm.BatchSelectedCount);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task AppManagerViewModel_DetailsFailure_LogsWarningAndSurfacesFeedback()
    {
        var service = new FakeAppManagerService { FailDetailsWithException = new InvalidOperationException("dumpsys failed") };
        var logger = new RecordingLogger<AppManagerViewModel>();
        using var vm = new AppManagerViewModel(
            service,
            new OnlineRegistry(),
            new WorkspaceContext(),
            new ApkTestPicker(),
            new ImmediateDispatcher(),
            logger: logger);

        await vm.RefreshPackagesCommand.ExecuteAsync(null);
        vm.SelectedPackage = Assert.Single(vm.VisiblePackages);

        for (var i = 0; i < 150 && string.IsNullOrWhiteSpace(vm.FeedbackMessage); i++)
        {
            await Task.Delay(20);
        }

        Assert.False(vm.IsLoadingDetails);
        Assert.True(vm.IsFeedbackError);
        Assert.Contains("Could not load details", vm.FeedbackMessage);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("package details", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AppManagerViewModel_GatesBypassLowTargetSdkBlock_BehindAdvancedMode()
    {
        var tempApk = Path.Combine(Path.GetTempPath(), $"prop04-{Guid.NewGuid():N}.apk");
        await File.WriteAllBytesAsync(tempApk, "PK-PROP04"u8.ToArray());
        try
        {
            var service = new FakeAppManagerService();
            var workspace = new WorkspaceContext { IsAdvancedMode = false };
            var picker = new ApkTestPicker { NextApks = [tempApk] };
            using var vm = new AppManagerViewModel(
                service,
                new OnlineRegistry(),
                workspace,
                picker,
                new ImmediateDispatcher());

            // Even if toggled programmatically in Normal Mode, option is gated off
            vm.BypassLowTargetSdkBlockOnInstall = true;
            await vm.InstallApkCommand.ExecuteAsync(null);
            Assert.NotNull(service.LastInstallOptions);
            Assert.False(service.LastInstallOptions!.BypassLowTargetSdkBlock);

            // In Advanced Mode, flag propagates cleanly
            workspace.IsAdvancedMode = true;
            vm.BypassLowTargetSdkBlockOnInstall = true;
            await vm.InstallApkCommand.ExecuteAsync(null);
            Assert.True(service.LastInstallOptions!.BypassLowTargetSdkBlock);

            // Leaving Advanced Mode automatically resets BypassLowTargetSdkBlockOnInstall
            workspace.IsAdvancedMode = false;
            Assert.False(vm.BypassLowTargetSdkBlockOnInstall);
        }
        finally
        {
            if (File.Exists(tempApk))
            {
                File.Delete(tempApk);
            }
        }
    }

    [Fact]
    public async Task BatchUndoCorrelation_ProtectedCorePackages_AuditCapNotice_AndDeviceSwitchReset_WorkSafely()
    {
        // 1. Core system packages (GMS, Play Store, Telecom) are protected against debloat selection.
        Assert.True(new AndroidPackageSummary { PackageName = AndroidPackageName.Create("com.google.android.gms"), IsSystemApp = true }.IsProtectedSystemPackage);
        Assert.True(new AndroidPackageSummary { PackageName = AndroidPackageName.Create("com.android.vending"), IsSystemApp = true }.IsProtectedSystemPackage);
        Assert.True(new AndroidPackageSummary { PackageName = AndroidPackageName.Create("com.android.server.telecom"), IsSystemApp = true }.IsProtectedSystemPackage);

        var service = new FakeAppManagerService
        {
            PackagesOverride = Enumerable.Range(1, 30)
                .Select(i => new AndroidPackageSummary
                {
                    PackageName = AndroidPackageName.Create($"com.example.app{i}"),
                    BaseApkPath = $"/data/app/com.example.app{i}/base.apk",
                    InstallerPackage = "com.android.vending",
                    IsSystemApp = false,
                })
                .ToArray(),
        };

        var currentBatchId = Guid.NewGuid();
        var oldOtherDeviceBatchId = Guid.NewGuid();
        var fleet = new FakeUndoFleetExecutionService(currentBatchId, oldOtherDeviceBatchId);
        var registry = new OnlineRegistry();
        var workspace = new WorkspaceContext { IsAdvancedMode = true };
        var picker = new ApkTestPicker();
        var confirmation = new BatchConfirmationStub { Approve = true };

        using var vm = new AppManagerViewModel(
            service,
            registry,
            workspace,
            picker,
            new ImmediateDispatcher(),
            fleetExecutionService: fleet,
            confirmationService: confirmation);

        await vm.RefreshPackagesCommand.ExecuteAsync(null);
        Assert.Equal(30, vm.VisiblePackages.Count);

        // 2. Selecting all 30 packages and clicking Audit warns explicitly about the 25-app cap.
        foreach (var item in vm.VisiblePackages)
        {
            item.IsSelectedForBatch = true;
        }

        await vm.AuditBatchSelectedCommand.ExecuteAsync(null);
        Assert.True(vm.HasBatchAuditSummary);
        Assert.Equal(25, vm.BatchAuditFindings.Count);
        Assert.Contains("25", vm.BatchAuditSummary, StringComparison.Ordinal);
        Assert.Contains("30", vm.BatchAuditSummary, StringComparison.Ordinal);

        // 3. DisableBatch correlates strictly via currentBatchId (never grabbing oldOtherDeviceBatchId's record),
        //    and queries limit >= 200 so batches > 40 packages aren't truncated.
        await vm.DisableBatchSelectedCommand.ExecuteAsync(null);
        Assert.True(vm.HasLastBatchUndo);
        Assert.True(fleet.LastRequestedUndoLimit >= 200);

        await vm.RollbackLastBatchCommand.ExecuteAsync(null);
        Assert.Contains(fleet.CurrentBatchUndoId, fleet.RolledBackIds);
        Assert.DoesNotContain(fleet.ForeignBatchUndoId, fleet.RolledBackIds);

        // 4. Seed undo/audit state again, then switch devices -> both reset cleanly!
        await vm.RefreshPackagesCommand.ExecuteAsync(null);
        foreach (var item in vm.VisiblePackages) item.IsSelectedForBatch = true;
        await vm.AuditBatchSelectedCommand.ExecuteAsync(null);
        await vm.DisableBatchSelectedCommand.ExecuteAsync(null);
        Assert.True(vm.HasBatchAuditSummary);
        Assert.True(vm.HasLastBatchUndo);

        registry.SelectDevice("DEV_B");
        Assert.False(vm.HasLastBatchUndo);
        Assert.False(vm.HasBatchAuditSummary);
        Assert.Empty(vm.BatchAuditFindings);
    }

    private sealed class BatchConfirmationStub : IConfirmationService
    {
        public bool Approve { get; set; }
        public int CallCount { get; private set; }
        public Task<bool> ConfirmAsync(ConfirmationRequest request, CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(Approve);
        }
    }

    private sealed class ImmediateDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;
        public void Post(Action action) => action();
    }

    private sealed class FakeAppIconImage : IImage, IDisposable
    {
        public Size Size => new(48, 48);
        public void Draw(DrawingContext context, Rect sourceRect, Rect destRect) { }
        public void Dispose() { }
    }

    private sealed class TestIconDecoder : IImageThumbnailDecoder
    {
        public IImage? DecodeThumbnail(byte[] imageBytes, int decodeWidth = 96) => new FakeAppIconImage();
    }

    private sealed class TestAppIconService : IAppIconService
    {
        private AppManagerViewModel? _vm;
        public List<bool> ObservedLoadingStates { get; } = [];
        public byte[]? PayloadOverride { get; set; }
        public string? LabelOverride { get; set; }

        public void AttachVm(AppManagerViewModel vm) => _vm = vm;

        public Task<Result<byte[]>> GetPackageIconBytesAsync(string serial, AndroidPackageName packageName, string? baseApkPath, CancellationToken cancellationToken = default)
        {
            var match = _vm?.VisiblePackages.FirstOrDefault(p => p.PackageName == packageName.Value);
            if (match is not null)
            {
                ObservedLoadingStates.Add(match.IsLoadingIcon);
            }

            return Task.FromResult(Result<byte[]>.Success(PayloadOverride ?? [1, 2, 3, 4]));
        }

        public Task<Result<PackageVisualMetadata>> GetPackageIconAndLabelAsync(
            string serial,
            AndroidPackageName packageName,
            string? baseApkPath,
            CancellationToken cancellationToken = default,
            bool highPriority = false)
        {
            var match = _vm?.VisiblePackages.FirstOrDefault(p => p.PackageName == packageName.Value);
            if (match is not null)
            {
                ObservedLoadingStates.Add(match.IsLoadingIcon);
            }

            return Task.FromResult(Result<PackageVisualMetadata>.Success(
                new PackageVisualMetadata(PayloadOverride ?? [1, 2, 3, 4], LabelOverride)));
        }
    }

    private sealed class TestClipboard : IClipboardService
    {
        public string? Text { get; private set; }
        public Task<bool> SetTextAsync(string text, CancellationToken cancellationToken = default)
        {
            Text = text;
            return Task.FromResult(true);
        }
    }

    private sealed class ApkTestPicker : IHostFilePicker
    {
        public IReadOnlyList<string> NextApks { get; set; } = [];
        public string? NextExportFolder { get; set; }
        public Task<string?> PickFileForUploadAsync(string title, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<string>> PickApkFilesForInstallAsync(string title, CancellationToken cancellationToken = default) => Task.FromResult(NextApks);
        public Task<string?> PickDestinationFolderAsync(string title, CancellationToken cancellationToken = default) => Task.FromResult(NextExportFolder);
    }

    private sealed class OnlineRegistry : IDeviceRegistry
    {
        private readonly AndroidDevice[] _devices =
        [
            new AndroidDevice { Serial = "DEV_A", Engine = DeviceEngine.Adb, Status = DeviceStatus.Online, Mode = DeviceMode.System, ConnectionType = ConnectionType.Usb },
            new AndroidDevice { Serial = "DEV_B", Engine = DeviceEngine.Adb, Status = DeviceStatus.Online, Mode = DeviceMode.System, ConnectionType = ConnectionType.Usb },
        ];
        private AndroidDevice? _selected;

        public OnlineRegistry() => _selected = _devices[0];

        public IReadOnlyList<AndroidDevice> Devices => _devices;
        public AndroidDevice? SelectedDevice => _selected;
        public ConnectionState ConnectionState { get; } = new() { AdbTool = ToolInfo.NotChecked(ToolKind.Adb), FastbootTool = ToolInfo.NotChecked(ToolKind.Fastboot) };
        public IReadOnlyList<DeviceSession> Sessions => [];
        public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices => [];
        public event EventHandler? StateChanged;
        public void SelectDevice(string? serial)
        {
            _selected = serial is null ? null : _devices.FirstOrDefault(d => d.Serial == serial);
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<AndroidDevice>>.Success(Devices));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
    }

    private sealed class FakeUndoFleetExecutionService(Guid currentBatchId, Guid foreignBatchId) : IFleetExecutionService
    {
        public Guid CurrentBatchUndoId { get; } = Guid.NewGuid();
        public Guid ForeignBatchUndoId { get; } = Guid.NewGuid();
        public int LastRequestedUndoLimit { get; private set; }
        public List<Guid> RolledBackIds { get; } = [];

        public Task<Result<FleetRunReport>> ExecuteProfileAsync(
            DeviceProfile profile,
            IReadOnlyList<AndroidDevice> targetDevices,
            bool maskSerialsInReport = false,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<FleetRunReport>.Success(new FleetRunReport(
                currentBatchId,
                profile.Name,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow,
                targetDevices.Select(d => new FleetDeviceResult(d.Serial, d.Serial, d.Serial, d.DisplayName, true, profile.DisablePackages.Count, 0, 0, "Applied", [])).ToArray())));

        public Task<IReadOnlyList<UndoRecord>> GetRecentUndoRecordsAsync(string? deviceIdentity = null, int limit = 100, CancellationToken cancellationToken = default)
        {
            LastRequestedUndoLimit = limit;
            IReadOnlyList<UndoRecord> rows =
            [
                new UndoRecord
                {
                    Id = ForeignBatchUndoId,
                    BatchId = foreignBatchId,
                    DeviceIdentity = "DEV_OTHER",
                    DeviceSerial = "DEV_OTHER",
                    ActionKind = UndoActionKind.DisablePackage,
                    Target = "com.example.app1",
                    PreviousState = "enabled",
                    AppliedState = "disabled",
                    RecordedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
                },
                new UndoRecord
                {
                    Id = CurrentBatchUndoId,
                    BatchId = currentBatchId,
                    DeviceIdentity = "DEV_A",
                    DeviceSerial = "DEV_A",
                    ActionKind = UndoActionKind.DisablePackage,
                    Target = "com.example.app1",
                    PreviousState = "enabled",
                    AppliedState = "disabled",
                    RecordedAt = DateTimeOffset.UtcNow,
                },
            ];
            return Task.FromResult(rows);
        }

        public Task<Result> RollbackUndoRecordAsync(Guid undoRecordId, CancellationToken cancellationToken = default)
        {
            RolledBackIds.Add(undoRecordId);
            return Task.FromResult(Result.Success());
        }

        public string ExportReportJson(FleetRunReport report) => "{}";
        public string ExportReportCsv(FleetRunReport report) => string.Empty;
    }

    private sealed class FakeAppManagerService : IAppManagerService
    {
        public List<IReadOnlyList<string>> InstalledBundles { get; } = [];
        public ApkInstallOptions? LastInstallOptions { get; private set; }
        public List<string> ExportedPackages { get; } = [];
        public List<string> ForceStopped { get; } = [];
        public List<string> Launched { get; } = [];
        public List<string> Uninstalled { get; } = [];
        public List<string> Restored { get; } = [];
        public List<string> ClearedData { get; } = [];
        public List<(string Pkg, bool Enabled)> EnabledToggles { get; } = [];
        public List<(string Pkg, string Permission, bool Grant)> PermissionChanges { get; } = [];
        public IReadOnlyList<AndroidPackageSummary>? PackagesOverride { get; set; }
        public Exception? FailDetailsWithException { get; set; }

        public Task<Result<IReadOnlyList<AndroidPackageSummary>>> ListPackagesAsync(string serial, CancellationToken cancellationToken = default)
        {
            IReadOnlyList<AndroidPackageSummary> pkgs = PackagesOverride ??
            [
                new AndroidPackageSummary { PackageName = AndroidPackageName.Create("com.example.reader"), BaseApkPath = "/data/app/com.example.reader/base.apk", InstallerPackage = "com.android.vending", IsSystemApp = false, IsDisabled = false },
                new AndroidPackageSummary { PackageName = AndroidPackageName.Create("com.android.systemui"), BaseApkPath = "/system/priv-app/SystemUI/SystemUI.apk", IsSystemApp = true, IsDisabled = false },
                new AndroidPackageSummary { PackageName = AndroidPackageName.Create("com.vendor.demo"), BaseApkPath = "/product/app/Demo/Demo.apk", IsSystemApp = true, IsDisabled = true },
            ];
            return Task.FromResult(Result<IReadOnlyList<AndroidPackageSummary>>.Success(pkgs));
        }

        public Task<Result<AndroidPackageDetails>> GetPackageDetailsAsync(string serial, AndroidPackageName packageName, CancellationToken cancellationToken = default)
        {
            if (FailDetailsWithException is not null)
            {
                return Task.FromException<Result<AndroidPackageDetails>>(FailDetailsWithException);
            }

            return Task.FromResult(Result<AndroidPackageDetails>.Success(new AndroidPackageDetails
            {
                PackageName = packageName,
                VersionName = "3.1.4",
                VersionCode = 314,
                MinSdk = 26,
                TargetSdk = 34,
                InstallerPackage = "com.android.vending",
                PrimaryCpuAbi = "arm64-v8a",
                ApkSigningVersion = "3",
                BaseApkSizeBytes = 12_500_000,
                BaseApkPath = $"/data/app/{packageName.Value}/base.apk",
                ApkPaths = [$"/data/app/{packageName.Value}/base.apk"],
                RequestedPermissions = ["android.permission.INTERNET"],
                GrantedPermissions = ["android.permission.INTERNET"],
            }));
        }

        public Task<(OperationRecord Record, Result<string> Outcome)> InstallApksAsync(string serial, IReadOnlyList<string> localApkPaths, ApkInstallOptions? options = null, CancellationToken cancellationToken = default)
        {
            LastInstallOptions = options;
            InstalledBundles.Add(localApkPaths);
            return Task.FromResult((MakeOp(), Result<string>.Success("Success")));
        }

        public Task<(OperationRecord Record, Result Outcome)> UninstallPackageAsync(string serial, AndroidPackageSummary package, bool keepData = false, bool allowSystemUserUninstall = false, CancellationToken cancellationToken = default)
        {
            Uninstalled.Add(package.PackageName.Value);
            return Task.FromResult((MakeOp(), Result.Success()));
        }

        public Task<(OperationRecord Record, Result Outcome)> SetPackageEnabledAsync(string serial, AndroidPackageSummary package, bool enabled, bool allowSystemModification = false, CancellationToken cancellationToken = default)
        {
            EnabledToggles.Add((package.PackageName.Value, enabled));
            return Task.FromResult((MakeOp(), Result.Success()));
        }

        public Task<(OperationRecord Record, Result Outcome)> ForceStopPackageAsync(string serial, AndroidPackageName packageName, CancellationToken cancellationToken = default)
        {
            ForceStopped.Add(packageName.Value);
            return Task.FromResult((MakeOp(), Result.Success()));
        }

        public Task<(OperationRecord Record, Result Outcome)> LaunchPackageAsync(string serial, AndroidPackageSummary package, CancellationToken cancellationToken = default)
        {
            Launched.Add(package.PackageName.Value);
            return Task.FromResult((MakeOp(), Result.Success()));
        }

        public Task<(OperationRecord Record, Result<string> Outcome)> ExportApkAsync(string serial, AndroidPackageSummary package, string hostDestinationDirectory, CancellationToken cancellationToken = default)
        {
            ExportedPackages.Add(package.PackageName.Value);
            return Task.FromResult((MakeOp(), Result<string>.Success(Path.Combine(hostDestinationDirectory, $"{package.PackageName.Value}.apk"))));
        }

        public Task<(OperationRecord Record, Result Outcome)> ClearPackageDataAsync(string serial, AndroidPackageSummary package, bool allowSystemModification = false, CancellationToken cancellationToken = default)
        {
            ClearedData.Add(package.PackageName.Value);
            return Task.FromResult((MakeOp(), Result.Success()));
        }

        public Task<(OperationRecord Record, Result Outcome)> SetPackagePermissionAsync(string serial, AndroidPackageSummary package, string permissionName, bool grant, CancellationToken cancellationToken = default)
        {
            PermissionChanges.Add((package.PackageName.Value, permissionName, grant));
            return Task.FromResult((MakeOp(), Result.Success()));
        }

        public Task<(OperationRecord Record, Result Outcome)> RestoreSystemPackageAsync(string serial, AndroidPackageName packageName, bool allowSystemModification = false, CancellationToken cancellationToken = default)
        {
            Restored.Add(packageName.Value);
            return Task.FromResult((MakeOp(), Result.Success()));
        }

        public Task<Result<IReadOnlyList<PackageAppOpEntry>>> GetPackageAppOpsAsync(string serial, AndroidPackageName packageName, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<PackageAppOpEntry>>.Success([new PackageAppOpEntry("FINE_LOCATION", "allow", null)]));

        private static OperationRecord MakeOp() => new()
        {
            Id = Guid.NewGuid(),
            Name = "Stub",
            Category = OperationCategory.Applications,
            Risk = RiskLevel.Low,
            State = OperationState.Completed,
            CreatedAt = DateTimeOffset.UtcNow,
        };
    }

    private sealed class FakeLocalApkInspector : ILocalApkInspector
    {
        public Task<Result<LocalApkInspection>> InspectAsync(IReadOnlyList<string> sourcePaths, string? targetDeviceAbi = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<LocalApkInspection>.Success(new LocalApkInspection
            {
                SourcePaths = sourcePaths,
                Kind = LocalApkPackageKind.ApksBundle,
                DisplayTitle = "Bundle Demo",
                PackageName = "com.example.bundle",
                VersionName = "1.0.0",
                VersionCode = 10,
                MinSdk = 26,
                TargetSdk = 35,
                TotalSizeBytes = 1024 * 1024,
                DetectedAbis = ["arm64-v8a"],
                RequestedPermissions = ["android.permission.CAMERA"],
                Splits = [new LocalApkSplitEntry("base.apk", "base.apk", 1024 * 1024, "arm64-v8a", true)],
            }));
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }
}
