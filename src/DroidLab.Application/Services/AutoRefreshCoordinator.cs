using DroidLab.Core.Models;
using Microsoft.Extensions.Logging;

namespace DroidLab.Application.Services;

/// <summary>
/// Manages non-aggressive background device refresh polling driven by <see cref="ISettingsService"/>.
/// Never runs when <see cref="AppSettings.AutoRefreshEnabled"/> is false or when no ADB binary is available.
/// </summary>
public interface IAutoRefreshCoordinator : IAsyncDisposable
{
    void Start();

    Task StopAsync();
}

public sealed class AutoRefreshCoordinator : IAutoRefreshCoordinator
{
    private readonly IDeviceRegistry _deviceRegistry;
    private readonly ISettingsService _settingsService;
    private readonly ILogger<AutoRefreshCoordinator> _logger;
    private readonly Lock _sync = new();

    private CancellationTokenSource? _loopCts;
    private CancellationTokenSource? _delayWakeCts;
    private Task? _loopTask;

    public AutoRefreshCoordinator(
        IDeviceRegistry deviceRegistry,
        ISettingsService settingsService,
        ILogger<AutoRefreshCoordinator> logger)
    {
        _deviceRegistry = deviceRegistry ?? throw new ArgumentNullException(nameof(deviceRegistry));
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _settingsService.SettingsChanged += OnSettingsChanged;
    }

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
    }

    public async ValueTask DisposeAsync()
    {
        _settingsService.SettingsChanged -= OnSettingsChanged;
        await StopAsync().ConfigureAwait(false);
    }

    private void OnSettingsChanged(object? sender, AppSettings e)
    {
        lock (_sync)
        {
            _delayWakeCts?.Cancel();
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

            // Do not repeatedly spawn processes if ADB was not found; wait until user re-detects or updates Settings.
            if (!_deviceRegistry.ConnectionState.AdbTool.IsAvailable)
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
