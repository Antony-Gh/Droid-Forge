using System.Runtime.InteropServices;
using System.Threading.Channels;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Protocols;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using Microsoft.Extensions.Logging;

namespace DroidForge.Application.Services;

public sealed record CleanMirrorFrameEventArgs(
    string DeviceSerial,
    DecodedVideoFrame Frame,
    long FrameSequence);

public interface ICleanMirrorService : IDisposable, IAsyncDisposable
{
    bool IsActive { get; }

    string? ActiveDeviceSerial { get; }

    MirrorAudioStatus AudioStatus { get; }

    bool IsAudioMuted { get; }

    float AudioVolume { get; }

    bool IsRecording => false;

    string? ActiveRecordingPath => null;

    event EventHandler<CleanMirrorFrameEventArgs>? FrameReceived;

    event EventHandler<string>? SessionEnded;

    event EventHandler<MirrorAudioStatus>? AudioStatusChanged;

    event EventHandler<MirrorRecordingStatus>? RecordingStatusChanged
    {
        add { }
        remove { }
    }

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

    Task<Result<string>> StartRecordingAsync(string outputFilePath, CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<string>.Failure(ErrorCode.ValidationFailed, "Embedded mirror recording is not implemented by this provider."));

    Task<Result<MirrorRecordingResult>> StopRecordingAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<MirrorRecordingResult>.Failure(ErrorCode.Cancelled, "No active mirror recording."));

    void SetAudioMuted(bool muted);

    void SetAudioVolume(float volume);

    Task StopAsync();
}

