using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;

namespace DroidForge.Infrastructure.Adb;

/// <summary>Maintains the resolved <see cref="ToolInfo"/> state and re-detects when tool path settings change.</summary>
public sealed class ToolRegistry : IToolRegistry, IDisposable
{
    private readonly IToolLocator _locator;
    private readonly ISettingsService _settingsService;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _sync = new();

    private ToolInfo _adb = ToolInfo.NotChecked(ToolKind.Adb);
    private ToolInfo _fastboot = ToolInfo.NotChecked(ToolKind.Fastboot);
    private string? _lastAdbOverride;
    private string? _lastFastbootOverride;

    public ToolRegistry(IToolLocator locator, ISettingsService settingsService)
    {
        _locator = locator ?? throw new ArgumentNullException(nameof(locator));
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _settingsService.SettingsChanged += OnSettingsChanged;
    }

    public event EventHandler? ToolsChanged;

    public ToolInfo Get(ToolKind kind)
    {
        lock (_sync)
        {
            return kind == ToolKind.Adb ? _adb : _fastboot;
        }
    }

    public async Task<IReadOnlyList<ToolInfo>> DetectAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var settings = _settingsService.Current;
            var adbTask = _locator.LocateAsync(ToolKind.Adb, settings.AdbPathOverride, cancellationToken);
            var fastbootTask = _locator.LocateAsync(ToolKind.Fastboot, settings.FastbootPathOverride, cancellationToken);

            await Task.WhenAll(adbTask, fastbootTask).ConfigureAwait(false);

            var adb = await adbTask.ConfigureAwait(false);
            var fastboot = await fastbootTask.ConfigureAwait(false);

            lock (_sync)
            {
                _adb = adb;
                _fastboot = fastboot;
                _lastAdbOverride = settings.AdbPathOverride;
                _lastFastbootOverride = settings.FastbootPathOverride;
            }

            ToolsChanged?.Invoke(this, EventArgs.Empty);
            return [adb, fastboot];
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        _settingsService.SettingsChanged -= OnSettingsChanged;
        _gate.Dispose();
    }

    private void OnSettingsChanged(object? sender, AppSettings settings)
    {
        bool overridesChanged;
        lock (_sync)
        {
            overridesChanged = !string.Equals(_lastAdbOverride, settings.AdbPathOverride, StringComparison.Ordinal)
                || !string.Equals(_lastFastbootOverride, settings.FastbootPathOverride, StringComparison.Ordinal);
        }

        if (overridesChanged)
        {
            _ = DetectAsync(CancellationToken.None);
        }
    }
}
