using DroidForge.Application.Services;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Protocols;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using Xunit;

namespace DroidForge.Application.Tests;

public sealed class CleanMirrorServiceTests
{
    private static readonly string SampleSha256 = new('B', 64);

    [Fact]
    public async Task StartAsync_RequiresFfmpegAndVerifiedCompanion_ThenStreamsFramesAndForwardsControls()
    {
        var registry = new OnlineRegistry();
        var verifier = new FakeVerifier();
        var pkgClient = new FakePackageClient();
        var settings = new FakeSettingsService
        {
            Current = new AppSettings
            {
                CompanionProfile = new CompanionHelperProfile
                {
                    DisplayName = "DroidForge Companion",
                    PackageName = "com.droidforge.companion",
                    ExpectedSignerSha256 = SampleSha256,
                },
            },
        };
        var ffmpeg = new FakeFfmpegToolManager { Available = false };
        var decoder = new FakeDecoder();
        var mirrorClient = new FakeMirrorSessionClient();

        await using var sut = new CleanMirrorService(
            registry,
            verifier,
            pkgClient,
            settings,
            ffmpeg,
            new FixedDecoderFactory(decoder),
            mirrorClient);

        // Missing FFmpeg rejected clearly
        var noFfmpeg = await sut.StartAsync("DEV_MIR");
        Assert.False(noFfmpeg.IsSuccess);
        Assert.Equal(ErrorCode.ToolNotFound, noFfmpeg.Error.Code);

        // Unverified companion rejected cleanly
        ffmpeg.Available = true;
        verifier.NextState = CompanionVerificationState.Mismatch;
        var unverified = await sut.StartAsync("DEV_MIR");
        Assert.False(unverified.IsSuccess);
        Assert.Equal(ErrorCode.VerificationFailed, unverified.Error.Code);

        // Verified companion + FFmpeg -> starts pipeline, pumps media packets, emits frames, forwards controls
        verifier.NextState = CompanionVerificationState.Verified;
        var frames = new List<CleanMirrorFrameEventArgs>();
        sut.FrameReceived += (_, e) => frames.Add(e);

        var started = await sut.StartAsync("DEV_MIR");
        Assert.True(started.IsSuccess, started.IsSuccess ? "" : started.Error.Message);
        Assert.True(sut.IsActive);

        for (var i = 0; i < 100 && frames.Count == 0; i++)
        {
            await Task.Delay(15);
        }

        var frameEv = Assert.Single(frames);
        Assert.Equal(1080, frameEv.Frame.Width);
        Assert.Equal(1920, frameEv.Frame.Height);

        var ctrlRes = await sut.SendControlAsync(new MirrorKeyControlMessage(MirrorKeyAction.Down, 3, 0, 0, 0));
        Assert.True(ctrlRes.IsSuccess);
        Assert.Single(mirrorClient.LastSession!.SentControls);

        await sut.StopAsync();
        Assert.False(sut.IsActive);
        Assert.True(decoder.Disposed);
        Assert.True(mirrorClient.LastSession.Disposed);
    }

    private sealed class OnlineRegistry : IDeviceRegistry
    {
        private readonly AndroidDevice _device = new()
        {
            Serial = "DEV_MIR",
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
        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<AndroidDevice>>.Success(Devices));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
    }

    private sealed class FakeVerifier : ICompanionVerificationService
    {
        public CompanionVerificationState NextState { get; set; } = CompanionVerificationState.Verified;
        public Task<Result<CompanionVerificationResult>> InspectCompanionAsync(string serial, CompanionHelperProfile? profile, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<CompanionVerificationResult>.Success(new CompanionVerificationResult(NextState, CompanionVerificationSource.DumpsysSignatures, "Verify", [])));
    }

