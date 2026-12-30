using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DroidForge.Core.Interfaces;
using DroidForge.Desktop.Converters;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;

namespace DroidForge.Desktop.ViewModels;

public sealed partial class DeviceManagerViewModel
{
    private CancellationTokenSource? _companionTelemetryPollCts;

    [ObservableProperty]
    private bool _isBusyCompanionBridge;

    [ObservableProperty]
    private bool _isCompanionTelemetryAutoRefresh;

    [ObservableProperty]
    private string _companionTelemetrySummary = "Connect a verified DroidForge Companion session and click Refresh Telemetry or toggle Live (5s).";

    [ObservableProperty]
    private string _companionBatteryBadge = "Battery: --";

    [ObservableProperty]
    private string _companionThermalBadge = "Thermal: --";

    [ObservableProperty]
    private string _companionStorageBadge = "Storage: --";

    [ObservableProperty]
    private string _companionClipboardPreview = "No phone clipboard synced yet.";

    public bool HasCompanionBridge => _companionSessionService is not null;

    public bool CanUseCompanionBridgeActions => CanExecuteQuickAction && _companionSessionService is not null && !IsBusyCompanionBridge;

    partial void OnIsBusyCompanionBridgeChanged(bool value) => NotifyCompanionBridgeCommandsChanged();

    partial void OnIsCompanionTelemetryAutoRefreshChanged(bool value)
    {
        if (value && CanExecuteQuickAction && _deviceRegistry.SelectedDevice is { } dev)
        {
            StartCompanionTelemetryPolling(dev.Serial);
        }
        else
        {
            CancelCompanionTelemetryPolling();
        }
    }

    private void NotifyCompanionBridgeCommandsChanged()
    {
        OnPropertyChanged(nameof(HasCompanionBridge));
        OnPropertyChanged(nameof(CanUseCompanionBridgeActions));
        RefreshCompanionTelemetryCommand.NotifyCanExecuteChanged();
        PullPhoneClipboardToPcCommand.NotifyCanExecuteChanged();
        PushPcClipboardToPhoneCommand.NotifyCanExecuteChanged();
    }

    private void CancelCompanionTelemetryPolling()
    {
        var prev = Interlocked.Exchange(ref _companionTelemetryPollCts, null);
        if (prev is not null)
        {
            try { prev.Cancel(); } catch (ObjectDisposedException) { } finally { prev.Dispose(); }
        }
    }

