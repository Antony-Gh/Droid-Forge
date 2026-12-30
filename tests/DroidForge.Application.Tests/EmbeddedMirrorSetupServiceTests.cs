using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using Xunit;

namespace DroidForge.Application.Tests;

public sealed class EmbeddedMirrorSetupServiceTests
{
    private static readonly string SampleSha = new('A', 64);

    [Fact]
    public async Task InspectAndInstallAndPinLocalApk_AutoDiscoversInstallsPinsAndVerifiesCompanion()
    {
        var settings = new FakeSettingsService();
        var verifier = new FakeCompanionVerificationService();
        var appManager = new FakeAppManagerService();
        var localPath = Path.Combine(Path.GetTempPath(), "app-release.apk");
        var apkInspector = new FakeLocalApkInspector(new LocalApkInspection
        {
            SourcePaths = [localPath],
            Kind = LocalApkPackageKind.SingleApk,
            DisplayTitle = "DroidForge Companion",
            PackageName = "com.droidforge.companion",
            VersionCode = 3,
            VersionName = "4.0.0",
            Signing = new LocalApkSigningSummary("APK Sig v2", "CN=DroidForge", "CN=DroidForge", SampleSha, null, null),
        });
        var locator = new FakeCompanionApkLocator([new CompanionApkCandidate(localPath, true, "Gradle R8 Release Build")]);
        var ffmpeg = new FakeFfmpegToolManager(true, "/usr/bin/ffmpeg");

        var sut = new EmbeddedMirrorSetupService(
            new FakeDeviceRegistry(),
            settings,
            verifier,
            appManager,
            apkInspector,
            ffmpeg,
            locator);

        // Before install: discovers local APK and proposes InstallAndPinLocalApk
        verifier.OnInspect = (_, _) => Result<CompanionVerificationResult>.Success(
            new CompanionVerificationResult(CompanionVerificationState.NotInstalled, CompanionVerificationSource.None, "Not installed", []));

        var preflight = await sut.InspectPrerequisitesAsync("DEV01");
        Assert.True(preflight.IsSuccess);
        Assert.Equal(EmbeddedMirrorSetupAction.InstallAndPinLocalApk, preflight.Value.Action);
        Assert.Equal(localPath, preflight.Value.LocalApkCandidate?.FilePath);
        Assert.Equal(SampleSha, preflight.Value.ProposedProfile?.ExpectedSignerSha256);

        // User confirms -> installs APK, pins SHA-256 in settings, and verifies
        verifier.OnInspect = (_, profile) => Result<CompanionVerificationResult>.Success(
            new CompanionVerificationResult(
                string.Equals(profile?.ExpectedSignerSha256, SampleSha, StringComparison.OrdinalIgnoreCase)
                    ? CompanionVerificationState.Verified
                    : CompanionVerificationState.PartiallyVerified,
                CompanionVerificationSource.DumpsysSignatures,
                "Verified",
                [],
                InstalledVersionCode: 3,
                InstalledVersionName: "4.0.0",
                ObservedSignerSha256: SampleSha));

        var installPinRes = await sut.InstallAndPinCompanionAsync("DEV01", localPath);
        Assert.True(installPinRes.IsSuccess);
        Assert.Equal(CompanionVerificationState.Verified, installPinRes.Value.State);
        Assert.Single(appManager.InstalledApks);
        Assert.Equal(localPath, appManager.InstalledApks[0]);
        Assert.Equal("com.droidforge.companion", settings.Current.CompanionProfile?.PackageName);
        Assert.Equal(SampleSha, settings.Current.CompanionProfile?.ExpectedSignerSha256);
        Assert.Equal(3L, settings.Current.CompanionProfile?.MinVersionCode);

        // Second preflight now reports Ready!
        var readyPreflight = await sut.InspectPrerequisitesAsync("DEV01");
        Assert.True(readyPreflight.IsSuccess);
        Assert.Equal(EmbeddedMirrorSetupAction.Ready, readyPreflight.Value.Action);
    }

