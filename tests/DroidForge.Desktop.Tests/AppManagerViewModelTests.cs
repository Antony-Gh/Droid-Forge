using Avalonia;
using Avalonia.Media;
using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;
using DroidForge.Desktop.ViewModels;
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
        for (var i = 0; i < 40 && !vm.VisiblePackages[0].HasIcon; i++)
        {
            await Task.Delay(10);
        }

        Assert.True(vm.VisiblePackages[0].HasIcon);
        Assert.False(vm.VisiblePackages[0].IsLoadingIcon);
        Assert.Contains(true, iconService.ObservedLoadingStates);

        // Selecting a user package loads rich details (size, ABI, signing, SDK) and enables actions
        vm.SelectedPackage = vm.VisiblePackages[0];
        for (var i = 0; i < 20 && vm.SelectedDetails is null; i++)
        {
            await Task.Delay(10);
        }

        Assert.NotNull(vm.SelectedDetails);
        Assert.Contains("3.1.4", vm.DetailsVersionDisplay, StringComparison.Ordinal);
        Assert.Equal("arm64-v8a", vm.DetailsCpuAbiDisplay);
        Assert.Contains("v3", vm.DetailsSigningDisplay, StringComparison.Ordinal);
        Assert.Contains("Android 14", vm.DetailsSdkDisplay, StringComparison.Ordinal);
        Assert.True(vm.CanOpenSelectedApp);
        Assert.True(vm.CanExportApk);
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

        for (var i = 0; i < 40 && !grok.HasIcon; i++)
        {
            await Task.Delay(10);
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
        private readonly AndroidDevice _device = new()
        {
            Serial = "DEV_A",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
        };
        public IReadOnlyList<AndroidDevice> Devices => [_device];
        public AndroidDevice? SelectedDevice => _device;
        public ConnectionState ConnectionState { get; } = new() { AdbTool = ToolInfo.NotChecked(ToolKind.Adb), FastbootTool = ToolInfo.NotChecked(ToolKind.Fastboot) };
        public IReadOnlyList<DeviceSession> Sessions => [];
        public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices => [];
        public event EventHandler? StateChanged { add { } remove { } }
        public void SelectDevice(string? serial) { }
        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<AndroidDevice>>.Success(Devices));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
    }

    private sealed class FakeAppManagerService : IAppManagerService
    {
        public List<IReadOnlyList<string>> InstalledBundles { get; } = [];
        public List<string> ExportedPackages { get; } = [];
        public List<string> ForceStopped { get; } = [];
        public List<string> Launched { get; } = [];
        public List<string> Uninstalled { get; } = [];
        public IReadOnlyList<AndroidPackageSummary>? PackagesOverride { get; set; }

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

        public Task<Result<AndroidPackageDetails>> GetPackageDetailsAsync(string serial, AndroidPackageName packageName, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AndroidPackageDetails>.Success(new AndroidPackageDetails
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

        public Task<(OperationRecord Record, Result<string> Outcome)> InstallApksAsync(string serial, IReadOnlyList<string> localApkPaths, ApkInstallOptions? options = null, CancellationToken cancellationToken = default)
        {
            InstalledBundles.Add(localApkPaths);
            return Task.FromResult((MakeOp(), Result<string>.Success("Success")));
        }

        public Task<(OperationRecord Record, Result Outcome)> UninstallPackageAsync(string serial, AndroidPackageSummary package, bool keepData = false, bool allowSystemUserUninstall = false, CancellationToken cancellationToken = default)
        {
            Uninstalled.Add(package.PackageName.Value);
            return Task.FromResult((MakeOp(), Result.Success()));
        }

        public Task<(OperationRecord Record, Result Outcome)> SetPackageEnabledAsync(string serial, AndroidPackageSummary package, bool enabled, bool allowSystemModification = false, CancellationToken cancellationToken = default) =>
            Task.FromResult((MakeOp(), Result.Success()));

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
}