    private void StartCompanionTelemetryPolling(string serial)
    {
        CancelCompanionTelemetryPolling();
        if (_companionSessionService is null)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _companionTelemetryPollCts = cts;
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await PollSingleCompanionTelemetrySampleAsync(serial, token).ConfigureAwait(false);
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
                while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                {
                    if (_disposed || token.IsCancellationRequested)
                    {
                        break;
                    }

                    await PollSingleCompanionTelemetrySampleAsync(serial, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, CancellationToken.None);
    }

    private async Task PollSingleCompanionTelemetrySampleAsync(string serial, CancellationToken token)
    {
        if (_companionSessionService is null || token.IsCancellationRequested)
        {
            return;
        }

        var sessRes = await _companionSessionService.OpenVerifiedSessionAsync(serial, profileOverride: null, token).ConfigureAwait(false);
        if (!sessRes.IsSuccess)
        {
            return;
        }

        await using var session = sessRes.Value;
        var telRes = await session.GetTelemetryAsync(token).ConfigureAwait(false);
        if (telRes.IsSuccess && !token.IsCancellationRequested)
        {
            _dispatcher.Post(() =>
            {
                if (!_disposed && string.Equals(_deviceRegistry.SelectedDevice?.Serial, serial, StringComparison.Ordinal))
                {
                    ApplyCompanionTelemetrySnapshot(telRes.Value);
                }
            });
        }
    }

    private void ApplyCompanionTelemetrySnapshot(CompanionDeviceTelemetry telemetry)
    {
        var tempLabel = telemetry.BatteryTemperatureCelsius is { } t ? $" • {t:0.0} °C" : string.Empty;
        var voltLabel = telemetry.BatteryVoltageMillivolts is { } v ? $" • {v} mV" : string.Empty;
        CompanionBatteryBadge = $"{telemetry.BatteryLevelPercent}% ({telemetry.BatteryStatus}, {telemetry.PluggedSource}{tempLabel}{voltLabel})";
        CompanionThermalBadge = telemetry.ThermalStatusCode is { } code
            ? $"{telemetry.ThermalStatusLabel} (#{code})"
            : telemetry.ThermalStatusLabel;
        CompanionStorageBadge = telemetry.StorageTotalBytes > 0
            ? $"{DisplayFormatters.FormatBytes(telemetry.StorageAvailableBytes)} free / {DisplayFormatters.FormatBytes(telemetry.StorageTotalBytes)}"
            : "Unavailable";

        var screenState = telemetry.ScreenInteractive ? "Screen On" : "Doze/Off";
        var optState = telemetry.BatteryOptimizationExempt ? "Unrestricted" : "Optimized";
        CompanionTelemetrySummary =
            $"DFCP/1 Live • {screenState} • Bridge Battery: {optState} • Updated {DateTimeOffset.FromUnixTimeMilliseconds(telemetry.TimestampUtcMs).ToLocalTime():HH:mm:ss}";
    }

    [RelayCommand(CanExecute = nameof(CanUseCompanionBridgeActions))]
    public async Task RefreshCompanionTelemetryAsync()
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (_companionSessionService is null || selected is null)
        {
            return;
        }

        IsBusyCompanionBridge = true;
        try
        {
            var sessRes = await _companionSessionService.OpenVerifiedSessionAsync(selected.Serial).ConfigureAwait(true);
            if (!sessRes.IsSuccess)
            {
                _workspace.Notify(sessRes.Error.Message, NotificationTone.Warning);
                return;
            }

            await using var session = sessRes.Value;
            var telRes = await session.GetTelemetryAsync().ConfigureAwait(true);
            if (telRes.IsSuccess)
            {
                ApplyCompanionTelemetrySnapshot(telRes.Value);
                _workspace.Notify($"DFCP telemetry updated ({CompanionBatteryBadge}).", NotificationTone.Success);
            }
            else
            {
                _workspace.Notify(telRes.Error.Message, NotificationTone.Warning);
            }
        }
        finally
        {
            IsBusyCompanionBridge = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanUseCompanionBridgeActions))]
    public async Task PullPhoneClipboardToPcAsync()
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (_companionSessionService is null || selected is null)
        {
            return;
        }

        IsBusyCompanionBridge = true;
        try
        {
            var sessRes = await _companionSessionService.OpenVerifiedSessionAsync(selected.Serial).ConfigureAwait(true);
            if (!sessRes.IsSuccess)
            {
                _workspace.Notify(sessRes.Error.Message, NotificationTone.Warning);
                return;
            }

            await using var session = sessRes.Value;
            var clipRes = await session.GetClipboardAsync().ConfigureAwait(true);
            if (!clipRes.IsSuccess)
            {
                _workspace.Notify(clipRes.Error.Message, NotificationTone.Warning);
                return;
            }

            var snap = clipRes.Value;
            if (!snap.HasText || string.IsNullOrEmpty(snap.Text))
            {
                CompanionClipboardPreview = snap.Note ?? "Phone clipboard is currently empty.";
                _workspace.Notify(CompanionClipboardPreview, NotificationTone.Info);
                return;
            }

            var compact = snap.Text.Replace("\r\n", " ", StringComparison.Ordinal).Replace('\n', ' ');
            CompanionClipboardPreview = compact.Length > 140 ? compact[..140] + "…" : compact;
            EmbeddedMirrorInputText = snap.Text;

            var copiedToPc = _clipboard is not null && await _clipboard.SetTextAsync(snap.Text).ConfigureAwait(true);
            _workspace.Notify(
                copiedToPc
                    ? $"Pulled {snap.Text.Length:N0} char(s) from phone clipboard -> PC clipboard."
                    : $"Pulled {snap.Text.Length:N0} char(s) from phone clipboard into mirror input box.",
                NotificationTone.Success);
        }
        finally
        {
            IsBusyCompanionBridge = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanUseCompanionBridgeActions))]
    public async Task PushPcClipboardToPhoneAsync()
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (_companionSessionService is null || selected is null)
        {
            return;
        }

        string? pcText = null;
        if (_clipboard is not null)
        {
            pcText = await _clipboard.GetTextAsync().ConfigureAwait(true);
        }

        if (string.IsNullOrEmpty(pcText))
        {
            pcText = EmbeddedMirrorInputText;
        }

        if (string.IsNullOrEmpty(pcText))
        {
            _workspace.Notify("PC clipboard and mirror text field are both empty.", NotificationTone.Warning);
            return;
        }

        IsBusyCompanionBridge = true;
        try
        {
            var sessRes = await _companionSessionService.OpenVerifiedSessionAsync(selected.Serial).ConfigureAwait(true);
            if (!sessRes.IsSuccess)
            {
                _workspace.Notify(sessRes.Error.Message, NotificationTone.Warning);
                return;
            }

            await using var session = sessRes.Value;
            var setRes = await session.SetClipboardAsync(pcText).ConfigureAwait(true);
            if (setRes.IsSuccess)
            {
                var compact = pcText.Replace("\r\n", " ", StringComparison.Ordinal).Replace('\n', ' ');
                CompanionClipboardPreview = $"Sent to phone: {(compact.Length > 120 ? compact[..120] + "…" : compact)}";
                _workspace.Notify($"Synced {pcText.Length:N0} char(s) from PC -> phone clipboard.", NotificationTone.Success);
            }
            else
            {
                _workspace.Notify(setRes.Error.Message, NotificationTone.Warning);
            }
        }
        finally
        {
            IsBusyCompanionBridge = false;
        }
    }
}
