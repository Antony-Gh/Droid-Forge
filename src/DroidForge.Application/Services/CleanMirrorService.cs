using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Protocols;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Application.Services;

public sealed record CleanMirrorFrameEventArgs(
    string DeviceSerial,
    DecodedVideoFrame Frame,
    long FrameSequence);

public interface ICleanMirrorService : IDisposable, IAsyncDisposable
{
    bool IsActive { get; }

    string? ActiveDeviceSerial { get; }

    event EventHandler<CleanMirrorFrameEventArgs>? FrameReceived;

    event EventHandler<string>? SessionEnded;

    FfmpegStatusInfo GetFfmpegStatus();

    Task<Result<FfmpegStatusInfo>> InstallFfmpegAsync(
        bool lgplLicenseAccepted,
        FfmpegReleaseDescriptor release,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default);

    Task<Result> StartAsync(
        string serial,
        CleanMirrorStartOptions? options = null,
        CompanionHelperProfile? profileOverride = null,
        CancellationToken cancellationToken = default);

    Task<Result> SendControlAsync(MirrorControlMessage message, CancellationToken cancellationToken = default);

    Task StopAsync();
}

/// <summary>
/// Application orchestrator for DroidForge's custom clean-room mirroring pipeline:
/// verifies the first-party Android Companion (<c>DF-REQ-08</c>), ensures LGPL-2.1 FFmpeg availability,
/// opens an authenticated <see cref="IMirrorSession"/>, decodes live BGRA32 video frames via
/// <see cref="IMirrorVideoDecoder"/>, and forwards host input controls.
/// </summary>
public sealed class CleanMirrorService(
    IDeviceRegistry deviceRegistry,
    ICompanionVerificationService companionVerificationService,
    IAdbPackageClient packageClient,
    ISettingsService settingsService,
    IFfmpegToolManager ffmpegToolManager,
    IMirrorVideoDecoderFactory decoderFactory,
    IMirrorSessionClient mirrorSessionClient) : ICleanMirrorService
{
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);

    private IMirrorSession? _activeSession;
    private IMirrorVideoDecoder? _activeDecoder;
    private CancellationTokenSource? _pumpCts;
    private Task? _pumpTask;
    private long _frameSequence;
    private int _disposed;

    public bool IsActive => _activeSession is not null;

    public string? ActiveDeviceSerial { get; private set; }

    public event EventHandler<CleanMirrorFrameEventArgs>? FrameReceived;

    public event EventHandler<string>? SessionEnded;

    public FfmpegStatusInfo GetFfmpegStatus() => ffmpegToolManager.DetectInstalled();

    public Task<Result<FfmpegStatusInfo>> InstallFfmpegAsync(
        bool lgplLicenseAccepted,
        FfmpegReleaseDescriptor release,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default) =>
        ffmpegToolManager.DownloadAndInstallAsync(lgplLicenseAccepted, release, progress, cancellationToken);

    public async Task<Result> StartAsync(
        string serial,
        CleanMirrorStartOptions? options = null,
        CompanionHelperProfile? profileOverride = null,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return Result.Failure(ErrorCode.Cancelled, "Clean-room mirror service has been disposed.");
        }

        if (!DeviceSerial.TryCreate(serial, out var validatedSerial))
        {
            return Result.Failure(ErrorCode.ValidationFailed, "Invalid device serial.");
        }

        var device = deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, validatedSerial.Value.Value, StringComparison.Ordinal));
        if (device is null)
        {
            return Result.Failure(ErrorCode.DeviceNotFound, $"Device '{validatedSerial.Value.Value}' is not connected.");
        }

        if (device.Engine != DeviceEngine.Adb || device.Status != DeviceStatus.Online || device.Mode != DeviceMode.System)
        {
            return Result.Failure(ErrorCode.ValidationFailed, "Clean-room mirroring requires an online ADB device in System mode.");
        }

        var ffmpegStatus = ffmpegToolManager.DetectInstalled();
        if (!ffmpegStatus.IsAvailable || string.IsNullOrWhiteSpace(ffmpegStatus.ExecutablePath))
        {
            return Result.Failure(
                ErrorCode.ToolNotFound,
                "LGPL FFmpeg decoder binary is not installed yet. Install it from Settings or Device Manager before starting embedded mirroring.");
        }

        var profile = profileOverride ?? settingsService.Current.CompanionProfile;
        if (profile is null || string.IsNullOrWhiteSpace(profile.PackageName))
        {
            return Result.Failure(
                ErrorCode.ValidationFailed,
                "Companion package profile is not configured (expected DroidForge Companion APK).");
        }

        var verifyRes = await companionVerificationService.InspectCompanionAsync(validatedSerial.Value.Value, profile, cancellationToken)
            .ConfigureAwait(false);
        if (!verifyRes.IsSuccess)
        {
            return Result.Failure(verifyRes.Error);
        }

        if (verifyRes.Value.State != CompanionVerificationState.Verified)
        {
            return Result.Failure(
                ErrorCode.VerificationFailed,
                $"Refusing embedded mirroring: companion verification state is {verifyRes.Value.State}.");
        }

        if (!AndroidPackageName.TryCreate(profile.PackageName.Trim(), out var packageName, out _))
        {
            return Result.Failure(ErrorCode.ValidationFailed, "Invalid companion package name.");
        }

        var detailsRes = await packageClient.GetPackageDetailsAsync(validatedSerial.Value, packageName.Value, cancellationToken)
            .ConfigureAwait(false);
        if (!detailsRes.IsSuccess || string.IsNullOrWhiteSpace(detailsRes.Value.BaseApkPath))
        {
            return Result.Failure(
                ErrorCode.CommandFailed,
                "Could not locate installed companion base.apk path on device.");
        }

        var opts = options ?? new CleanMirrorStartOptions();
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_activeSession is not null)
            {
                return Result.Failure(ErrorCode.OperationConflict, "An embedded clean-room mirroring session is already active.");
            }

            var decoder = decoderFactory.Create();
            var decStartRes = await decoder.StartAsync(
                ffmpegStatus.ExecutablePath,
                opts.VideoCodec,
                frame =>
                {
                    var seq = Interlocked.Increment(ref _frameSequence);
                    FrameReceived?.Invoke(this, new CleanMirrorFrameEventArgs(validatedSerial.Value.Value, frame, seq));
                    return ValueTask.CompletedTask;
                },
                cancellationToken).ConfigureAwait(false);

            if (!decStartRes.IsSuccess)
            {
                await decoder.DisposeAsync().ConfigureAwait(false);
                return decStartRes;
            }

            var sessionToken = CompanionToken.Generate();
            var sessionRes = await mirrorSessionClient.OpenSessionAsync(
                validatedSerial.Value,
                detailsRes.Value.BaseApkPath,
                sessionToken,
                opts,
                cancellationToken).ConfigureAwait(false);

            if (!sessionRes.IsSuccess)
            {
                await decoder.DisposeAsync().ConfigureAwait(false);
                return Result.Failure(sessionRes.Error);
            }

            _activeDecoder = decoder;
            _activeSession = sessionRes.Value;
            ActiveDeviceSerial = validatedSerial.Value.Value;
            _frameSequence = 0;
            _pumpCts = new CancellationTokenSource();

            var pumpToken = _pumpCts.Token;
            var activeSession = _activeSession;
            _pumpTask = Task.Run(async () =>
            {
                var endReason = "Mirroring stopped.";
                try
                {
                    var readRes = await activeSession.ReadMediaPacketsAsync(
                        async (packet, ct) =>
                        {
                            if (packet.Kind == MirrorMediaKind.Video && !packet.Payload.IsEmpty)
                            {
                                await decoder.FeedEncodedPacketAsync(packet.Payload, ct).ConfigureAwait(false);
                            }
                        },
                        pumpToken).ConfigureAwait(false);

                    if (!readRes.IsSuccess)
                    {
                        endReason = readRes.Error.Message;
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    endReason = ex.Message;
                }
                finally
                {
                    await StopInternalAsync(notifyReason: pumpToken.IsCancellationRequested ? null : endReason)
                        .ConfigureAwait(false);
                }
            }, CancellationToken.None);

            return Result.Success();
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public Task<Result> SendControlAsync(MirrorControlMessage message, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return Task.FromResult(Result.Failure(ErrorCode.Cancelled, "Clean-room mirror service has been disposed."));
        }

        var session = _activeSession;
        return session is null
            ? Task.FromResult(Result.Failure(ErrorCode.Cancelled, "No embedded mirroring session is active."))
            : session.SendControlAsync(message, cancellationToken);
    }

    public Task StopAsync() =>
        Volatile.Read(ref _disposed) != 0
            ? Task.CompletedTask
            : StopInternalAsync(notifyReason: null);

    private async Task StopInternalAsync(string? notifyReason)
    {
        IMirrorSession? session;
        IMirrorVideoDecoder? decoder;
        CancellationTokenSource? cts;
        Task? pump;
        string? endedSerial;

        await _lifecycleGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            session = _activeSession;
            decoder = _activeDecoder;
            cts = _pumpCts;
            pump = _pumpTask;
            endedSerial = ActiveDeviceSerial;

            if (session is null && decoder is null)
            {
                return;
            }

            _activeSession = null;
            _activeDecoder = null;
            _pumpCts = null;
            _pumpTask = null;
            ActiveDeviceSerial = null;
        }
        finally
        {
            _lifecycleGate.Release();
        }

        if (cts is not null)
        {
            try
            {
                await cts.CancelAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }

        if (session is not null)
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }

        if (decoder is not null)
        {
            await decoder.DisposeAsync().ConfigureAwait(false);
        }

        if (pump is not null && Environment.CurrentManagedThreadId != pump.Id)
        {
            try
            {
                await pump.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        cts?.Dispose();
        if (endedSerial is not null)
        {
            SessionEnded?.Invoke(this, notifyReason ?? $"Ended clean-room mirroring for {endedSerial}.");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        StopInternalAsync(notifyReason: null).GetAwaiter().GetResult();
        _lifecycleGate.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await StopInternalAsync(notifyReason: null).ConfigureAwait(false);
        _lifecycleGate.Dispose();
    }
}
