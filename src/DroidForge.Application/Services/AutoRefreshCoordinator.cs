using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using Microsoft.Extensions.Logging;

namespace DroidForge.Application.Services;

/// <summary>
/// Coordinates native USB hot-plug notifications (<see cref="IUsbMonitor"/>) with debounced device scans
/// and gentle background reconciliation polling driven by <see cref="ISettingsService"/>.
/// </summary>
public interface IAutoRefreshCoordinator : IDisposable, IAsyncDisposable
{
    void Start();

    Task StopAsync();
}

public sealed class AutoRefreshCoordinator : IAutoRefreshCoordinator
{
    private static readonly TimeSpan UsbEventDebounce = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan DaemonTrackDebounce = TimeSpan.FromMilliseconds(120);

    private readonly IDeviceRegistry _deviceRegistry;
    private readonly ISettingsService _settingsService;
    private readonly IUsbMonitor? _usbMonitor;
    private readonly IAdbDeviceTracker? _adbDeviceTracker;
    private readonly ILogger<AutoRefreshCoordinator> _logger;
    private readonly Lock _sync = new();

    private CancellationTokenSource? _loopCts;
    private CancellationTokenSource? _delayWakeCts;
    private CancellationTokenSource? _debounceCts;
    private Task? _debounceTask;
    private Task? _loopTask;

    public AutoRefreshCoordinator(
        IDeviceRegistry deviceRegistry,
        ISettingsService settingsService,
        ILogger<AutoRefreshCoordinator> logger,
        IUsbMonitor? usbMonitor = null,
        IAdbDeviceTracker? adbDeviceTracker = null)
    {
        _deviceRegistry = deviceRegistry ?? throw new ArgumentNullException(nameof(deviceRegistry));
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _usbMonitor = usbMonitor;
        _adbDeviceTracker = adbDeviceTracker;

        _settingsService.SettingsChanged += OnSettingsChanged;
        if (_usbMonitor is not null)
        {
            _usbMonitor.UsbChanged += OnUsbChanged;
        }

        if (_adbDeviceTracker is not null)
        {
            _adbDeviceTracker.DevicesChanged += OnAdbDevicesChanged;
        }
    }

    public void Start()
    {
        lock (_sync)
        {
            if (_loopTask is not null)
            {
                return;
            }

            _usbMonitor?.Start();
            _adbDeviceTracker?.Start();
            _loopCts = new CancellationTokenSource();
            _loopTask = Task.Run(() => RunLoopAsync(_loopCts.Token));
        }
    }

    public async Task StopAsync()
    {
        Task? taskToAwait;
        Task? debounceTaskToAwait;
        CancellationTokenSource? ctsToDispose;
        CancellationTokenSource? debounceToDispose;

        lock (_sync)
        {
            ctsToDispose = _loopCts;
            debounceToDispose = _debounceCts;
            debounceTaskToAwait = _debounceTask;
            taskToAwait = _loopTask;
            _loopCts = null;
            _debounceCts = null;
            _debounceTask = null;
            _loopTask = null;
        }

        if (debounceToDispose is not null)
        {
            await debounceToDispose.CancelAsync().ConfigureAwait(false);
        }

        if (debounceTaskToAwait is not null)
        {
            try
            {
                await debounceTaskToAwait.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        debounceToDispose?.Dispose();

        if (ctsToDispose is not null)
        {
            await ctsToDispose.CancelAsync().ConfigureAwait(false);
            ctsToDispose.Dispose();
        }

        if (_usbMonitor is not null)
        {
            await _usbMonitor.StopAsync().ConfigureAwait(false);
        }

        if (_adbDeviceTracker is not null)
        {
            await _adbDeviceTracker.StopAsync().ConfigureAwait(false);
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
    }

    public void Dispose()
    {
        _settingsService.SettingsChanged -= OnSettingsChanged;
        if (_usbMonitor is not null)
        {
            _usbMonitor.UsbChanged -= OnUsbChanged;
        }

        if (_adbDeviceTracker is not null)
        {
            _adbDeviceTracker.DevicesChanged -= OnAdbDevicesChanged;
        }

        StopAsync().GetAwaiter().GetResult();
    }

    public async ValueTask DisposeAsync()
    {
        _settingsService.SettingsChanged -= OnSettingsChanged;
        if (_usbMonitor is not null)
        {
            _usbMonitor.UsbChanged -= OnUsbChanged;
        }

        if (_adbDeviceTracker is not null)
        {
            _adbDeviceTracker.DevicesChanged -= OnAdbDevicesChanged;
        }

        await StopAsync().ConfigureAwait(false);
    }

    private void OnSettingsChanged(object? sender, AppSettings e)
    {
        lock (_sync)
        {
            _delayWakeCts?.Cancel();
        }
    }

    private void OnAdbDevicesChanged(object? sender, IReadOnlyList<DroidForge.Core.Models.DeviceListEntry> e) =>
        ScheduleDebouncedRefresh(DaemonTrackDebounce, $"ADB daemon event ({e.Count} device(s))");

    private void OnUsbChanged(object? sender, UsbChangeEvent e) =>
        ScheduleDebouncedRefresh(UsbEventDebounce, $"USB hot-plug event ({e.Kind})");

    private void ScheduleDebouncedRefresh(TimeSpan debounceDelay, string reason)
    {
        CancellationToken loopToken;
        CancellationTokenSource debounce;

        lock (_sync)
        {
            if (_loopCts is null || _loopCts.IsCancellationRequested)
            {
                return;
            }

            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            debounce = CancellationTokenSource.CreateLinkedTokenSource(_loopCts.Token);
            _debounceCts = debounce;
            loopToken = debounce.Token;

            _debounceTask = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(debounceDelay, loopToken).ConfigureAwait(false);
                    _logger.LogInformation("{Reason} triggered immediate device scan.", reason);
                    await _deviceRegistry.RefreshAsync(loopToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Coalesced into a newer event or shutting down.
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Event-triggered device refresh encountered an error ({Reason}).", reason);
                }
            });
        }
    }

    private async Task RunLoopAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var settings = _settingsService.Current;
            var delaySeconds = Math.Clamp(settings.AutoRefreshIntervalSeconds, 2, 300);

            using var wakeCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            lock (_sync)
            {
                _delayWakeCts = wakeCts;
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), wakeCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                continue;
            }
            finally
            {
                lock (_sync)
                {
                    if (ReferenceEquals(_delayWakeCts, wakeCts))
                    {
                        _delayWakeCts = null;
                    }
                }
            }

            if (stoppingToken.IsCancellationRequested || !_settingsService.Current.AutoRefreshEnabled)
            {
                continue;
            }

            var conn = _deviceRegistry.ConnectionState;
            if (!conn.AdbTool.IsAvailable && !conn.FastbootTool.IsAvailable)
            {
                continue;
            }

            try
            {
                await _deviceRegistry.RefreshAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Background device refresh encountered an error.");
            }
        }
    }
}
