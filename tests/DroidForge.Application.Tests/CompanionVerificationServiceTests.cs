using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using Xunit;

namespace DroidForge.Application.Tests;

public sealed class CompanionVerificationServiceTests
{
    private const string SampleSha256 = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string OtherSha256 = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";

    [Fact]
    public async Task InspectCompanionAsync_ReturnsNotConfigured_WhenProfileOmittedOrBlank()
    {
        var sut = CreateService(out _, out var sync);

        var res1 = await sut.InspectCompanionAsync("DEV1", null);
        Assert.True(res1.IsSuccess);
        Assert.Equal(CompanionVerificationState.NotConfigured, res1.Value.State);

        var res2 = await sut.InspectCompanionAsync("DEV1", new CompanionHelperProfile { DisplayName = "Optional Helper" });
        Assert.True(res2.IsSuccess);
        Assert.Equal(CompanionVerificationState.NotConfigured, res2.Value.State);
        Assert.Equal(0, sync.ReceiveCalls);
    }

    [Fact]
    public async Task InspectCompanionAsync_ReturnsNotInstalled_WhenPackageIsAbsent()
    {
        var sut = CreateService(out var packages, out _);
        packages.NextDetails = Result<AndroidPackageDetails>.Failure(ErrorCode.CommandFailed, "Package not found");

        var res = await sut.InspectCompanionAsync("DEV1", new CompanionHelperProfile
        {
            DisplayName = "Helper",
            PackageName = "org.example.helper",
            ExpectedSignerSha256 = SampleSha256,
        });

        Assert.True(res.IsSuccess);
        Assert.Equal(CompanionVerificationState.NotInstalled, res.Value.State);
    }

    [Fact]
    public async Task InspectCompanionAsync_ReturnsPartiallyVerified_WhenSignerIsNotPinned()
    {
        var sut = CreateService(out var packages, out var sync);
        packages.NextDetails = Result<AndroidPackageDetails>.Success(new AndroidPackageDetails
        {
            PackageName = AndroidPackageName.Create("org.example.helper"),
            VersionCode = 12,
            VersionName = "1.2.0",
            ApkSigningVersion = "v3",
        });

        var res = await sut.InspectCompanionAsync("DEV1", new CompanionHelperProfile
        {
            DisplayName = "Unpinned Helper",
            PackageName = "org.example.helper",
        });

        Assert.True(res.IsSuccess);
        Assert.Equal(CompanionVerificationState.PartiallyVerified, res.Value.State);
        Assert.Equal(CompanionVerificationSource.PackageMetadataOnly, res.Value.Source);
        Assert.Equal(0, sync.ReceiveCalls);
    }

    [Fact]
    public async Task InspectCompanionAsync_VerifiesViaDumpsysSignatures_WithoutPullingApk()
    {
        var sut = CreateService(out var packages, out var sync);
        packages.NextDetails = Result<AndroidPackageDetails>.Success(new AndroidPackageDetails
        {
            PackageName = AndroidPackageName.Create("org.example.helper"),
            VersionCode = 15,
            VersionName = "1.5.0",
            ApkSigningVersion = "v3",
            SigningCertSha256Digests = [SampleSha256],
        });

        var matchRes = await sut.InspectCompanionAsync("DEV1", new CompanionHelperProfile
        {
            PackageName = "org.example.helper",
            ExpectedSignerSha256 = SampleSha256,
            AllowBaseApkPullFallback = true,
        });
        Assert.True(matchRes.IsSuccess);
        Assert.Equal(CompanionVerificationState.Verified, matchRes.Value.State);
        Assert.Equal(CompanionVerificationSource.DumpsysSignatures, matchRes.Value.Source);
        Assert.Equal(0, sync.ReceiveCalls);

        var mismatchRes = await sut.InspectCompanionAsync("DEV1", new CompanionHelperProfile
        {
            PackageName = "org.example.helper",
            ExpectedSignerSha256 = OtherSha256,
        });
        Assert.True(mismatchRes.IsSuccess);
        Assert.Equal(CompanionVerificationState.Mismatch, mismatchRes.Value.State);
        Assert.Equal(SampleSha256, mismatchRes.Value.ObservedSignerSha256);
    }