/// <summary>
/// Application orchestrator for DroidForge's custom clean-room mirroring pipeline:
/// verifies the first-party Android Companion (<c>DF-REQ-08</c>), ensures LGPL-2.1 FFmpeg availability,
/// opens an authenticated <see cref="IMirrorSession"/>, decodes live BGRA32 video frames via
/// <see cref="IMirrorVideoDecoder"/>, optionally decodes and plays <see cref="MirrorMediaKind.Audio"/>
/// streams via <see cref="IMirrorAudioDecoder"/> and <see cref="IMirrorAudioSink"/>, and forwards host input controls.
/// </summary>
public sealed class CleanMirrorService(
    IDeviceRegistry deviceRegistry,
    ICompanionVerificationService companionVerificationService,
    IAdbPackageClient packageClient,
    ISettingsService settingsService,
    IFfmpegToolManager ffmpegToolManager,
    IMirrorVideoDecoderFactory decoderFactory,
    IMirrorSessionClient mirrorSessionClient,
    IMirrorAudioDecoderFactory? audioDecoderFactory = null,
    IMirrorAudioSinkFactory? audioSinkFactory = null,
    ILogger<CleanMirrorService>? logger = null,
    IMirrorVideoRecorderFactory? videoRecorderFactory = null,
    IMirrorSocketCoordinator? socketCoordinator = null) : ICleanMirrorService
{
    private const string SocketOwner = "Single Mirror";
    private const int AudioChannelCapacityChunks = 12; // ~240 ms @ 20 ms/chunk to isolate video from sink stalls

    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly SemaphoreSlim _audioInitGate = new(1, 1);
    private readonly SemaphoreSlim _recordingGate = new(1, 1);
    private readonly Lock _audioStateLock = new();

    private IMirrorSession? _activeSession;
    private IMirrorVideoDecoder? _activeDecoder;
    private IMirrorVideoRecorder? _activeRecorder;
    private string? _activeFfmpegPath;
    private string _activeVideoCodec = "h264";
    private byte[]? _lastVideoConfigPacket;
    private CancellationTokenSource? _pumpCts;
    private Task? _pumpTask;
    private long _frameSequence;
    private int _disposed;

    private IMirrorAudioDecoder? _activeAudioDecoder;
    private IMirrorAudioSink? _activeAudioSink;
    private Channel<byte[]>? _audioPcmChannel;
    private CancellationTokenSource? _audioCts;
    private Task? _audioPumpTask;
    private int _audioDegraded;
    private bool _audioSessionEnabled;
    private volatile bool _isAudioMuted;
    private float _audioVolume = 1.0f;
    private MirrorAudioStatus _audioStatus = new(MirrorAudioState.Disabled, false, false, 1.0f, "Audio idle");

    public bool IsActive => _activeSession is not null;

    public string? ActiveDeviceSerial { get; private set; }

    public MirrorAudioStatus AudioStatus
    {
        get
        {
            lock (_audioStateLock)
            {
                return _audioStatus;
            }
        }
    }

    public bool IsAudioMuted => _isAudioMuted;

    public float AudioVolume => Volatile.Read(ref _audioVolume);

    public bool IsRecording => _activeRecorder?.IsRecording == true;

    public string? ActiveRecordingPath => _activeRecorder?.OutputFilePath;

    public event EventHandler<CleanMirrorFrameEventArgs>? FrameReceived;

    public event EventHandler<string>? SessionEnded;

    public event EventHandler<MirrorAudioStatus>? AudioStatusChanged;

    public event EventHandler<MirrorRecordingStatus>? RecordingStatusChanged;

    public FfmpegStatusInfo GetFfmpegStatus() => ffmpegToolManager.DetectInstalled();

    public Task<Result<FfmpegStatusInfo>> InstallFfmpegAsync(
        bool lgplLicenseAccepted,
        FfmpegReleaseDescriptor release,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default) =>
        ffmpegToolManager.DownloadAndInstallAsync(lgplLicenseAccepted, release, progress, cancellationToken);

    public void SetAudioMuted(bool muted)
    {
        MirrorAudioStatus snapshot;
        lock (_audioStateLock)
        {
            if (_isAudioMuted == muted)
            {
                return;
            }

            _isAudioMuted = muted;
            var nextState = _audioStatus.IsAudioActive
                ? (muted ? MirrorAudioState.Muted : MirrorAudioState.Active)
                : _audioStatus.State switch
                {
                    MirrorAudioState.WaitingForStream when muted => MirrorAudioState.Muted,
                    MirrorAudioState.Muted when !muted => MirrorAudioState.WaitingForStream,
                    _ => _audioStatus.State,
                };

            var nextDescription = _audioStatus.IsAudioActive
                ? FormatActiveAudioDescription(muted, _audioStatus.SinkMechanism)
                : _audioStatus.Description;

            snapshot = _audioStatus with
            {
                State = nextState,
                IsMuted = muted,
                Description = nextDescription,
            };
            _audioStatus = snapshot;
        }

        AudioStatusChanged?.Invoke(this, snapshot);
    }

    public void SetAudioVolume(float volume)
    {
        var clamped = float.IsNaN(volume) ? 0.0f : Math.Clamp(volume, 0.0f, 1.0f);
        MirrorAudioStatus snapshot;
        lock (_audioStateLock)
        {
            var current = Volatile.Read(ref _audioVolume);
            if (MathF.Abs(current - clamped) < 0.0001f)
            {
                return;
            }

            Volatile.Write(ref _audioVolume, clamped);
            snapshot = _audioStatus with { Volume = clamped };
            _audioStatus = snapshot;
        }

        AudioStatusChanged?.Invoke(this, snapshot);
    }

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

            var serialKey = validatedSerial.Value.Value;
            if (socketCoordinator is not null && !socketCoordinator.TryAcquire(serialKey, SocketOwner, out var activeOwner))
            {
                return Result.Failure(
                    ErrorCode.OperationConflict,
                    $"Cannot start Single Mirror: '{serialKey}' is already mirrored by {activeOwner ?? "another session"}.");
            }

            IMirrorVideoDecoder? decoder = null;
            try
            {
                decoder = decoderFactory.Create();
                var decStartRes = await decoder.StartAsync(
                    ffmpegStatus.ExecutablePath,
                    opts.VideoCodec,
                    frame =>
                    {
                        var seq = Interlocked.Increment(ref _frameSequence);
                        FrameReceived?.Invoke(this, new CleanMirrorFrameEventArgs(serialKey, frame, seq));
                        return ValueTask.CompletedTask;
                    },
                    cancellationToken).ConfigureAwait(false);

                if (!decStartRes.IsSuccess)
                {
                    logger?.LogWarning(
                        "Mirror decoder failed to start for {Serial}: {Reason}",
                        SerialMasker.Mask(serialKey),
                        decStartRes.Error.Message);
                    await decoder.DisposeAsync().ConfigureAwait(false);
                    socketCoordinator?.Release(serialKey, SocketOwner);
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
                    logger?.LogWarning(
                        "Mirror DFCP session failed to open for {Serial}: {Reason}",
                        SerialMasker.Mask(serialKey),
                        sessionRes.Error.Message);
                    await decoder.DisposeAsync().ConfigureAwait(false);
                    socketCoordinator?.Release(serialKey, SocketOwner);
                    return Result.Failure(sessionRes.Error);
                }

                logger?.LogInformation(
                    "Clean-room mirroring started for {Serial} (Codec={Codec}, AudioEnabled={Audio}).",
                    SerialMasker.Mask(serialKey),
                    opts.VideoCodec,
                    opts.IncludeAudio && audioDecoderFactory is not null && audioSinkFactory is not null);

                _activeDecoder = decoder;
                _activeSession = sessionRes.Value;
                decoder = null;
            }
            catch
            {
                if (decoder is not null)
                {
                    try { await decoder.DisposeAsync().ConfigureAwait(false); } catch { }
                }

                socketCoordinator?.Release(serialKey, SocketOwner);
                throw;
            }
            _activeFfmpegPath = ffmpegStatus.ExecutablePath;
            _activeVideoCodec = opts.VideoCodec;
            _lastVideoConfigPacket = null;
            ActiveDeviceSerial = validatedSerial.Value.Value;
            _frameSequence = 0;
            _pumpCts = new CancellationTokenSource();
            Volatile.Write(ref _audioDegraded, 0);
            _audioSessionEnabled = opts.IncludeAudio && audioDecoderFactory is not null && audioSinkFactory is not null;

            MirrorAudioStatus initialAudioStatus;
            if (!opts.IncludeAudio)
            {
                initialAudioStatus = SetAudioStatusSnapshot(
                    MirrorAudioState.Disabled,
                    isAudioActive: false,
                    "Audio disabled (--no-audio)",
                    sinkMechanism: null);
            }
            else if (audioDecoderFactory is null || audioSinkFactory is null)
            {
                initialAudioStatus = SetAudioStatusSnapshot(
                    MirrorAudioState.Unavailable,
                    isAudioActive: false,
                    "Host audio pipeline not configured; video-only",
                    sinkMechanism: null);
            }
            else
            {
                initialAudioStatus = SetAudioStatusSnapshot(
                    _isAudioMuted ? MirrorAudioState.Muted : MirrorAudioState.WaitingForStream,
                    isAudioActive: false,
                    "Waiting for Android device audio stream...",
                    sinkMechanism: null);
            }

            AudioStatusChanged?.Invoke(this, initialAudioStatus);

            var pumpToken = _pumpCts.Token;
            var activeSession = _activeSession;
            var activeDecoder = _activeDecoder!;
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
                                if ((packet.Flags & MirrorMediaFlags.ConfigPacket) != 0)
                                {
                                    _lastVideoConfigPacket = packet.Payload.ToArray();
                                }

                                var feedRes = await activeDecoder.FeedEncodedPacketAsync(packet.Payload, ct).ConfigureAwait(false);
                                if (!feedRes.IsSuccess && !ct.IsCancellationRequested)
                                {
                                    throw new InvalidOperationException(feedRes.Error.Message);
                                }

                                await FeedActiveRecorderNonFatalAsync(packet.Payload, ct).ConfigureAwait(false);
                            }
                            else if (packet.Kind == MirrorMediaKind.Audio && _audioSessionEnabled)
                            {
                                if ((packet.Flags & MirrorMediaFlags.ConfigPacket) != 0)
                                {
                                    await HandleAudioConfigPacketAsync(packet.Payload, ffmpegStatus.ExecutablePath, ct)
                                        .ConfigureAwait(false);
                                }
                                else if (!packet.Payload.IsEmpty && Volatile.Read(ref _audioDegraded) == 0)
                                {
                                    IMirrorAudioDecoder? activeAudioDecoder;
                                    lock (_audioStateLock)
                                    {
                                        activeAudioDecoder = _activeAudioDecoder;
                                    }

                                    if (activeAudioDecoder is not null)
                                    {
                                        try
                                        {
                                            var feedRes = await activeAudioDecoder.FeedEncodedPacketAsync(packet.Payload, ct)
                                                .ConfigureAwait(false);
                                            if (!feedRes.IsSuccess && !ct.IsCancellationRequested)
                                            {
                                                await DegradeAudioNonFatallyAsync(
                                                    $"Audio decoder stopped ({SanitizeMirrorText(feedRes.Error.Message, ActiveDeviceSerial)}); continuing video-only",
                                                    waitPumpTask: true).ConfigureAwait(false);
                                            }
                                        }
                                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                                        {
                                            throw;
                                        }
                                        catch (Exception ex)
                                        {
                                            await DegradeAudioNonFatallyAsync(
                                                $"Audio decoding failed ({SanitizeMirrorText(ex.Message, ActiveDeviceSerial)}); continuing video-only",
                                                waitPumpTask: true).ConfigureAwait(false);
                                        }
                                    }
                                }
                            }
                        },
                        pumpToken).ConfigureAwait(false);

                    if (!readRes.IsSuccess)
                    {
                        endReason = SanitizeMirrorText(readRes.Error.Message, ActiveDeviceSerial);
                        logger?.LogWarning(
                            "Clean-room mirror stream ended with error for {Serial}: {Reason}",
                            SerialMasker.Mask(ActiveDeviceSerial),
                            endReason);
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    endReason = SanitizeMirrorText(ex.Message, ActiveDeviceSerial);
                    logger?.LogError(
                        "Clean-room mirror pump threw unexpected exception for {Serial} ({ExceptionType}: {Reason}).",
                        SerialMasker.Mask(ActiveDeviceSerial),
                        ex.GetType().Name,
                        endReason);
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

    public async Task<Result<string>> StartRecordingAsync(string outputFilePath, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return Result<string>.Failure(ErrorCode.Cancelled, "Clean-room mirror service has been disposed.");
        }

        if (_activeSession is null || string.IsNullOrWhiteSpace(_activeFfmpegPath))
        {
            return Result<string>.Failure(ErrorCode.ValidationFailed, "Start an active embedded mirroring session before recording.");
        }

        if (videoRecorderFactory is null)
        {
            return Result<string>.Failure(ErrorCode.ToolNotFound, "Mirror video recorder backend is not configured.");
        }

        var parentDir = Path.GetDirectoryName(outputFilePath);
        var fileName = Path.GetFileName(outputFilePath);
        string? pathErr = null;
        if (string.IsNullOrWhiteSpace(outputFilePath)
            || !Path.IsPathFullyQualified(outputFilePath)
            || !LocalDestinationGuard.TryValidateRootDirectory(parentDir, out var safeDir, out pathErr)
            || !LocalDestinationGuard.TryResolveContainedPath(safeDir, [fileName], out var safeOutputPath, out pathErr))
        {
            return Result<string>.Failure(ErrorCode.ValidationFailed, pathErr ?? "Provide a valid destination file path for recording.");
        }

        var ext = Path.GetExtension(safeOutputPath);
        if (!string.Equals(ext, ".mp4", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(ext, ".mkv", StringComparison.OrdinalIgnoreCase))
        {
            return Result<string>.Failure(ErrorCode.ValidationFailed, "Recording output must end with .mp4 or .mkv.");
        }

        await _recordingGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_activeRecorder is not null)
            {
                return Result<string>.Failure(ErrorCode.OperationConflict, "A mirror recording is already active.");
            }

            var recorder = videoRecorderFactory.Create();
            var startRes = await recorder.StartAsync(_activeFfmpegPath, _activeVideoCodec, safeOutputPath, cancellationToken).ConfigureAwait(false);
            if (!startRes.IsSuccess)
            {
                await recorder.DisposeAsync().ConfigureAwait(false);
                return Result<string>.Failure(startRes.Error);
            }

            if (_lastVideoConfigPacket is { Length: > 0 } cfg)
            {
                var cfgRes = await recorder.FeedEncodedPacketAsync(cfg, cancellationToken).ConfigureAwait(false);
                if (!cfgRes.IsSuccess)
                {
                    await recorder.DisposeAsync().ConfigureAwait(false);
                    return Result<string>.Failure(cfgRes.Error);
                }
            }

            _activeRecorder = recorder;
            RecordingStatusChanged?.Invoke(
                this,
                new MirrorRecordingStatus(
                    MirrorRecordingState.Recording,
                    safeOutputPath,
                    recorder.BytesWritten,
                    recorder.PacketsWritten,
                    $"REC • {Path.GetFileName(safeOutputPath)}"));
            return Result<string>.Success(safeOutputPath);
        }
        finally
        {
            _recordingGate.Release();
        }
    }

    public async Task<Result<MirrorRecordingResult>> StopRecordingAsync(CancellationToken cancellationToken = default)
    {
        IMirrorVideoRecorder? recorder;
        await _recordingGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            recorder = _activeRecorder;
            _activeRecorder = null;
        }
        finally
        {
            _recordingGate.Release();
        }

        if (recorder is null)
        {
            return Result<MirrorRecordingResult>.Failure(ErrorCode.Cancelled, "No mirror recording is currently running.");
        }

        try
        {
            var res = await recorder.StopAsync(cancellationToken).ConfigureAwait(false);
            RecordingStatusChanged?.Invoke(
                this,
                res.IsSuccess
                    ? new MirrorRecordingStatus(
                        MirrorRecordingState.Stopped,
                        res.Value.OutputPath,
                        res.Value.FileSizeBytes,
                        res.Value.PacketsWritten,
                        $"Saved recording '{Path.GetFileName(res.Value.OutputPath)}'")
                    : new MirrorRecordingStatus(
                        MirrorRecordingState.Error,
                        recorder.OutputFilePath,
                        recorder.BytesWritten,
                        recorder.PacketsWritten,
                        SanitizeMirrorText(res.Error.Message, ActiveDeviceSerial)));
            return res;
        }
        finally
        {
            await recorder.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task FeedActiveRecorderNonFatalAsync(ReadOnlyMemory<byte> encodedVideo, CancellationToken ct)
    {
        var recorder = _activeRecorder;
        if (recorder is null)
        {
            return;
        }

        try
        {
            var res = await recorder.FeedEncodedPacketAsync(encodedVideo, ct).ConfigureAwait(false);
            if (res.IsSuccess)
            {
                if ((recorder.PacketsWritten % 30) == 0 && recorder.OutputFilePath is { } outPath)
                {
                    RecordingStatusChanged?.Invoke(
                        this,
                        new MirrorRecordingStatus(
                            MirrorRecordingState.Recording,
                            outPath,
                            recorder.BytesWritten,
                            recorder.PacketsWritten,
                            $"REC • {Path.GetFileName(outPath)} • {DisplayBytesShort(recorder.BytesWritten)}"));
                }

                return;
            }

            if (!ct.IsCancellationRequested)
            {
                await FailAndStopRecorderAsync(res.Error.Message).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            await FailAndStopRecorderAsync(ex.Message).ConfigureAwait(false);
        }
    }

    private async Task FailAndStopRecorderAsync(string errorMessage)
    {
        IMirrorVideoRecorder? recorder;
        await _recordingGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            recorder = _activeRecorder;
            _activeRecorder = null;
        }
        finally
        {
            _recordingGate.Release();
        }

        if (recorder is not null)
        {
            try { await recorder.DisposeAsync().ConfigureAwait(false); } catch { }
            RecordingStatusChanged?.Invoke(
                this,
                new MirrorRecordingStatus(
                    MirrorRecordingState.Error,
                    recorder.OutputFilePath,
                    recorder.BytesWritten,
                    recorder.PacketsWritten,
                    $"Recording stopped: {SanitizeMirrorText(errorMessage, ActiveDeviceSerial)}"));
        }
    }

    private static string DisplayBytesShort(long bytes) => bytes switch
    {
        >= 1024 * 1024 => $"{bytes / (1024.0 * 1024.0):0.0} MiB",
        >= 1024 => $"{bytes / 1024.0:0.0} KiB",
        _ => $"{bytes} B",
    };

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

    private async Task HandleAudioConfigPacketAsync(
        ReadOnlyMemory<byte> payload,
        string ffmpegExecutablePath,
        CancellationToken sessionToken)
    {
        if (audioDecoderFactory is null || audioSinkFactory is null)
        {
            return;
        }

        await _audioInitGate.WaitAsync(sessionToken).ConfigureAwait(false);
        try
        {
            if (sessionToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            await TeardownAudioPipelineAsync(resetStatusToDisabled: false, waitPumpTask: true).ConfigureAwait(false);
            Volatile.Write(ref _audioDegraded, 0);

            var configRes = AudioStreamConfig.DecodeConfigPayload(payload.Span);
            if (!configRes.IsSuccess)
            {
                await MarkAudioUnavailableAsync(
                    $"Audio stream config malformed ({SanitizeMirrorText(configRes.Error.Message, ActiveDeviceSerial)}); continuing video-only").ConfigureAwait(false);
                return;
            }

            var config = configRes.Value;
            if (!config.Available)
            {
                var reason = !string.IsNullOrWhiteSpace(config.Reason)
                    ? SanitizeMirrorText(config.Reason, ActiveDeviceSerial)
                    : "Android device audio unavailable; continuing video-only";
                await MarkAudioUnavailableAsync(reason).ConfigureAwait(false);
                return;
            }

            IMirrorAudioSink? sink = null;
            IMirrorAudioDecoder? audioDecoder = null;
            CancellationTokenSource? audioCts = null;
            Channel<byte[]>? channel = null;

            try
            {
                sink = audioSinkFactory.CreateForCurrentPlatform();
                var sinkStart = await sink.StartAsync(
                    AudioStreamConfig.DefaultSampleRateHz,
                    AudioStreamConfig.DefaultChannels,
                    AudioStreamConfig.DefaultBitsPerSample,
                    sessionToken).ConfigureAwait(false);
                if (!sinkStart.IsSuccess)
                {
                    await sink.DisposeAsync().ConfigureAwait(false);
                    await MarkAudioUnavailableAsync("Host audio output unavailable; continuing video-only")
                        .ConfigureAwait(false);
                    return;
                }

                channel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(AudioChannelCapacityChunks)
                {
                    FullMode = BoundedChannelFullMode.DropOldest,
                    SingleReader = true,
                    SingleWriter = false,
                });

                audioCts = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
                audioDecoder = audioDecoderFactory.Create();
                var localChannel = channel;

                var decStart = await audioDecoder.StartAsync(
                    ffmpegExecutablePath,
                    config,
                    chunk =>
                    {
                        if (!chunk.PcmBytes.IsEmpty)
                        {
                            localChannel.Writer.TryWrite(chunk.PcmBytes.ToArray());
                        }

                        return ValueTask.CompletedTask;
                    },
                    audioCts.Token).ConfigureAwait(false);

                if (!decStart.IsSuccess)
                {
                    localChannel.Writer.TryComplete();
                    await audioCts.CancelAsync().ConfigureAwait(false);
                    audioCts.Dispose();
                    await audioDecoder.DisposeAsync().ConfigureAwait(false);
                    await DisposeAudioSinkSafelyAsync(sink).ConfigureAwait(false);
                    await MarkAudioUnavailableAsync(
                        $"Host audio decoder unavailable ({SanitizeMirrorText(decStart.Error.Message, ActiveDeviceSerial)}); continuing video-only")
                        .ConfigureAwait(false);
                    return;
                }

                if (sessionToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                {
                    localChannel.Writer.TryComplete();
                    await audioCts.CancelAsync().ConfigureAwait(false);
                    audioCts.Dispose();
                    await audioDecoder.DisposeAsync().ConfigureAwait(false);
                    await DisposeAudioSinkSafelyAsync(sink).ConfigureAwait(false);
                    return;
                }

                var audioToken = audioCts.Token;
                var localSink = sink;
                var audioPumpTask = Task.Run(
                    () => RunAudioPumpAsync(localChannel.Reader, localSink, audioToken),
                    CancellationToken.None);

                MirrorAudioStatus activeStatus;
                lock (_audioStateLock)
                {
                    _activeAudioSink = sink;
                    _activeAudioDecoder = audioDecoder;
                    _audioPcmChannel = channel;
                    _audioCts = audioCts;
                    _audioPumpTask = audioPumpTask;

                    var muted = _isAudioMuted;
                    var mechanism = sink.MechanismDescription;
                    activeStatus = new MirrorAudioStatus(
                        muted ? MirrorAudioState.Muted : MirrorAudioState.Active,
                        IsAudioActive: true,
                        IsMuted: muted,
                        Volume: Volatile.Read(ref _audioVolume),
                        Description: FormatActiveAudioDescription(muted, mechanism),
                        SinkMechanism: mechanism);
                    _audioStatus = activeStatus;
                }

                AudioStatusChanged?.Invoke(this, activeStatus);
            }
            catch (OperationCanceledException) when (sessionToken.IsCancellationRequested)
            {
                channel?.Writer.TryComplete();
                if (audioCts is not null)
                {
                    try { await audioCts.CancelAsync().ConfigureAwait(false); } catch { }
                    audioCts.Dispose();
                }

                if (audioDecoder is not null)
                {
                    await audioDecoder.DisposeAsync().ConfigureAwait(false);
                }

                if (sink is not null)
                {
                    await DisposeAudioSinkSafelyAsync(sink).ConfigureAwait(false);
                }

                throw;
            }
            catch (Exception ex)
            {
                channel?.Writer.TryComplete();
                if (audioCts is not null)
                {
                    try { await audioCts.CancelAsync().ConfigureAwait(false); } catch { }
                    audioCts.Dispose();
                }

                if (audioDecoder is not null)
                {
                    await audioDecoder.DisposeAsync().ConfigureAwait(false);
                }

                if (sink is not null)
                {
                    await DisposeAudioSinkSafelyAsync(sink).ConfigureAwait(false);
                }

                await MarkAudioUnavailableAsync(
                    $"Audio setup failed ({SanitizeMirrorText(ex.Message, ActiveDeviceSerial)}); continuing video-only").ConfigureAwait(false);
            }
        }
        finally
        {
            _audioInitGate.Release();
        }
    }

    private async Task RunAudioPumpAsync(
        ChannelReader<byte[]> reader,
        IMirrorAudioSink sink,
        CancellationToken audioToken)
    {
        try
        {
            await foreach (var chunk in reader.ReadAllAsync(audioToken).ConfigureAwait(false))
            {
                if (_isAudioMuted)
                {
                    continue;
                }

                var volume = Volatile.Read(ref _audioVolume);
                if (volume <= 0.001f)
                {
                    continue;
                }

                if (volume < 0.999f)
                {
                    ScaleS16LePcmInPlace(chunk, volume);
                }

                var writeRes = await sink.WritePcmAsync(chunk, audioToken).ConfigureAwait(false);
                if (!writeRes.IsSuccess)
                {
                    if (!audioToken.IsCancellationRequested)
                    {
                        await DegradeAudioNonFatallyAsync(
                            $"Host audio output unavailable ({SanitizeMirrorText(writeRes.Error.Message, ActiveDeviceSerial)}); continuing video-only",
                            waitPumpTask: false).ConfigureAwait(false);
                    }

                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!audioToken.IsCancellationRequested)
            {
                await DegradeAudioNonFatallyAsync(
                    $"Host audio output unavailable ({SanitizeMirrorText(ex.Message, ActiveDeviceSerial)}); continuing video-only",
                    waitPumpTask: false).ConfigureAwait(false);
            }
        }
    }

    internal static void ScaleS16LePcmInPlace(Span<byte> pcmBytes, float volume)
    {
        var evenLength = pcmBytes.Length & ~1;
        if (evenLength == 0)
        {
            return;
        }

        var samples = MemoryMarshal.Cast<byte, short>(pcmBytes[..evenLength]);
        for (var i = 0; i < samples.Length; i++)
        {
            var scaled = (int)MathF.Round(samples[i] * volume);
            samples[i] = (short)Math.Clamp(scaled, short.MinValue, short.MaxValue);
        }
    }

    private async Task MarkAudioUnavailableAsync(string reason)
    {
        Volatile.Write(ref _audioDegraded, 1);
        await TeardownAudioPipelineAsync(resetStatusToDisabled: false, waitPumpTask: true).ConfigureAwait(false);
        var snapshot = SetAudioStatusSnapshot(
            MirrorAudioState.Unavailable,
            isAudioActive: false,
            reason,
            sinkMechanism: null);
        AudioStatusChanged?.Invoke(this, snapshot);
    }

    private async Task DegradeAudioNonFatallyAsync(string reason, bool waitPumpTask)
    {
        if (Interlocked.Exchange(ref _audioDegraded, 1) != 0)
        {
            return;
        }

        await TeardownAudioPipelineAsync(resetStatusToDisabled: false, waitPumpTask: waitPumpTask).ConfigureAwait(false);
        var snapshot = SetAudioStatusSnapshot(
            MirrorAudioState.Unavailable,
            isAudioActive: false,
            reason,
            sinkMechanism: null);
        AudioStatusChanged?.Invoke(this, snapshot);
    }

    private MirrorAudioStatus SetAudioStatusSnapshot(
        MirrorAudioState state,
        bool isAudioActive,
        string description,
        string? sinkMechanism)
    {
        lock (_audioStateLock)
        {
            _audioStatus = new MirrorAudioStatus(
                state,
                isAudioActive,
                _isAudioMuted,
                Volatile.Read(ref _audioVolume),
                description,
                sinkMechanism);
            return _audioStatus;
        }
    }

    private static string FormatActiveAudioDescription(bool muted, string? sinkMechanism) =>
        muted
            ? (string.IsNullOrWhiteSpace(sinkMechanism) ? "Audio muted" : $"Audio muted ({sinkMechanism})")
            : (string.IsNullOrWhiteSpace(sinkMechanism) ? "Audio active" : $"Audio active ({sinkMechanism})");

    private async Task TeardownAudioPipelineAsync(bool resetStatusToDisabled, bool waitPumpTask)
    {
        IMirrorAudioDecoder? audioDecoder;
        IMirrorAudioSink? audioSink;
        Channel<byte[]>? channel;
        CancellationTokenSource? audioCts;
        Task? audioPumpTask;
        MirrorAudioStatus? resetSnapshot = null;

        lock (_audioStateLock)
        {
            audioDecoder = _activeAudioDecoder;
            audioSink = _activeAudioSink;
            channel = _audioPcmChannel;
            audioCts = _audioCts;
            audioPumpTask = _audioPumpTask;

            _activeAudioDecoder = null;
            _activeAudioSink = null;
            _audioPcmChannel = null;
            _audioCts = null;
            _audioPumpTask = null;

            if (resetStatusToDisabled)
            {
                _audioStatus = new MirrorAudioStatus(
                    MirrorAudioState.Disabled,
                    IsAudioActive: false,
                    IsMuted: _isAudioMuted,
                    Volume: Volatile.Read(ref _audioVolume),
                    Description: "Audio idle",
                    SinkMechanism: null);
                resetSnapshot = _audioStatus;
            }
        }

        channel?.Writer.TryComplete();

        if (audioCts is not null)
        {
            try
            {
                await audioCts.CancelAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }

        if (audioDecoder is not null)
        {
            try
            {
                await audioDecoder.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }

        if (audioSink is not null)
        {
            await DisposeAudioSinkSafelyAsync(audioSink).ConfigureAwait(false);
        }

        if (waitPumpTask && audioPumpTask is not null)
        {
            try
            {
                await audioPumpTask.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        audioCts?.Dispose();

        if (resetSnapshot is not null)
        {
            AudioStatusChanged?.Invoke(this, resetSnapshot);
        }
    }

    private static async Task DisposeAudioSinkSafelyAsync(IMirrorAudioSink sink)
    {
        try
        {
            await sink.StopAsync().ConfigureAwait(false);
        }
        catch
        {
        }

        try
        {
            await sink.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
        }
    }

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
            _audioSessionEnabled = false;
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

        if (pump is not null && Task.CurrentId != pump.Id)
        {
            try
            {
                await pump.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        await TeardownAudioPipelineAsync(resetStatusToDisabled: true, waitPumpTask: true).ConfigureAwait(false);

        await StopRecordingAsync(CancellationToken.None).ConfigureAwait(false);
        _lastVideoConfigPacket = null;
        _activeFfmpegPath = null;

        cts?.Dispose();
        if (endedSerial is not null)
        {
            socketCoordinator?.Release(endedSerial, SocketOwner);
            var endedMessage = notifyReason is not null
                ? SanitizeMirrorText(notifyReason, endedSerial)
                : $"Ended clean-room mirroring for {SerialMasker.Mask(endedSerial)}.";
            logger?.LogInformation("Mirroring stopped for {Serial}: {Message}", SerialMasker.Mask(endedSerial), endedMessage);
            SessionEnded?.Invoke(this, endedMessage);
        }
    }

    private static string SanitizeMirrorText(string? raw, string? serial) =>
        LogcatPrivacyRedactor.Redact(raw ?? string.Empty, serial).RedactedText;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        StopInternalAsync(notifyReason: null).GetAwaiter().GetResult();
        _recordingGate.Dispose();
        _audioInitGate.Dispose();
        _lifecycleGate.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await StopInternalAsync(notifyReason: null).ConfigureAwait(false);
        _recordingGate.Dispose();
        _audioInitGate.Dispose();
        _lifecycleGate.Dispose();
    }
}