    [Fact]
    public async Task PinInstalledCompanionAsync_PinsObservedSha256WhenAlreadyInstalledOnDevice()
    {
        var settings = new FakeSettingsService();
        var verifier = new FakeCompanionVerificationService
        {
            OnInspect = (_, profile) => Result<CompanionVerificationResult>.Success(
                new CompanionVerificationResult(
                    string.Equals(profile?.ExpectedSignerSha256, SampleSha, StringComparison.OrdinalIgnoreCase)
                        ? CompanionVerificationState.Verified
                        : CompanionVerificationState.PartiallyVerified,
                    CompanionVerificationSource.DumpsysSignatures,
                    "Installed",
                    [],
                    InstalledVersionCode: 3,
                    InstalledVersionName: "4.0.0",
                    ObservedSignerSha256: SampleSha)),
        };

        var sut = new EmbeddedMirrorSetupService(
            new FakeDeviceRegistry(),
            settings,
            verifier,
            new FakeAppManagerService(),
            new FakeLocalApkInspector(null),
            new FakeFfmpegToolManager(false, null),
            new FakeCompanionApkLocator([]));

        var preflight = await sut.InspectPrerequisitesAsync("DEV01");
        Assert.True(preflight.IsSuccess);
        Assert.Equal(EmbeddedMirrorSetupAction.PinAlreadyInstalled, preflight.Value.Action);
        Assert.Equal(SampleSha, preflight.Value.ProposedProfile?.ExpectedSignerSha256);

        var pinRes = await sut.PinInstalledCompanionAsync("DEV01");
        Assert.True(pinRes.IsSuccess);
        Assert.Equal(CompanionVerificationState.Verified, pinRes.Value.State);
        Assert.Equal(SampleSha, settings.Current.CompanionProfile?.ExpectedSignerSha256);

        // Now only FFmpeg is missing
        var afterPin = await sut.InspectPrerequisitesAsync("DEV01");
        Assert.True(afterPin.IsSuccess);
        Assert.Equal(EmbeddedMirrorSetupAction.FfmpegMissing, afterPin.Value.Action);
    }

    [Fact]
    public async Task InspectPrerequisitesAsync_WhenVerifiedCompanionIsOlderThanLocalApk_PicksHighestVersionAndProposesUpgrade()
    {
        var settings = new FakeSettingsService();
        await settings.UpdateAsync(settings.Current with
        {
            CompanionProfile = new CompanionHelperProfile
            {
                DisplayName = "DroidForge Companion",
                PackageName = "com.droidforge.companion",
                ExpectedSignerSha256 = SampleSha,
                MinVersionCode = 3,
                AllowBaseApkPullFallback = true,
            },
        });

        var verifier = new FakeCompanionVerificationService
        {
            OnInspect = (_, _) => Result<CompanionVerificationResult>.Success(
                new CompanionVerificationResult(
                    CompanionVerificationState.Verified,
                    CompanionVerificationSource.DumpsysSignatures,
                    "Verified",
                    [],
                    InstalledVersionCode: 3,
                    InstalledVersionName: "4.0.0",
                    ObservedSignerSha256: SampleSha)),
        };

        var olderPath = Path.Combine(Path.GetTempPath(), "DroidForgeCompanion-5.0.0-release.apk");
        var latestPath = Path.Combine(Path.GetTempPath(), "DroidForgeCompanion-7.10.0-release.apk");
        var apkInspector = new FakeLocalApkInspectorByPath(new Dictionary<string, LocalApkInspection>(StringComparer.OrdinalIgnoreCase)
        {
            [olderPath] = new()
            {
                SourcePaths = [olderPath],
                Kind = LocalApkPackageKind.SingleApk,
                DisplayTitle = "DroidForge Companion",
                PackageName = "com.droidforge.companion",
                VersionCode = 50000,
                VersionName = "5.0.0",
                Signing = new LocalApkSigningSummary("APK Sig v2", "CN=DroidForge", "CN=DroidForge", SampleSha, null, null),
            },
            [latestPath] = new()
            {
                SourcePaths = [latestPath],
                Kind = LocalApkPackageKind.SingleApk,
                DisplayTitle = "DroidForge Companion",
                PackageName = "com.droidforge.companion",
                VersionCode = 71000,
                VersionName = "7.10.0",
                Signing = new LocalApkSigningSummary("APK Sig v2", "CN=DroidForge", "CN=DroidForge", SampleSha, null, null),
            },
        });

        var sut = new EmbeddedMirrorSetupService(
            new FakeDeviceRegistry(),
            settings,
            verifier,
            new FakeAppManagerService(),
            apkInspector,
            new FakeFfmpegToolManager(true, "/usr/bin/ffmpeg"),
            new FakeCompanionApkLocator(
            [
                new CompanionApkCandidate(olderPath, true, "Packaged Tools Companion Folder"),
                new CompanionApkCandidate(latestPath, true, "User Data Tools Folder"),
            ]));

        var preflight = await sut.InspectPrerequisitesAsync("DEV01");
        Assert.True(preflight.IsSuccess);
        Assert.Equal(EmbeddedMirrorSetupAction.UpgradeAndPinLocalApk, preflight.Value.Action);
        Assert.Equal(latestPath, preflight.Value.LocalApkCandidate?.FilePath);
        Assert.Equal(71000L, preflight.Value.ProposedProfile?.MinVersionCode);
    }