    [Fact]
    public async Task InspectCompanionAsync_ReportsUnverifiable_WhenDumpsysLacksCertAndFallbackIsDisabled()
    {
        var sut = CreateService(out var packages, out var sync);
        packages.NextDetails = Result<AndroidPackageDetails>.Success(new AndroidPackageDetails
        {
            PackageName = AndroidPackageName.Create("org.example.helper"),
            VersionCode = 15,
            BaseApkPath = "/data/app/org.example.helper/base.apk",
        });

        var res = await sut.InspectCompanionAsync("DEV1", new CompanionHelperProfile
        {
            PackageName = "org.example.helper",
            ExpectedSignerSha256 = SampleSha256,
            AllowBaseApkPullFallback = false,
        });

        Assert.True(res.IsSuccess);
        Assert.Equal(CompanionVerificationState.Unverifiable, res.Value.State);
        Assert.Equal(CompanionVerificationSource.PackageMetadataOnly, res.Value.Source);
        Assert.Equal(0, sync.ReceiveCalls);
    }

    [Fact]
    public async Task InspectCompanionAsync_UsesOptInBaseApkPull_WhenDumpsysLacksCertBytes()
    {
        var sut = CreateService(out var packages, out var sync, out var inspector);
        packages.NextDetails = Result<AndroidPackageDetails>.Success(new AndroidPackageDetails
        {
            PackageName = AndroidPackageName.Create("org.example.helper"),
            VersionCode = 20,
            VersionName = "2.0.0",
            BaseApkPath = "/data/app/org.example.helper/base.apk",
        });
        inspector.NextFingerprint = SampleSha256;

        var res = await sut.InspectCompanionAsync("DEV1", new CompanionHelperProfile
        {
            DisplayName = "Helper",
            PackageName = "org.example.helper",
            ExpectedSignerSha256 = SampleSha256,
            AllowBaseApkPullFallback = true,
        });

        Assert.True(res.IsSuccess);
        Assert.Equal(1, sync.ReceiveCalls);
        Assert.Equal(CompanionVerificationState.Verified, res.Value.State);
        Assert.Equal(CompanionVerificationSource.PulledBaseApk, res.Value.Source);
        Assert.Equal(SampleSha256, res.Value.ObservedSignerSha256);
        Assert.NotNull(inspector.LastInspectedPath);
        Assert.False(File.Exists(inspector.LastInspectedPath));
    }

    [Fact]
    public async Task InspectCompanionAsync_ReportsUnverifiable_WhenBaseApkPullFails()
    {
        var sut = CreateService(out var packages, out var sync);
        packages.NextDetails = Result<AndroidPackageDetails>.Success(new AndroidPackageDetails
        {
            PackageName = AndroidPackageName.Create("org.example.helper"),
            VersionCode = 20,
            BaseApkPath = "/data/app/org.example.helper/base.apk",
        });
        sync.NextReceiveResult = Result<long>.Failure(ErrorCode.PermissionDenied, "Pull denied");

        var res = await sut.InspectCompanionAsync("DEV1", new CompanionHelperProfile
        {
            PackageName = "org.example.helper",
            ExpectedSignerSha256 = SampleSha256,
            AllowBaseApkPullFallback = true,
        });

        Assert.True(res.IsSuccess);
        Assert.Equal(CompanionVerificationState.Unverifiable, res.Value.State);
        Assert.Equal(1, sync.ReceiveCalls);
    }

    [Fact]
    public async Task InspectCompanionAsync_ReturnsMismatch_WhenVersionCodeIsBelowMinimum()
    {
        var sut = CreateService(out var packages, out _);
        packages.NextDetails = Result<AndroidPackageDetails>.Success(new AndroidPackageDetails
        {
            PackageName = AndroidPackageName.Create("org.example.helper"),
            VersionCode = 5,
            VersionName = "0.5.0",
            SigningCertSha256Digests = [SampleSha256],
        });

        var res = await sut.InspectCompanionAsync("DEV1", new CompanionHelperProfile
        {
            PackageName = "org.example.helper",
            MinVersionCode = 10,
            ExpectedSignerSha256 = SampleSha256,
        });

        Assert.True(res.IsSuccess);
        Assert.Equal(CompanionVerificationState.Mismatch, res.Value.State);
    }

