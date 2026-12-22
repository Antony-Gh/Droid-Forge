using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using DroidForge.Application.Validators;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Protocols;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using DroidForge.Desktop.Localization;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;
using DroidForge.Desktop.ViewModels;
using DroidForge.Platform.Abstractions;
using Xunit;

namespace DroidForge.Desktop.Tests;

public sealed class OptionCManagementUiTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "droidforge-optc-ui-" + Guid.NewGuid().ToString("N"));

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
    public async Task SettingsViewModel_InstallsVerifiedLgplFfmpegAndPinsLocalCompanionApk()
    {
        var settings = new InMemorySettingsService();
        var ffmpeg = new StubFfmpegToolManager(_tempDir);
        var sha = new string('b', 64);
        var apkInspector = new StubLocalApkInspector(new LocalApkInspection
        {
            SourcePaths = ["/tmp/companion-release.apk"],
            Kind = LocalApkPackageKind.SingleApk,
            DisplayTitle = "DroidForge Companion",
            PackageName = "com.droidforge.companion",
            VersionCode = 3,
            VersionName = "4.0.0",
            Signing = new LocalApkSigningSummary("APK Sig v2", "CN=DroidForge", "CN=DroidForge", sha, null, null),
        });
        var workspace = new WorkspaceContext();

        using var vm = new SettingsViewModel(
            settings,
            new StubMaintenanceService(),
            new StubPlatformService(_tempDir),
            workspace,
            runtimeStoragePaths: null,
            dispatcher: new ImmediateDispatcher(),
            ffmpegToolManager: ffmpeg,
            localApkInspector: apkInspector,
            filePicker: new FixedFilePicker("/tmp/companion-release.apk"));

        Assert.False(vm.IsFfmpegInstalled);
        Assert.True(vm.CanInstallFfmpeg);
        Assert.True(vm.CanPinCompanionFromApk);

        // Declining LGPL consent rejects download cleanly
        vm.FfmpegDownloadUrl = "https://example.invalid/ffmpeg-lgpl.zip";
        vm.FfmpegSha256Hex = new string('a', 64);
        vm.FfmpegLgplAccepted = false;
        await vm.InstallFfmpegCommand.ExecuteAsync(null);
        Assert.False(vm.IsFfmpegInstalled);
        Assert.True(vm.HasValidationError);

        // Accepting LGPL consent installs verified binary and updates status
        vm.FfmpegLgplAccepted = true;
        await vm.InstallFfmpegCommand.ExecuteAsync(null);
        Assert.True(vm.IsFfmpegInstalled);
        Assert.False(vm.HasValidationError);
        Assert.Contains("Managed LGPL FFmpeg", vm.FfmpegStatusText, StringComparison.OrdinalIgnoreCase);

        // Pin signer from local APK & persist
        await vm.PinCompanionFromApkCommand.ExecuteAsync(null);
        Assert.Equal("com.droidforge.companion", vm.CompanionPackageName);
        Assert.Equal(sha, vm.CompanionExpectedSha256);
        Assert.Equal("3", vm.CompanionMinVersionCodeText);
        Assert.True(vm.CompanionAllowBaseApkPullFallback);

        await vm.SaveSettingsCommand.ExecuteAsync(null);
        Assert.Equal("com.droidforge.companion", settings.Current.CompanionProfile?.PackageName);
        Assert.Equal(sha.ToUpperInvariant(), settings.Current.CompanionProfile?.ExpectedSignerSha256);
    }

    [Fact]
    public async Task ConnectionCenterViewModel_InstallsLocalCompanionApkPinsSignerAndVerifies()
    {
        var usbDevice = new AndroidDevice
        {
            Serial = "PIX9APK",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
        };
        var sha = new string('c', 64);
        var apkInspector = new StubLocalApkInspector(new LocalApkInspection
        {
            SourcePaths = ["/tmp/DroidForgeCompanion-release.apk"],
            Kind = LocalApkPackageKind.SingleApk,
            DisplayTitle = "DroidForge Companion",
            PackageName = "com.droidforge.companion",
            VersionCode = 3,
            Signing = new LocalApkSigningSummary("APK Sig v2", "CN=DroidForge", "CN=DroidForge", sha, null, null),
        });
        var appManager = new StubAppManagerService();
        var settings = new InMemorySettingsService();
        var companionSvc = new StubCompanionVerifier();

        using var vm = new ConnectionCenterViewModel(
            new StubDeviceRegistry([usbDevice]),
            new StubMaintenanceService(),
            new DiagnosticsService(),
            new StubPlatformService(_tempDir),
            new WorkspaceContext(),
            new ImmediateDispatcher(),
            new DeviceQuirkAdvisor(),
            platformToolsDownloader: null,
            confirmationService: new ApproveAllConfirmationService(),
            companionService: companionSvc,
            settingsService: settings,
            appManagerService: appManager,
            localApkInspector: apkInspector,
            filePicker: new FixedFilePicker("/tmp/DroidForgeCompanion-release.apk"));

        Assert.True(vm.CanInstallCompanionApk);
        await vm.InstallCompanionApkCommand.ExecuteAsync(null);

        Assert.Single(appManager.InstalledBatches);
        Assert.Equal("/tmp/DroidForgeCompanion-release.apk", appManager.InstalledBatches[0][0]);
        Assert.Equal("com.droidforge.companion", settings.Current.CompanionProfile?.PackageName);
        Assert.Equal(sha.ToUpperInvariant(), settings.Current.CompanionProfile?.ExpectedSignerSha256);
        Assert.Equal("Verified", vm.CompanionStatusBadge);
    }

    [Fact]
    public async Task LocalizationSatelliteResxPacks_ResolveSpanishFrenchGermanArabic_AndPersistUiLanguage()
    {
        var previous = Strings.Culture;
        try
        {
            Assert.Equal("Modo Avanzado", Strings.Get("ModeAdvanced", System.Globalization.CultureInfo.GetCultureInfo("es")));
            Assert.Equal("Mode Avancé", Strings.Get("ModeAdvanced", System.Globalization.CultureInfo.GetCultureInfo("fr")));
            Assert.Equal("Erweiterter Modus", Strings.Get("ModeAdvanced", System.Globalization.CultureInfo.GetCultureInfo("de")));
            Assert.Equal("الوضع المتقدم", Strings.Get("ModeAdvanced", System.Globalization.CultureInfo.GetCultureInfo("ar")));

            var settings = new InMemorySettingsService();
            using var vm = new SettingsViewModel(
                settings,
                new StubMaintenanceService(),
                new StubPlatformService(_tempDir),
                new WorkspaceContext());

            vm.SelectedUiLanguage = vm.AvailableUiLanguages.First(l => l.Code == "es");
            await vm.SaveSettingsCommand.ExecuteAsync(null);
            Assert.Equal("es", settings.Current.UiLanguageCode);
            Assert.Equal("es", Strings.Culture?.Name);
        }
        finally
        {
            Strings.Culture = previous;
        }
    }

    [Fact]
    public async Task SettingsViewModel_AutoPinCompanion_DiscoversLocalApkWithoutFilePicker()
    {
        var settings = new InMemorySettingsService();
        var sha = new string('d', 64).ToUpperInvariant();
        var apkPath = Path.Combine(_tempDir, "app-release.apk");
        var apkInspector = new StubLocalApkInspector(new LocalApkInspection
        {
            SourcePaths = [apkPath],
            Kind = LocalApkPackageKind.SingleApk,
            DisplayTitle = "DroidForge Companion",
            PackageName = "com.droidforge.companion",
            VersionCode = 3,
            VersionName = "4.0.0",
            Signing = new LocalApkSigningSummary("APK Sig v2", "CN=DroidForge", "CN=DroidForge", sha, null, null),
        });
        var locator = new StubCompanionApkLocator([new CompanionApkCandidate(apkPath, true, "Gradle R8 Release Build")]);

        using var vm = new SettingsViewModel(
            settings,
            new StubMaintenanceService(),
            new StubPlatformService(_tempDir),
            new WorkspaceContext(),
            dispatcher: new ImmediateDispatcher(),
            localApkInspector: apkInspector,
            companionApkLocator: locator);

        Assert.True(vm.CanAutoPinCompanion);
        await vm.AutoPinCompanionCommand.ExecuteAsync(null);

        Assert.Equal("com.droidforge.companion", vm.CompanionPackageName);
        Assert.Equal(sha, vm.CompanionExpectedSha256);
        Assert.Equal("3", vm.CompanionMinVersionCodeText);
    }

    [Fact]
    public async Task ConnectionCenterViewModel_AutoSetupCompanion_PinsInstalledPackageWithoutFilePicker()
    {
        var usbDevice = new AndroidDevice
        {
            Serial = "PIX9AUTO",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
        };
        var sha = new string('e', 64).ToUpperInvariant();
        var setup = new StubEmbeddedMirrorSetupService(
            new EmbeddedMirrorPreflightResult(
                EmbeddedMirrorSetupAction.PinAlreadyInstalled,
                true,
                new FfmpegStatusInfo(true, "/usr/bin/ffmpeg", "Host"),
                new CompanionVerificationResult(CompanionVerificationState.PartiallyVerified, CompanionVerificationSource.DumpsysSignatures, "Unpinned", [], 3, "4.0.0", sha),
                null,
                null,
                new CompanionHelperProfile { DisplayName = "DroidForge Companion", PackageName = "com.droidforge.companion", ExpectedSignerSha256 = sha, MinVersionCode = 3, AllowBaseApkPullFallback = true },
                "Installed companion ready to pin."),
            new CompanionVerificationResult(CompanionVerificationState.Verified, CompanionVerificationSource.DumpsysSignatures, "Verified pinned signer.", [$"SHA-256: {sha}"], 3, "4.0.0", sha));

        using var vm = new ConnectionCenterViewModel(
            new StubDeviceRegistry([usbDevice]),
            new StubMaintenanceService(),
            new DiagnosticsService(),
            new StubPlatformService(_tempDir),
            new WorkspaceContext(),
            new ImmediateDispatcher(),
            new DeviceQuirkAdvisor(),
            confirmationService: new ApproveAllConfirmationService(),
            companionService: new StubCompanionVerifier(),
            settingsService: new InMemorySettingsService(),
            embeddedMirrorSetupService: setup);

        Assert.True(vm.CanAutoSetupCompanion);
        await vm.AutoSetupCompanionCommand.ExecuteAsync(null);

        Assert.Equal(1, setup.PinCalls);
        Assert.Equal("Verified", vm.CompanionStatusBadge);
    }

    [Fact]
    public async Task DeviceManagerViewModel_StartEmbeddedMirror_AutoInstallsPinsCompanionAndStartsMirroring()
    {
        var usbDevice = new AndroidDevice
        {
            Serial = "PIX9MIR",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
        };
        var sha = new string('f', 64).ToUpperInvariant();
        var apkPath = Path.Combine(_tempDir, "app-release.apk");
        var setup = new StubEmbeddedMirrorSetupService(
            new EmbeddedMirrorPreflightResult(
                EmbeddedMirrorSetupAction.InstallAndPinLocalApk,
                true,
                new FfmpegStatusInfo(true, "/usr/bin/ffmpeg", "Host"),
                null,
                new CompanionApkCandidate(apkPath, true, "Gradle R8 Release Build"),
                new LocalApkInspection
                {
                    SourcePaths = [apkPath],
                    Kind = LocalApkPackageKind.SingleApk,
                    DisplayTitle = "DroidForge Companion",
                    PackageName = "com.droidforge.companion",
                    VersionCode = 3,
                    VersionName = "4.0.0",
                    Signing = new LocalApkSigningSummary("APK Sig v2", "CN=DroidForge", "CN=DroidForge", sha, null, null),
                },
                new CompanionHelperProfile { DisplayName = "DroidForge Companion", PackageName = "com.droidforge.companion", ExpectedSignerSha256 = sha, MinVersionCode = 3, AllowBaseApkPullFallback = true },
                "Ready to install & pin."),
            new CompanionVerificationResult(CompanionVerificationState.Verified, CompanionVerificationSource.DumpsysSignatures, "Verified", [], 3, "4.0.0", sha));

        var mirrorService = new StubCleanMirrorService { RequireCompanionSetupFirst = () => setup.InstallAndPinCalls == 0 };
        using var vm = new DeviceManagerViewModel(
            new StubDeviceRegistry([usbDevice]),
            new StubMaintenanceService(),
            new WorkspaceContext(),
            new ImmediateDispatcher(),
            cleanMirrorService: mirrorService,
            embeddedMirrorSetupService: setup,
            confirmationService: new ApproveAllConfirmationService());

        Assert.True(vm.CanStartEmbeddedMirror);
        await vm.StartEmbeddedMirrorCommand.ExecuteAsync(null);

        Assert.Equal(1, setup.InstallAndPinCalls);
        Assert.Equal(apkPath, setup.LastInstalledApkPath);
        Assert.Equal(2, mirrorService.StartCalls);
        Assert.True(vm.IsEmbeddedMirrorActive);
    }

    private sealed class StubCompanionApkLocator(IReadOnlyList<CompanionApkCandidate> candidates) : ICompanionApkLocator
    {
        public IReadOnlyList<CompanionApkCandidate> DiscoverLocalApks() => candidates;
    }

    private sealed class StubEmbeddedMirrorSetupService(
        EmbeddedMirrorPreflightResult firstPreflight,
        CompanionVerificationResult verifiedResult) : IEmbeddedMirrorSetupService
    {
        private bool _completed;
        public int InstallAndPinCalls { get; private set; }
        public int PinCalls { get; private set; }
        public string? LastInstalledApkPath { get; private set; }

        public Task<Result<EmbeddedMirrorPreflightResult>> InspectPrerequisitesAsync(string serial, CancellationToken cancellationToken = default)
        {
            if (!_completed)
            {
                return Task.FromResult(Result<EmbeddedMirrorPreflightResult>.Success(firstPreflight));
            }

            return Task.FromResult(Result<EmbeddedMirrorPreflightResult>.Success(new EmbeddedMirrorPreflightResult(
                EmbeddedMirrorSetupAction.Ready,
                firstPreflight.IsFfmpegReady,
                firstPreflight.FfmpegStatus,
                verifiedResult,
                firstPreflight.LocalApkCandidate,
                firstPreflight.LocalApkDetails,
                firstPreflight.ProposedProfile,
                "Ready.")));
        }

        public Task<Result<CompanionVerificationResult>> InstallAndPinCompanionAsync(string serial, string localApkPath, CancellationToken cancellationToken = default)
        {
            InstallAndPinCalls++;
            LastInstalledApkPath = localApkPath;
            _completed = true;
            return Task.FromResult(Result<CompanionVerificationResult>.Success(verifiedResult));
        }

        public Task<Result<CompanionVerificationResult>> PinInstalledCompanionAsync(string serial, CancellationToken cancellationToken = default)
        {
            PinCalls++;
            _completed = true;
            return Task.FromResult(Result<CompanionVerificationResult>.Success(verifiedResult));
        }
    }

    private sealed class StubCleanMirrorService : ICleanMirrorService
    {
        public Func<bool>? RequireCompanionSetupFirst { get; init; }
        public int StartCalls { get; private set; }
        public bool IsActive { get; private set; }
        public string? ActiveDeviceSerial { get; private set; }
        public MirrorAudioStatus AudioStatus => new(MirrorAudioState.Disabled, false, false, 1.0f, "Disabled");
        public bool IsAudioMuted { get; private set; }
        public float AudioVolume { get; private set; } = 1.0f;
        public event EventHandler<CleanMirrorFrameEventArgs>? FrameReceived { add { } remove { } }
        public event EventHandler<string>? SessionEnded { add { } remove { } }
        public event EventHandler<MirrorAudioStatus>? AudioStatusChanged { add { } remove { } }
        public FfmpegStatusInfo GetFfmpegStatus() => new(true, "/usr/bin/ffmpeg", "Host");
        public Task<Result<FfmpegStatusInfo>> InstallFfmpegAsync(
            bool lgplLicenseAccepted,
            FfmpegReleaseDescriptor release,
            IProgress<string>? progress = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<FfmpegStatusInfo>.Failure(ErrorCode.CommandFailed, "Not used"));
        public Task<Result> StartAsync(string serial, CleanMirrorStartOptions? options = null, CompanionHelperProfile? profileOverride = null, CancellationToken cancellationToken = default)
        {
            StartCalls++;
            if (RequireCompanionSetupFirst?.Invoke() == true)
            {
                return Task.FromResult(Result.Failure(ErrorCode.VerificationFailed, "Companion verification required."));
            }

            IsActive = true;
            ActiveDeviceSerial = serial;
            return Task.FromResult(Result.Success());
        }
        public Task<Result> SendControlAsync(MirrorControlMessage message, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
        public void SetAudioMuted(bool muted) => IsAudioMuted = muted;
        public void SetAudioVolume(float volume) => AudioVolume = volume;
        public Task StopAsync()
        {
            IsActive = false;
            return Task.CompletedTask;
        }
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ImmediateDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;
        public void Post(Action action) => action();
    }

    private sealed class FixedFilePicker(string path) : IHostFilePicker
    {
        public Task<string?> PickFileForUploadAsync(string title, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(path);
        public Task<string?> PickDestinationFolderAsync(string title, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);
    }

    private sealed class ApproveAllConfirmationService : IConfirmationService
    {
        public Task<bool> ConfirmAsync(ConfirmationRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    private sealed class InMemorySettingsService : ISettingsService
    {
        public AppSettings Current { get; private set; } = new();
        public event EventHandler<AppSettings>? SettingsChanged;
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<Result> UpdateAsync(AppSettings updated, CancellationToken cancellationToken = default)
        {
            var validation = SettingsValidator.Validate(updated);
            if (!validation.IsSuccess) return Task.FromResult(validation);
            Current = SettingsValidator.Normalize(updated);
            SettingsChanged?.Invoke(this, Current);
            return Task.FromResult(Result.Success());
        }
    }

    private sealed class StubFfmpegToolManager(string dir) : IFfmpegToolManager
    {
        private bool _installed;
        public string InstallDirectory => Path.Combine(dir, "tools", "ffmpeg");

        public FfmpegStatusInfo DetectInstalled() =>
            _installed
                ? new FfmpegStatusInfo(true, Path.Combine(InstallDirectory, "ffmpeg.exe"), "DroidForge Managed LGPL FFmpeg 7.1-lgpl")
                : new FfmpegStatusInfo(false, null, "Not installed");

        public Task<Result<FfmpegStatusInfo>> DownloadAndInstallAsync(
            bool lgplLicenseAccepted,
            FfmpegReleaseDescriptor release,
            IProgress<string>? progress = null,
            CancellationToken cancellationToken = default)
        {
            if (!lgplLicenseAccepted)
            {
                return Task.FromResult(Result<FfmpegStatusInfo>.Failure(ErrorCode.ConfirmationDeclined, "LGPL license consent is required."));
            }

            _installed = true;
            var status = DetectInstalled();
            progress?.Report("Verified SHA-256 and extracted.");
            return Task.FromResult(Result<FfmpegStatusInfo>.Success(status));
        }
    }

    private sealed class StubLocalApkInspector(LocalApkInspection inspection) : ILocalApkInspector
    {
        public Task<Result<LocalApkInspection>> InspectAsync(
            IReadOnlyList<string> sourcePaths,
            string? targetDeviceAbi = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<LocalApkInspection>.Success(inspection));
    }

    private sealed class StubCompanionVerifier : ICompanionVerificationService
    {
        public Task<Result<CompanionVerificationResult>> InspectCompanionAsync(
            string serial,
            CompanionHelperProfile? profile,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<CompanionVerificationResult>.Success(new CompanionVerificationResult(
                CompanionVerificationState.Verified,
                CompanionVerificationSource.DumpsysSignatures,
                "Verified pinned companion signer.",
                [$"Package: {profile?.PackageName}", $"SHA-256: {profile?.ExpectedSignerSha256}"],
                InstalledVersionCode: profile?.MinVersionCode,
                InstalledVersionName: "4.0.0",
                ObservedSignerSha256: profile?.ExpectedSignerSha256)));
    }

    private sealed class StubAppManagerService : IAppManagerService
    {
        public List<IReadOnlyList<string>> InstalledBatches { get; } = [];

        public Task<Result<IReadOnlyList<AndroidPackageSummary>>> ListPackagesAsync(string serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AndroidPackageSummary>>.Success([]));

        public Task<Result<AndroidPackageDetails>> GetPackageDetailsAsync(string serial, AndroidPackageName packageName, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(OperationRecord Record, Result<string> Outcome)> InstallApksAsync(
            string serial,
            IReadOnlyList<string> localApkPaths,
            ApkInstallOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            InstalledBatches.Add(localApkPaths);
            var rec = new OperationRecord
            {
                Id = Guid.NewGuid(),
                Name = "Install Companion APK",
                Category = OperationCategory.Applications,
                Risk = RiskLevel.Medium,
                DeviceSerial = serial,
                State = OperationState.Completed,
                CreatedAt = DateTimeOffset.UtcNow,
            };
            return Task.FromResult((rec, Result<string>.Success("Success")));
        }

        public Task<(OperationRecord Record, Result Outcome)> UninstallPackageAsync(string serial, AndroidPackageSummary package, bool keepData = false, bool allowSystemUserUninstall = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result Outcome)> SetPackageEnabledAsync(string serial, AndroidPackageSummary package, bool enabled, bool allowSystemModification = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result Outcome)> ForceStopPackageAsync(string serial, AndroidPackageName packageName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<string> Outcome)> ExportApkAsync(string serial, AndroidPackageSummary package, string hostDestinationDirectory, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class StubDeviceRegistry(IReadOnlyList<AndroidDevice> devices) : IDeviceRegistry
    {
        public IReadOnlyList<AndroidDevice> Devices => devices;
        public AndroidDevice? SelectedDevice => devices.FirstOrDefault();
        public ConnectionState ConnectionState => new()
        {
            AdbTool = new ToolInfo { Kind = ToolKind.Adb, Status = ToolStatus.Available, Path = "/usr/bin/adb", Version = "35.0.2" },
            FastbootTool = new ToolInfo { Kind = ToolKind.Fastboot, Status = ToolStatus.NotFound },
            ScrcpyTool = new ToolInfo { Kind = ToolKind.Scrcpy, Status = ToolStatus.NotFound },
        };
        public IReadOnlyList<DeviceSession> Sessions => [];
        public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices => [];
        public event EventHandler? StateChanged { add { } remove { } }
        public void SelectDevice(string? serial) { }
        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AndroidDevice>>.Success(devices));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
    }

    private sealed class StubMaintenanceService : IDeviceMaintenanceService
    {
        public Task<(OperationRecord Record, Result<IReadOnlyList<AndroidDevice>> Outcome)> ScanDevicesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<IReadOnlyList<ToolInfo>> Outcome)> RedetectToolsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult((MakeOp(), Result<IReadOnlyList<ToolInfo>>.Success([])));
        public Task<(OperationRecord Record, Result Outcome)> StartAdbServerAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result Outcome)> RestartAdbServerAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result Outcome)> RebootDeviceAsync(string serial, RebootMode mode, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<IReadOnlyList<MdnsWirelessService>> Outcome)> DiscoverWirelessServicesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<string> Outcome)> PairWirelessDeviceAsync(string endpointText, string pairingCodeText, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<string> Outcome)> ConnectWirelessDeviceAsync(string endpointText, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<string> Outcome)> DisconnectWirelessDeviceAsync(string endpointText, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        private static OperationRecord MakeOp() => new()
        {
            Id = Guid.NewGuid(),
            Name = "Maintenance",
            Category = OperationCategory.Maintenance,
            Risk = RiskLevel.Low,
            State = OperationState.Completed,
            CreatedAt = DateTimeOffset.UtcNow,
        };
    }

    private sealed class StubPlatformService(string dir) : IPlatformService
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
}
