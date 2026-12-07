using System.Net.Sockets;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using Microsoft.Extensions.Logging;

namespace DroidForge.Infrastructure.Adb.Sync;

/// <summary>
/// Maintains a persistent event-driven <c>host:track-devices-l</c> subscription against the local ADB daemon,
/// raising <see cref="DevicesChanged"/> immediately on connect/disconnect/authorization transitions with
/// bounded exponential backoff reconnect when the daemon restarts or isn't running yet.
/// </summary>
public sealed class AdbDeviceTracker(
    AdbDaemonTransport transport,
    IToolRegistry toolRegistry,
    ILogger<AdbDeviceTracker> logger) : IAdbDeviceTracker
{
    private static readonly TimeSpan[] RetryBackoffs =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
    ];

    private readonly AdbDaemonTransport _transport = transport ?? throw new ArgumentNullException(nameof(transport));
    private readonly IToolRegistry _toolRegistry = toolRegistry ?? throw new ArgumentNullException(nameof(toolRegistry));
    private readonly ILogger<AdbDeviceTracker> _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly Lock _sync = new();

    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private volatile bool _isTrackingActive;
    private string? _lastPayload;

    public bool IsTrackingActive => _isTrackingActive;

    public string MechanismDescription => IsTrackingActive
        ? "ADB Daemon Stream (host:track-devices-l)"
        : "ADB Daemon Stream (waiting for server)";

    public event EventHandler<IReadOnlyList<DeviceListEntry>>? DevicesChanged;

    public event EventHandler<bool>? TrackingStateChanged;

    public void Start()
    {
        lock (_sync)
        {
            if (_loopTask is not null)
            {
                return;
            }

            _loopCts = new CancellationTokenSource();
            _loopTask = Task.Run(() => RunLoopAsync(_loopCts.Token));
        }
    }

    public async Task StopAsync()
    {
        Task? taskToAwait;
        CancellationTokenSource? ctsToDispose;

        lock (_sync)
        {
            ctsToDispose = _loopCts;
            taskToAwait = _loopTask;
            _loopCts = null;
            _loopTask = null;
        }

        if (ctsToDispose is not null)
        {
            await ctsToDispose.CancelAsync().ConfigureAwait(false);
            ctsToDispose.Dispose();
        }

        if (taskToAwait is not null)
        {
            try
            {
                await taskToAwait.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected during shutdown.
            }
        }

        SetTrackingState(false);
    }

    /// <summary>
    /// Runs a single <c>host:track-devices-l</c> session until cancelled or the daemon closes the stream.
    /// Exposed primarily for deterministic stream/protocol testing.
    /// </summary>
    public async Task TrackOnceAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await _transport.TrackDevicesAsync(
                onPayloadAsync: payload =>
                {
                    if (string.Equals(_lastPayload, payload, StringComparison.Ordinal))
                    {
                        return Task.CompletedTask;
                    }

                    _lastPayload = payload;
                    var parsed = AdbParsers.ParseTrackDevicesPayload(payload);
                    if (parsed.IsSuccess)
                    {
                        DevicesChanged?.Invoke(this, parsed.Value);
                    }

                    return Task.CompletedTask;
                },
                onStreamReadyAsync: () =>
                {
                    _lastPayload = null;
                    SetTrackingState(true);
                    _logger.LogInformation("Subscribed to event-driven ADB daemon device stream (host:track-devices-l).");
                    return Task.CompletedTask;
                },
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            SetTrackingState(false);
        }
    }

    public void Dispose() => StopAsync().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private async Task RunLoopAsync(CancellationToken cancellationToken)
    {
        var backoffIndex = 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            var adbInfo = _toolRegistry.Get(ToolKind.Adb);
            if (!adbInfo.IsAvailable)
            {
                SetTrackingState(false);
                await DelayQuietlyAsync(RetryBackoffs[1], cancellationToken).ConfigureAwait(false);
                continue;
            }

            try
            {
                await TrackOnceAsync(cancellationToken).ConfigureAwait(false);
                backoffIndex = 0;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is EndOfStreamException or IOException or SocketException or AdbDaemonFailureException or AdbSyncProtocolException)
            {
                _logger.LogDebug(ex, "ADB host:track-devices-l stream ended or daemon unreachable; retrying.");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Unexpected failure in ADB device tracking loop; retrying.");
            }

            var delay = RetryBackoffs[Math.Min(backoffIndex, RetryBackoffs.Length - 1)];
            backoffIndex = Math.Min(backoffIndex + 1, RetryBackoffs.Length - 1);
            await DelayQuietlyAsync(delay, cancellationToken).ConfigureAwait(false);
        }
    }

    private void SetTrackingState(bool active)
    {
        if (_isTrackingActive == active)
        {
            return;
        }

        _isTrackingActive = active;
        TrackingStateChanged?.Invoke(this, active);
    }

    private static async Task DelayQuietlyAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore shutdown cancellation.
        }
    }
}