    [Fact]
    public async Task InspectCompanionAsync_ValidatesInputsDeviceStateAndPulledApkMismatchOrMissingCert()
    {
        var sut = CreateService(out var packages, out var sync, out var inspector);

        var badPkg = await sut.InspectCompanionAsync("DEV1", new CompanionHelperProfile { PackageName = "not a pkg" });
        Assert.False(badPkg.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, badPkg.Error.Code);

        var badFp = await sut.InspectCompanionAsync("DEV1", new CompanionHelperProfile
        {
            PackageName = "org.example.helper",
            ExpectedSignerSha256 = "1234",
        });
        Assert.False(badFp.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, badFp.Error.Code);

        var missingDev = await sut.InspectCompanionAsync("NOPE", new CompanionHelperProfile { PackageName = "org.example.helper" });
        Assert.False(missingDev.IsSuccess);
        Assert.Equal(ErrorCode.DeviceNotFound, missingDev.Error.Code);

        // Non-system mode device rejected
        var recoveryReg = new FakeDeviceRegistry(new AndroidDevice
        {
            Serial = "REC1",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.Recovery,
            ConnectionType = ConnectionType.Usb,
        });
        var recoverySut = new CompanionVerificationService(packages, sync, inspector, recoveryReg);
        var recRes = await recoverySut.InspectCompanionAsync("REC1", new CompanionHelperProfile { PackageName = "org.example.helper" });
        Assert.False(recRes.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, recRes.Error.Code);

        // Pulled base.apk signer mismatch -> Mismatch, temp file deleted
        packages.NextDetails = Result<AndroidPackageDetails>.Success(new AndroidPackageDetails
        {
            PackageName = AndroidPackageName.Create("org.example.helper"),
            VersionCode = 20,
            BaseApkPath = "/data/app/org.example.helper/base.apk",
        });
        inspector.NextFingerprint = OtherSha256;
        var mismatchRes = await sut.InspectCompanionAsync("DEV1", new CompanionHelperProfile
        {
            PackageName = "org.example.helper",
            ExpectedSignerSha256 = SampleSha256,
            AllowBaseApkPullFallback = true,
        });
        Assert.True(mismatchRes.IsSuccess);
        Assert.Equal(CompanionVerificationState.Mismatch, mismatchRes.Value.State);
        Assert.Equal(CompanionVerificationSource.PulledBaseApk, mismatchRes.Value.Source);
        Assert.False(File.Exists(inspector.LastInspectedPath));

        // Pulled base.apk missing extractable certificate -> Unverifiable, temp file deleted
        inspector.NextFingerprint = null;
        var unverifiableRes = await sut.InspectCompanionAsync("DEV1", new CompanionHelperProfile
        {
            PackageName = "org.example.helper",
            ExpectedSignerSha256 = SampleSha256,
            AllowBaseApkPullFallback = true,
        });
        Assert.True(unverifiableRes.IsSuccess);
        Assert.Equal(CompanionVerificationState.Unverifiable, unverifiableRes.Value.State);
        Assert.False(File.Exists(inspector.LastInspectedPath));

        // Missing BaseApkPath -> Unverifiable without calling sync
        var callsBefore = sync.ReceiveCalls;
        packages.NextDetails = Result<AndroidPackageDetails>.Success(new AndroidPackageDetails
        {
            PackageName = AndroidPackageName.Create("org.example.helper"),
            VersionCode = 20,
        });
        var noPathRes = await sut.InspectCompanionAsync("DEV1", new CompanionHelperProfile
        {
            PackageName = "org.example.helper",
            ExpectedSignerSha256 = SampleSha256,
            AllowBaseApkPullFallback = true,
        });
        Assert.True(noPathRes.IsSuccess);
        Assert.Equal(CompanionVerificationState.Unverifiable, noPathRes.Value.State);
        Assert.Equal(callsBefore, sync.ReceiveCalls);
    }

    private static CompanionVerificationService CreateService(
        out FakePackageClient packageClient,
        out FakeSyncClient syncClient) =>
        CreateService(out packageClient, out syncClient, out _);