    [Fact]
    public async Task InspectPrerequisitesAsync_RequestsPickCompanionApk_WhenNotOnDeviceOrHost()
    {
        var verifier = new FakeCompanionVerificationService
        {
            OnInspect = (_, _) => Result<CompanionVerificationResult>.Success(
                new CompanionVerificationResult(CompanionVerificationState.NotInstalled, CompanionVerificationSource.None, "Missing", [])),
        };

        var sut = new EmbeddedMirrorSetupService(
            new FakeDeviceRegistry(),
            new FakeSettingsService(),
            verifier,
            new FakeAppManagerService(),
            new FakeLocalApkInspector(null),
            new FakeFfmpegToolManager(true, "C:\\ffmpeg\\bin\\ffmpeg.exe"),
            new FakeCompanionApkLocator([]));

        var res = await sut.InspectPrerequisitesAsync("DEV01");
        Assert.True(res.IsSuccess);
        Assert.Equal(EmbeddedMirrorSetupAction.PickCompanionApk, res.Value.Action);
    }

    private sealed class FakeDeviceRegistry : IDeviceRegistry
    {
        private readonly AndroidDevice _device = new()
        {
            Serial = "DEV01",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
        };

        public IReadOnlyList<AndroidDevice> Devices => [_device];
        public AndroidDevice? SelectedDevice => _device;
        public ConnectionState ConnectionState => new();
        public IReadOnlyList<DeviceSession> Sessions => [];
        public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices => [];
        public event EventHandler? StateChanged { add { } remove { } }
        public void SelectDevice(string? serial) { }
        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AndroidDevice>>.Success(Devices));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
    }

    private sealed class FakeSettingsService : ISettingsService
    {
        public AppSettings Current { get; private set; } = new();
        public event EventHandler<AppSettings>? SettingsChanged;
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<Result> UpdateAsync(AppSettings updated, CancellationToken cancellationToken = default)
        {
            Current = updated;
            SettingsChanged?.Invoke(this, updated);
            return Task.FromResult(Result.Success());
        }
    }

    private sealed class FakeCompanionVerificationService : ICompanionVerificationService
    {
        public Func<string, CompanionHelperProfile?, Result<CompanionVerificationResult>>? OnInspect { get; set; }

        public Task<Result<CompanionVerificationResult>> InspectCompanionAsync(
            string serial,
            CompanionHelperProfile? profile,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(OnInspect?.Invoke(serial, profile)
                ?? Result<CompanionVerificationResult>.Success(new CompanionVerificationResult(CompanionVerificationState.NotConfigured, CompanionVerificationSource.None, "None", [])));
    }

    private sealed class FakeAppManagerService : IAppManagerService
    {
        public List<string> InstalledApks { get; } = [];

        public Task<Result<IReadOnlyList<AndroidPackageSummary>>> ListPackagesAsync(string serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AndroidPackageSummary>>.Success([]));

        public Task<Result<AndroidPackageDetails>> GetPackageDetailsAsync(string serial, AndroidPackageName packageName, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AndroidPackageDetails>.Failure(ErrorCode.ToolNotFound, "Missing"));

        public Task<(OperationRecord Record, Result<string> Outcome)> InstallApksAsync(string serial, IReadOnlyList<string> localApkPaths, ApkInstallOptions? options = null, CancellationToken cancellationToken = default)
        {
            InstalledApks.AddRange(localApkPaths);
            return Task.FromResult((new OperationRecord
            {
                Id = Guid.NewGuid(),
                Name = "Install",
                Category = OperationCategory.Applications,
                Risk = RiskLevel.Low,
                DeviceSerial = serial,
                State = OperationState.Completed,
                CreatedAt = DateTimeOffset.UtcNow,
            }, Result<string>.Success("Installed")));
        }

        public Task<(OperationRecord Record, Result Outcome)> UninstallPackageAsync(string serial, AndroidPackageSummary package, bool keepData = false, bool allowSystemUserUninstall = false, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(OperationRecord Record, Result Outcome)> SetPackageEnabledAsync(string serial, AndroidPackageSummary package, bool enabled, bool allowSystemModification = false, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(OperationRecord Record, Result Outcome)> ForceStopPackageAsync(string serial, AndroidPackageName packageName, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(OperationRecord Record, Result<string> Outcome)> ExportApkAsync(string serial, AndroidPackageSummary package, string hostDestinationDirectory, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeLocalApkInspector(LocalApkInspection? inspection) : ILocalApkInspector
    {
        public Task<Result<LocalApkInspection>> InspectAsync(IReadOnlyList<string> sourcePaths, string? targetDeviceAbi = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(inspection is null
                ? Result<LocalApkInspection>.Failure(ErrorCode.ToolNotFound, "No APK")
                : Result<LocalApkInspection>.Success(inspection));
    }

    private sealed class FakeLocalApkInspectorByPath(IReadOnlyDictionary<string, LocalApkInspection> map) : ILocalApkInspector
    {
        public Task<Result<LocalApkInspection>> InspectAsync(IReadOnlyList<string> sourcePaths, string? targetDeviceAbi = null, CancellationToken cancellationToken = default)
        {
            var path = sourcePaths.FirstOrDefault() ?? string.Empty;
            return Task.FromResult(map.TryGetValue(path, out var inspection)
                ? Result<LocalApkInspection>.Success(inspection)
                : Result<LocalApkInspection>.Failure(ErrorCode.ToolNotFound, "No APK"));
        }
    }

    private sealed class FakeCompanionApkLocator(IReadOnlyList<CompanionApkCandidate> candidates) : ICompanionApkLocator
    {
        public IReadOnlyList<CompanionApkCandidate> DiscoverLocalApks() => candidates;
    }

    private sealed class FakeFfmpegToolManager(bool available, string? exePath) : IFfmpegToolManager
    {
        public string InstallDirectory => Path.Combine(Path.GetTempPath(), "ffmpeg-stub");
        public FfmpegStatusInfo DetectInstalled() => new(available, exePath, available ? "Installed" : "Missing");
        public Task<Result<FfmpegStatusInfo>> DownloadAndInstallAsync(bool lgplLicenseAccepted, FfmpegReleaseDescriptor release, IProgress<string>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<FfmpegStatusInfo>.Failure(ErrorCode.CommandFailed, "Not used"));
    }
}
