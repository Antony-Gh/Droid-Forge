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
    private int _disposed;

    private ToolInfo _adb = ToolInfo.NotChecked(ToolKind.Adb);
    private ToolInfo _fastboot = ToolInfo.NotChecked(ToolKind.Fastboot);
    private ToolInfo _scrcpy = ToolInfo.NotChecked(ToolKind.Scrcpy);
    private ToolInfo _heimdall = ToolInfo.NotChecked(ToolKind.Heimdall);
    private string? _lastAdbOverride;
    private string? _lastFastbootOverride;
    private string? _lastScrcpyOverride;
    private string? _lastHeimdallOverride;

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
            return kind switch
            {
                ToolKind.Adb => _adb,
                ToolKind.Fastboot => _fastboot,
                ToolKind.Scrcpy => _scrcpy,
                ToolKind.Heimdall => _heimdall,
                _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported tool kind."),
            };
        }
    }

    public async Task<IReadOnlyList<ToolInfo>> DetectAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return [Get(ToolKind.Adb), Get(ToolKind.Fastboot), Get(ToolKind.Scrcpy), Get(ToolKind.Heimdall)];
        }

        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return [Get(ToolKind.Adb), Get(ToolKind.Fastboot), Get(ToolKind.Scrcpy), Get(ToolKind.Heimdall)];
        }

        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return [Get(ToolKind.Adb), Get(ToolKind.Fastboot), Get(ToolKind.Scrcpy), Get(ToolKind.Heimdall)];
            }

            var settings = _settingsService.Current;
            var adbTask = _locator.LocateAsync(ToolKind.Adb, settings.AdbPathOverride, cancellationToken);
            var fastbootTask = _locator.LocateAsync(ToolKind.Fastboot, settings.FastbootPathOverride, cancellationToken);
            var scrcpyTask = _locator.LocateAsync(ToolKind.Scrcpy, settings.ScrcpyPathOverride, cancellationToken);
            var heimdallTask = _locator.LocateAsync(ToolKind.Heimdall, settings.HeimdallPathOverride, cancellationToken);

            await Task.WhenAll(adbTask, fastbootTask, scrcpyTask, heimdallTask).ConfigureAwait(false);

            var adb = await adbTask.ConfigureAwait(false);
            var fastboot = await fastbootTask.ConfigureAwait(false);
            var scrcpy = await scrcpyTask.ConfigureAwait(false);
            var heimdall = await heimdallTask.ConfigureAwait(false);

            lock (_sync)
            {
                _adb = adb;
                _fastboot = fastboot;
                _scrcpy = scrcpy;
                _heimdall = heimdall;
                _lastAdbOverride = settings.AdbPathOverride;
                _lastFastbootOverride = settings.FastbootPathOverride;
                _lastScrcpyOverride = settings.ScrcpyPathOverride;
                _lastHeimdallOverride = settings.HeimdallPathOverride;
            }

            ToolsChanged?.Invoke(this, EventArgs.Empty);
            return [adb, fastboot, scrcpy, heimdall];
        }
        finally
        {
            try
            {
                _gate.Release();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _settingsService.SettingsChanged -= OnSettingsChanged;
        _gate.Dispose();
    }

    private void OnSettingsChanged(object? sender, AppSettings settings)
    {
        bool overridesChanged;
        lock (_sync)
        {
            overridesChanged = !string.Equals(_lastAdbOverride, settings.AdbPathOverride, StringComparison.Ordinal)
                || !string.Equals(_lastFastbootOverride, settings.FastbootPathOverride, StringComparison.Ordinal)
                || !string.Equals(_lastScrcpyOverride, settings.ScrcpyPathOverride, StringComparison.Ordinal)
                || !string.Equals(_lastHeimdallOverride, settings.HeimdallPathOverride, StringComparison.Ordinal);
        }

        if (overridesChanged)
        {
            _ = DetectAsync(CancellationToken.None);
        }
    }
}