    private static CompanionVerificationService CreateService(
        out FakePackageClient packageClient,
        out FakeSyncClient syncClient,
        out FakeApkInspector apkInspector)
    {
        packageClient = new FakePackageClient();
        syncClient = new FakeSyncClient();
        apkInspector = new FakeApkInspector();
        return new CompanionVerificationService(packageClient, syncClient, apkInspector, new FakeDeviceRegistry());
    }

    private sealed class FakeDeviceRegistry(AndroidDevice? overrideDevice = null) : IDeviceRegistry
    {
        private readonly AndroidDevice _device = overrideDevice ?? new()
        {
            Serial = "DEV1",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
            RawState = "device",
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
            Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success(DiscoveredWirelessServices));
    }

    private sealed class FakePackageClient : IAdbPackageClient
    {
        public Result<AndroidPackageDetails> NextDetails { get; set; } =
            Result<AndroidPackageDetails>.Failure(ErrorCode.CommandFailed, "Not found");

        public Task<Result<AndroidPackageDetails>> GetPackageDetailsAsync(DeviceSerial serial, AndroidPackageName packageName, CancellationToken cancellationToken = default) =>
            Task.FromResult(NextDetails);

        public Task<Result<IReadOnlyList<AndroidPackageSummary>>> ListPackagesAsync(DeviceSerial serial, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<Result<string>> InstallApkAsync(DeviceSerial serial, string localApkPath, ApkInstallOptions options, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<Result<string>> InstallSplitApksAsync(DeviceSerial serial, IReadOnlyList<string> localApkPaths, ApkInstallOptions options, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<Result> UninstallPackageAsync(DeviceSerial serial, AndroidPackageName packageName, bool keepData = false, bool forCurrentUserOnly = false, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<Result> SetPackageEnabledAsync(DeviceSerial serial, AndroidPackageName packageName, bool enabled, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<Result> ForceStopPackageAsync(DeviceSerial serial, AndroidPackageName packageName, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeSyncClient : IAdbSyncClient
    {
        public int ReceiveCalls { get; private set; }
        public Result<long>? NextReceiveResult { get; set; }

        public async Task<Result<long>> ReceiveFileAsync(
            DeviceSerial serial,
            RemotePath remoteSource,
            Stream localDestination,
            long? expectedTotalBytes = null,
            IProgress<TransferProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            ReceiveCalls++;
            if (NextReceiveResult is { } nextResult)
            {
                return nextResult;
            }

            var dummy = new byte[] { 0x50, 0x4B, 0x03, 0x04 };
            await localDestination.WriteAsync(dummy, cancellationToken).ConfigureAwait(false);
            return Result<long>.Success(dummy.Length);
        }

        public Task<Result<AdbSyncCapabilities>> GetCapabilitiesAsync(DeviceSerial serial, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<Result<AdbSyncEntry>> StatAsync(DeviceSerial serial, RemotePath path, bool followSymlinks = false, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<Result<IReadOnlyList<AdbSyncEntry>>> ListDirectoryAsync(DeviceSerial serial, RemotePath path, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<Result<long>> SendFileAsync(DeviceSerial serial, Stream localSource, long? totalBytes, RemotePath remoteDestination, uint unixMode = 0x81A4, DateTimeOffset? modifiedAt = null, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeApkInspector : ILocalApkInspector
    {
        public string? LastInspectedPath { get; private set; }
        public string? NextFingerprint { get; set; }

        public Task<Result<LocalApkInspection>> InspectAsync(
            IReadOnlyList<string> sourcePaths,
            string? targetDeviceAbi = null,
            CancellationToken cancellationToken = default)
        {
            LastInspectedPath = sourcePaths.FirstOrDefault();
            return Task.FromResult(Result<LocalApkInspection>.Success(new LocalApkInspection
            {
                SourcePaths = sourcePaths,
                Kind = LocalApkPackageKind.SingleApk,
                DisplayTitle = Path.GetFileName(LastInspectedPath ?? "base.apk"),
                TotalSizeBytes = 4,
                PackageName = "org.example.helper",
                Signing = new LocalApkSigningSummary(
                    "APK v3",
                    "CN=Helper",
                    "CN=Helper",
                    NextFingerprint,
                    DateTimeOffset.UtcNow.AddDays(-1),
                    DateTimeOffset.UtcNow.AddYears(1)),
            }));
        }
    }
}
