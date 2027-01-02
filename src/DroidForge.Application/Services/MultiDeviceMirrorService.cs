using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Protocols;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using Microsoft.Extensions.Logging;

namespace DroidForge.Application.Services;

public sealed record MultiDeviceTileState(
    string Serial,
    bool IsActive,
    int? FrameWidth,
    int? FrameHeight,
    long FrameSequence,
    string StatusText,
    string? ErrorMessage);

public sealed record MultiDeviceBroadcastItemResult(
    string Serial,
    bool Succeeded,
    string? ErrorMessage);

public sealed record MultiDeviceBroadcastResult(
    int AttemptedCount,
    int SucceededCount,
    IReadOnlyList<MultiDeviceBroadcastItemResult> Items);

public sealed record MultiDeviceTileStatusChangedEventArgs(
    string Serial,
    bool IsActive,
    string StatusText,
    int? Width,
    int? Height,
    string? ErrorMessage);

public interface IMultiDeviceMirrorService : IDisposable, IAsyncDisposable
{
    IReadOnlyCollection<string> ActiveSerials { get; }

    bool IsTileActive(string serial);

    MultiDeviceTileState? GetTileState(string serial);

    event EventHandler<CleanMirrorFrameEventArgs>? TileFrameReceived;

    event EventHandler<MultiDeviceTileStatusChangedEventArgs>? TileStateChanged;

    Task<Result> StartTileAsync(
        string serial,
        CleanMirrorStartOptions? options = null,
        CancellationToken cancellationToken = default);

    Task StopTileAsync(string serial);

    Task StopAllAsync();

    Task<Result<MultiDeviceBroadcastResult>> BroadcastControlAsync(
        IReadOnlyCollection<string> targetSerials,
        MirrorControlMessage message,
        CancellationToken cancellationToken = default);

    Task<Result<MultiDeviceBroadcastResult>> BroadcastNormalizedTouchAsync(
        IReadOnlyCollection<string> targetSerials,
        MirrorTouchAction action,
        double normalizedX,
        double normalizedY,
        ushort buttons = 0,
        long pointerId = 0,
        CancellationToken cancellationToken = default);

    Task<Result<MultiDeviceBroadcastResult>> BroadcastNormalizedScrollAsync(
        IReadOnlyCollection<string> targetSerials,
        double normalizedX,
        double normalizedY,
        double wheelDeltaY,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Manages multiple simultaneous clean-room DFCP/1 video+input mirror sessions across distinct
/// connected Android devices and broadcasts synchronized keys, text, or proportional touch gestures.
/// </summary>
public sealed class MultiDeviceMirrorService(
    IDeviceRegistry deviceRegistry,
    ICompanionVerificationService companionVerificationService,
    IAdbPackageClient packageClient,
    ISettingsService settingsService,
    IFfmpegToolManager ffmpegToolManager,
    IMirrorVideoDecoderFactory decoderFactory,
    IMirrorSessionClient mirrorSessionClient,
    ILogger<MultiDeviceMirrorService>? logger = null) : IMultiDeviceMirrorService
{
    public const int MaxConcurrentTiles = 6;
    private const ushort DefaultTouchWidth = 1080;
    private const ushort DefaultTouchHeight = 1920;

    private static readonly CleanMirrorStartOptions DefaultGridOptions = new(
        MaxSize: 720,
        MaxFps: 30,
        VideoBitrateBps: 2_500_000,
        VideoCodec: "h264",
        IncludeAudio: false);

    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly Lock _tilesLock = new();
    private readonly Dictionary<string, TileRuntime> _tiles = new(StringComparer.Ordinal);
    private int _disposed;

    public IReadOnlyCollection<string> ActiveSerials
    {
        get
        {
            lock (_tilesLock)
            {
                return _tiles.Keys.ToList();
            }
        }
    }

    public event EventHandler<CleanMirrorFrameEventArgs>? TileFrameReceived;

    public event EventHandler<MultiDeviceTileStatusChangedEventArgs>? TileStateChanged;

    public bool IsTileActive(string serial)
    {
        if (string.IsNullOrWhiteSpace(serial))
        {
            return false;
        }

        lock (_tilesLock)
        {
            return _tiles.ContainsKey(serial);
        }
    }

    public MultiDeviceTileState? GetTileState(string serial)
    {
        if (string.IsNullOrWhiteSpace(serial))
        {
            return null;
        }

        lock (_tilesLock)
        {
            return _tiles.TryGetValue(serial, out var tile) ? tile.SnapshotState() : null;
        }
    }

    public async Task<Result> StartTileAsync(
        string serial,
        CleanMirrorStartOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return Result.Failure(ErrorCode.Cancelled, "Multi-device mirror service has been disposed.");
        }

        if (!DeviceSerial.TryCreate(serial, out var validatedSerial))
        {
            return Result.Failure(ErrorCode.ValidationFailed, "Invalid device serial.");
        }

        var serialKey = validatedSerial.Value.Value;
        var device = deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, serialKey, StringComparison.Ordinal));
        if (device is null)
        {
            return Result.Failure(ErrorCode.DeviceNotFound, $"Device '{serialKey}' is not connected.");
        }

