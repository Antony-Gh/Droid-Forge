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

    private readonly IDeviceRegistry _deviceRegistry;
    private readonly ISettingsService _settingsService;
    private readonly IUsbMonitor? _usbMonitor;
    private readonly ILogger<AutoRefreshCoordinator> _logger;
    private readonly Lock _sync = new();

    private CancellationTokenSource? _loopCts;
    private CancellationTokenSource? _delayWakeCts;
    private CancellationTokenSource? _debounceCts;
    private Task? _loopTask;

    public AutoRefreshCoordinator(
        IDeviceRegistry deviceRegistry,
        ISettingsService settingsService,
        ILogger<AutoRefreshCoordinator> logger,
        IUsbMonitor? usbMonitor = null)
    {
        _deviceRegistry = deviceRegistry ?? throw new ArgumentNullException(nameof(deviceRegistry));
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _usbMonitor = usbMonitor;

        _settingsService.SettingsChanged += OnSettingsChanged;
        if (_usbMonitor is not null)
        {
            _usbMonitor.UsbChanged += OnUsbChanged;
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
            _loopCts = new CancellationTokenSource();
            _loopTask = Task.Run(() => RunLoopAsync(_loopCts.Token));
        }
    }

    public async Task StopAsync()
    {
        Task? taskToAwait;
        CancellationTokenSource? ctsToDispose;
        CancellationTokenSource? debounceToDispose;

        lock (_sync)
        {
            ctsToDispose = _loopCts;
            debounceToDispose = _debounceCts;
            taskToAwait = _loopTask;
            _loopCts = null;
            _debounceCts = null;
            _loopTask = null;
        }

        if (debounceToDispose is not null)
        {
            await debounceToDispose.CancelAsync().ConfigureAwait(false);
            debounceToDispose.Dispose();
        }

        if (ctsToDispose is not null)
        {
            await ctsToDispose.CancelAsync().ConfigureAwait(false);
            ctsToDispose.Dispose();
        }

        if (_usbMonitor is not null)
        {
            await _usbMonitor.StopAsync().ConfigureAwait(false);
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

        StopAsync().GetAwaiter().GetResult();
    }

    public async ValueTask DisposeAsync()
    {
        _settingsService.SettingsChanged -= OnSettingsChanged;
        if (_usbMonitor is not null)
        {
            _usbMonitor.UsbChanged -= OnUsbChanged;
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

    private void OnUsbChanged(object? sender, UsbChangeEvent e)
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
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(UsbEventDebounce, loopToken).ConfigureAwait(false);
                _logger.LogInformation("USB hot-plug event ({Kind}) triggered immediate device scan.", e.Kind);
                await _deviceRegistry.RefreshAsync(loopToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Coalesced into a newer USB event or shutting down.
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "USB-triggered device refresh encountered an error.");
            }
        });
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