    private sealed class FakePackageClient : IAdbPackageClient
    {
        public Task<Result<IReadOnlyList<AndroidPackageSummary>>> ListPackagesAsync(DeviceSerial serial, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<AndroidPackageDetails>> GetPackageDetailsAsync(DeviceSerial serial, AndroidPackageName packageName, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AndroidPackageDetails>.Success(new AndroidPackageDetails { PackageName = packageName, BaseApkPath = "/data/app/com.droidforge.companion/base.apk" }));
        public Task<Result<string>> InstallApkAsync(DeviceSerial serial, string localApkPath, ApkInstallOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<string>> InstallSplitApksAsync(DeviceSerial serial, IReadOnlyList<string> localApkPaths, ApkInstallOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result> UninstallPackageAsync(DeviceSerial serial, AndroidPackageName packageName, bool keepData = false, bool forCurrentUserOnly = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result> SetPackageEnabledAsync(DeviceSerial serial, AndroidPackageName packageName, bool enabled, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result> ForceStopPackageAsync(DeviceSerial serial, AndroidPackageName packageName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FakeSettingsService : ISettingsService
    {
        public AppSettings Current { get; set; } = new();
        public event EventHandler<AppSettings>? SettingsChanged { add { } remove { } }
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<Result> UpdateAsync(AppSettings updated, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
    }

    private sealed class FakeFfmpegToolManager : IFfmpegToolManager
    {
        public bool Available { get; set; }
        public string InstallDirectory => "/tmp/ffmpeg";
        public FfmpegStatusInfo DetectInstalled() => Available ? new(true, "/usr/bin/ffmpeg", "Test FFmpeg") : new(false, null, "Not installed");
        public Task<Result<FfmpegStatusInfo>> DownloadAndInstallAsync(bool lgplLicenseAccepted, FfmpegReleaseDescriptor release, IProgress<string>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<FfmpegStatusInfo>.Success(new(true, "/usr/bin/ffmpeg", "Installed")));
    }

    private sealed class FixedDecoderFactory(FakeDecoder decoder) : IMirrorVideoDecoderFactory
    {
        public IMirrorVideoDecoder Create() => decoder;
    }

    private sealed class FakeDecoder : IMirrorVideoDecoder
    {
        private Func<DecodedVideoFrame, ValueTask>? _callback;
        public bool Disposed { get; private set; }

        public Task<Result> StartAsync(string ffmpegExecutablePath, string codec, Func<DecodedVideoFrame, ValueTask> onFrameDecoded, CancellationToken cancellationToken = default)
        {
            _callback = onFrameDecoded;
            return Task.FromResult(Result.Success());
        }

        public async Task<Result> FeedEncodedPacketAsync(ReadOnlyMemory<byte> encodedBytes, CancellationToken cancellationToken = default)
        {
            if (_callback is not null)
            {
                await _callback(new DecodedVideoFrame(1080, 1920, 4320, new byte[1080 * 1920 * 4]));
            }

            return Result.Success();
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeMirrorSessionClient : IMirrorSessionClient
    {
        public FakeMirrorSession? LastSession { get; private set; }

        public Task<Result<IMirrorSession>> OpenSessionAsync(DeviceSerial serial, string baseApkPath, CompanionToken token, CleanMirrorStartOptions? options = null, CancellationToken cancellationToken = default)
        {
            LastSession = new FakeMirrorSession(serial);
            return Task.FromResult<Result<IMirrorSession>>(Result<IMirrorSession>.Success(LastSession));
        }
    }

    private sealed class FakeMirrorSession(DeviceSerial serial) : IMirrorSession
    {
        public DeviceSerial DeviceSerial { get; } = serial;
        public int LocalForwardPort => 55511;
        public List<MirrorControlMessage> SentControls { get; } = [];
        public bool Disposed { get; private set; }

        public Task<Result> SendControlAsync(MirrorControlMessage message, CancellationToken cancellationToken = default)
        {
            SentControls.Add(message);
            return Task.FromResult(Result.Success());
        }

        public async Task<Result> ReadMediaPacketsAsync(Func<MirrorMediaPacket, CancellationToken, ValueTask> onPacket, CancellationToken cancellationToken = default)
        {
            await onPacket(new MirrorMediaPacket(MirrorMediaKind.Video, MirrorMediaFlags.KeyFrame, 0, new byte[] { 0, 0, 0, 1, 0x65 }), cancellationToken);
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
            }

            return Result.Success();
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