        if (device.Engine != DeviceEngine.Adb || device.Status != DeviceStatus.Online || device.Mode != DeviceMode.System)
        {
            return Result.Failure(ErrorCode.ValidationFailed, "Multi-device mirroring requires an online ADB device in System mode.");
        }

        var ffmpegStatus = ffmpegToolManager.DetectInstalled();
        if (!ffmpegStatus.IsAvailable || string.IsNullOrWhiteSpace(ffmpegStatus.ExecutablePath))
        {
            return Result.Failure(ErrorCode.ToolNotFound, "LGPL FFmpeg decoder binary is not installed yet.");
        }

        var profile = settingsService.Current.CompanionProfile;
        if (profile is null || string.IsNullOrWhiteSpace(profile.PackageName))
        {
            return Result.Failure(ErrorCode.ValidationFailed, "Companion package profile is not configured.");
        }

        var verifyRes = await companionVerificationService.InspectCompanionAsync(serialKey, profile, cancellationToken)
            .ConfigureAwait(false);
        if (!verifyRes.IsSuccess)
        {
            return Result.Failure(verifyRes.Error);
        }

        if (verifyRes.Value.State != CompanionVerificationState.Verified)
        {
            return Result.Failure(
                ErrorCode.VerificationFailed,
                $"Refusing mirror tile for {serialKey}: companion verification state is {verifyRes.Value.State}.");
        }

        if (!AndroidPackageName.TryCreate(profile.PackageName.Trim(), out var packageName, out _))
        {
            return Result.Failure(ErrorCode.ValidationFailed, "Invalid companion package name.");
        }

        var detailsRes = await packageClient.GetPackageDetailsAsync(validatedSerial.Value, packageName.Value, cancellationToken)
            .ConfigureAwait(false);
        if (!detailsRes.IsSuccess || string.IsNullOrWhiteSpace(detailsRes.Value.BaseApkPath))
        {
            return Result.Failure(ErrorCode.CommandFailed, $"Could not locate companion base.apk on {serialKey}.");
        }

        var opts = (options ?? DefaultGridOptions) with { IncludeAudio = false };

        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_tilesLock)
            {
                if (_tiles.ContainsKey(serialKey))
                {
                    return Result.Failure(ErrorCode.OperationConflict, $"Mirror tile for '{serialKey}' is already active.");
                }

                if (_tiles.Count >= MaxConcurrentTiles)
                {
                    return Result.Failure(
                        ErrorCode.ValidationFailed,
                        $"Maximum simultaneous mirror tile limit ({MaxConcurrentTiles}) reached.");
                }
            }

            var tile = new TileRuntime(serialKey);
            var decoder = decoderFactory.Create();
            var decStartRes = await decoder.StartAsync(
                ffmpegStatus.ExecutablePath,
                opts.VideoCodec,
                frame =>
                {
                    var seq = tile.RecordFrame(frame.Width, frame.Height);
                    TileFrameReceived?.Invoke(this, new CleanMirrorFrameEventArgs(serialKey, frame, seq));
                    return ValueTask.CompletedTask;
                },
                cancellationToken).ConfigureAwait(false);

            if (!decStartRes.IsSuccess)
            {
                await decoder.DisposeAsync().ConfigureAwait(false);
                return decStartRes;
            }

            var token = CompanionToken.Generate();
            var sessionRes = await mirrorSessionClient.OpenSessionAsync(
                validatedSerial.Value,
                detailsRes.Value.BaseApkPath,
                token,
                opts,
                cancellationToken).ConfigureAwait(false);

            if (!sessionRes.IsSuccess)
            {
                await decoder.DisposeAsync().ConfigureAwait(false);
                return Result.Failure(sessionRes.Error);
            }

            var cts = new CancellationTokenSource();
            tile.Attach(sessionRes.Value, decoder, cts);

            lock (_tilesLock)
            {
                _tiles[serialKey] = tile;
            }

            TileStateChanged?.Invoke(
                this,
                new MultiDeviceTileStatusChangedEventArgs(serialKey, IsActive: true, "Streaming", null, null, null));

            tile.PumpTask = Task.Run(async () =>
            {
                var endReason = "Tile mirroring stopped.";
                string? errorMessage = null;
                try
                {
                    var readRes = await sessionRes.Value.ReadMediaPacketsAsync(
                        async (packet, ct) =>
                        {
                            if (packet.Kind == MirrorMediaKind.Video && !packet.Payload.IsEmpty)
                            {
                                await decoder.FeedEncodedPacketAsync(packet.Payload, ct).ConfigureAwait(false);
                            }
                        },
                        cts.Token).ConfigureAwait(false);

                    if (!readRes.IsSuccess && readRes.Error.Code != ErrorCode.Cancelled)
                    {
                        errorMessage = readRes.Error.Message;
                        endReason = $"Stream interrupted: {errorMessage}";
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    errorMessage = ex.Message;
                    endReason = $"Stream failed: {ex.Message}";
                    logger?.LogWarning(ex, "Multi-device tile stream failed for {Serial}.", SerialMasker.Mask(serialKey));
                }
                finally
                {
                    await CleanupTileAsync(serialKey, tile, endReason, errorMessage).ConfigureAwait(false);
                }
            });

            return Result.Success();
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task StopTileAsync(string serial)
    {
        if (string.IsNullOrWhiteSpace(serial))
        {
            return;
        }

        TileRuntime? tile;
        lock (_tilesLock)
        {
            _tiles.TryGetValue(serial, out tile);
        }

        if (tile is null)
        {
            return;
        }

        await tile.CancelAndWaitAsync().ConfigureAwait(false);
        await CleanupTileAsync(serial, tile, "Stopped", null).ConfigureAwait(false);
    }

    public async Task StopAllAsync()
    {
        List<(string Serial, TileRuntime Tile)> snapshot;
        lock (_tilesLock)
        {
            snapshot = _tiles.Select(kvp => (kvp.Key, kvp.Value)).ToList();
        }

        await Task.WhenAll(snapshot.Select(async pair =>
        {
            await pair.Tile.CancelAndWaitAsync().ConfigureAwait(false);
            await CleanupTileAsync(pair.Serial, pair.Tile, "Stopped", null).ConfigureAwait(false);
        })).ConfigureAwait(false);
    }

    public async Task<Result<MultiDeviceBroadcastResult>> BroadcastControlAsync(
        IReadOnlyCollection<string> targetSerials,
        MirrorControlMessage message,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        var targets = ResolveTargetTiles(targetSerials);
        if (targets.Count == 0)
        {
            return Result<MultiDeviceBroadcastResult>.Failure(ErrorCode.ValidationFailed, "No active mirror tiles selected for broadcast.");
        }

        var itemResults = await Task.WhenAll(targets.Select(async tile =>
        {
            var res = await tile.Session!.SendControlAsync(message, cancellationToken).ConfigureAwait(false);
            return new MultiDeviceBroadcastItemResult(
                tile.Serial,
                res.IsSuccess,
                res.IsSuccess ? null : res.Error.Message);
        })).ConfigureAwait(false);

        var okCount = itemResults.Count(r => r.Succeeded);
        return Result<MultiDeviceBroadcastResult>.Success(
            new MultiDeviceBroadcastResult(itemResults.Length, okCount, itemResults));
    }

    public async Task<Result<MultiDeviceBroadcastResult>> BroadcastNormalizedTouchAsync(
        IReadOnlyCollection<string> targetSerials,
        MirrorTouchAction action,
        double normalizedX,
        double normalizedY,
        ushort buttons = 0,
        long pointerId = 0,
        CancellationToken cancellationToken = default)
    {
        var targets = ResolveTargetTiles(targetSerials);
        if (targets.Count == 0)
        {
            return Result<MultiDeviceBroadcastResult>.Failure(ErrorCode.ValidationFailed, "No active mirror tiles selected for touch broadcast.");
        }

        var nx = (ushort)Math.Clamp(Math.Round(Math.Clamp(normalizedX, 0.0, 1.0) * 65535.0), 0, 65535);
        var ny = (ushort)Math.Clamp(Math.Round(Math.Clamp(normalizedY, 0.0, 1.0) * 65535.0), 0, 65535);
        var pressure = action == MirrorTouchAction.Up ? (ushort)0 : (ushort)65535;

        var itemResults = await Task.WhenAll(targets.Select(async tile =>
        {
            var (w, h) = tile.ResolveTouchDimensions();
            var msg = new MirrorTouchControlMessage(action, pointerId, nx, ny, w, h, pressure, buttons);
            var res = await tile.Session!.SendControlAsync(msg, cancellationToken).ConfigureAwait(false);
            return new MultiDeviceBroadcastItemResult(
                tile.Serial,
                res.IsSuccess,
                res.IsSuccess ? null : res.Error.Message);
        })).ConfigureAwait(false);

        var okCount = itemResults.Count(r => r.Succeeded);
        return Result<MultiDeviceBroadcastResult>.Success(
            new MultiDeviceBroadcastResult(itemResults.Length, okCount, itemResults));
    }

    public async Task<Result<MultiDeviceBroadcastResult>> BroadcastNormalizedScrollAsync(
        IReadOnlyCollection<string> targetSerials,
        double normalizedX,
        double normalizedY,
        double wheelDeltaY,
        CancellationToken cancellationToken = default)
    {
        if (Math.Abs(wheelDeltaY) < 0.01)
        {
            return Result<MultiDeviceBroadcastResult>.Success(new MultiDeviceBroadcastResult(0, 0, []));
        }

        var targets = ResolveTargetTiles(targetSerials);
        if (targets.Count == 0)
        {
            return Result<MultiDeviceBroadcastResult>.Failure(ErrorCode.ValidationFailed, "No active mirror tiles selected for scroll broadcast.");
        }

        var clampedStart = Math.Clamp(normalizedY, 0.0, 1.0);
        var deltaNorm = Math.Clamp(wheelDeltaY * 0.10, -0.30, 0.30);
        var clampedEnd = Math.Clamp(clampedStart + deltaNorm, 0.0, 1.0);
        var nx = (ushort)Math.Clamp(Math.Round(Math.Clamp(normalizedX, 0.0, 1.0) * 65535.0), 0, 65535);
        var startNy = (ushort)Math.Clamp(Math.Round(clampedStart * 65535.0), 0, 65535);

        var downItems = await SendTouchStepToTilesAsync(targets, MirrorTouchAction.Down, nx, startNy, 65535, 1, cancellationToken).ConfigureAwait(false);

        const int steps = 4;
        ushort lastNy = startNy;
        for (var step = 1; step <= steps; step++)
        {
            await Task.Delay(12, cancellationToken).ConfigureAwait(false);
            var t = (double)step / steps;
            var interpolated = clampedStart + ((clampedEnd - clampedStart) * t);
            lastNy = (ushort)Math.Clamp(Math.Round(interpolated * 65535.0), 0, 65535);
            await SendTouchStepToTilesAsync(targets, MirrorTouchAction.Move, nx, lastNy, 65535, 1, cancellationToken).ConfigureAwait(false);
        }

        await Task.Delay(8, cancellationToken).ConfigureAwait(false);
        var upItems = await SendTouchStepToTilesAsync(targets, MirrorTouchAction.Up, nx, lastNy, 0, 0, cancellationToken).ConfigureAwait(false);

        var merged = downItems
            .Select((down, idx) => new MultiDeviceBroadcastItemResult(
                down.Serial,
                down.Succeeded && upItems[idx].Succeeded,
                down.ErrorMessage ?? upItems[idx].ErrorMessage))
            .ToList();

        return Result<MultiDeviceBroadcastResult>.Success(
            new MultiDeviceBroadcastResult(merged.Count, merged.Count(i => i.Succeeded), merged));
    }

    private static Task<MultiDeviceBroadcastItemResult[]> SendTouchStepToTilesAsync(
        IReadOnlyList<TileRuntime> targets,
        MirrorTouchAction action,
        ushort nx,
        ushort ny,
        ushort pressure,
        ushort buttons,
        CancellationToken ct) =>
        Task.WhenAll(targets.Select(async tile =>
        {
            var (w, h) = tile.ResolveTouchDimensions();
            var res = await tile.Session!.SendControlAsync(
                new MirrorTouchControlMessage(action, 0L, nx, ny, w, h, pressure, buttons),
                ct).ConfigureAwait(false);
            return new MultiDeviceBroadcastItemResult(tile.Serial, res.IsSuccess, res.IsSuccess ? null : res.Error.Message);
        }));

    private List<TileRuntime> ResolveTargetTiles(IReadOnlyCollection<string> targetSerials)
    {
        lock (_tilesLock)
        {
            if (targetSerials is null || targetSerials.Count == 0)
            {
                return _tiles.Values.Where(t => t.Session is not null).ToList();
            }

            var requested = targetSerials.ToHashSet(StringComparer.Ordinal);
            return _tiles.Values
                .Where(t => t.Session is not null && requested.Contains(t.Serial))
                .ToList();
        }
    }

    private async Task CleanupTileAsync(string serial, TileRuntime tile, string statusText, string? errorMessage)
    {
        if (!tile.TryBeginCleanup())
        {
            return;
        }

        lock (_tilesLock)
        {
            if (_tiles.TryGetValue(serial, out var current) && ReferenceEquals(current, tile))
            {
                _tiles.Remove(serial);
            }
        }

        await tile.DisposeResourcesAsync().ConfigureAwait(false);
        TileStateChanged?.Invoke(
            this,
            new MultiDeviceTileStatusChangedEventArgs(serial, IsActive: false, statusText, tile.Width, tile.Height, errorMessage));
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await StopAllAsync().ConfigureAwait(false);
        _lifecycleGate.Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        List<TileRuntime> tiles;
        lock (_tilesLock)
        {
            tiles = _tiles.Values.ToList();
            _tiles.Clear();
        }

        foreach (var tile in tiles)
        {
            try
            {
                tile.DisposeSync();
            }
            catch
            {
            }
        }

        _lifecycleGate.Dispose();
    }

    private sealed class TileRuntime(string serial)
    {
        private readonly Lock _stateLock = new();
        private int _cleaningUp;
        private int _width;
        private int _height;
        private long _sequence;

        public string Serial { get; } = serial;

        public IMirrorSession? Session { get; private set; }

        public IMirrorVideoDecoder? Decoder { get; private set; }

        public CancellationTokenSource? Cts { get; private set; }

        public Task? PumpTask { get; set; }

        public int? Width
        {
            get
            {
                lock (_stateLock)
                {
                    return _width > 0 ? _width : null;
                }
            }
        }

        public int? Height
        {
            get
            {
                lock (_stateLock)
                {
                    return _height > 0 ? _height : null;
                }
            }
        }

        public void Attach(IMirrorSession session, IMirrorVideoDecoder decoder, CancellationTokenSource cts)
        {
            Session = session;
            Decoder = decoder;
            Cts = cts;
        }

        public long RecordFrame(int width, int height)
        {
            lock (_stateLock)
            {
                if (width > 0 && height > 0)
                {
                    _width = width;
                    _height = height;
                }

                return ++_sequence;
            }
        }

        public (ushort Width, ushort Height) ResolveTouchDimensions()
        {
            lock (_stateLock)
            {
                if (_width > 0 && _height > 0)
                {
                    return (
                        (ushort)Math.Clamp(_width, 1, ushort.MaxValue),
                        (ushort)Math.Clamp(_height, 1, ushort.MaxValue));
                }

                return (DefaultTouchWidth, DefaultTouchHeight);
            }
        }

        public MultiDeviceTileState SnapshotState()
        {
            lock (_stateLock)
            {
                return new MultiDeviceTileState(
                    Serial,
                    Session is not null,
                    _width > 0 ? _width : null,
                    _height > 0 ? _height : null,
                    _sequence,
                    Session is not null ? "Streaming" : "Stopped",
                    null);
            }
        }

        public bool TryBeginCleanup() => Interlocked.Exchange(ref _cleaningUp, 1) == 0;

        public async Task CancelAndWaitAsync()
        {
            try { Cts?.Cancel(); } catch (ObjectDisposedException) { }
            if (PumpTask is not null)
            {
                try { await PumpTask.ConfigureAwait(false); } catch { }
            }
        }

        public async Task DisposeResourcesAsync()
        {
            if (Session is not null)
            {
                try { await Session.DisposeAsync().ConfigureAwait(false); } catch { }
                Session = null;
            }

            if (Decoder is not null)
            {
                try { await Decoder.DisposeAsync().ConfigureAwait(false); } catch { }
                Decoder = null;
            }

            Cts?.Dispose();
            Cts = null;
        }

        public void DisposeSync()
        {
            try { Cts?.Cancel(); } catch (ObjectDisposedException) { }
            if (Session is not null)
            {
                try { Session.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
                Session = null;
            }

            if (Decoder is not null)
            {
                try { Decoder.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
                Decoder = null;
            }

            Cts?.Dispose();
            Cts = null;
        }
    }
}
