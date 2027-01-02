using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;
using DroidForge.Modules;

namespace DroidForge.Desktop.ViewModels;

public sealed partial class UnlockCenterViewModel : FeedbackViewModelBase, IDisposable
{
    private readonly IUnlockCenterService _unlockService;
    private readonly IDeviceRegistry _deviceRegistry;
    private readonly IWorkspaceContext _workspace;
    private readonly IUiDispatcher _dispatcher;
    private readonly IDeviceMaintenanceService? _maintenanceService;
    private string? _activeSerial;
    private DeviceMode? _lastObservedMode;
    private bool _disposed;

    public UnlockCenterViewModel(
        IUnlockCenterService unlockService,
        IDeviceRegistry deviceRegistry,
        IWorkspaceContext workspace,
        IUiDispatcher dispatcher,
        IDeviceMaintenanceService? maintenanceService = null)
    {
        _unlockService = unlockService ?? throw new ArgumentNullException(nameof(unlockService));
        _deviceRegistry = deviceRegistry ?? throw new ArgumentNullException(nameof(deviceRegistry));
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _maintenanceService = maintenanceService;

        foreach (var g in _unlockService.OemGuides) OemGuides.Add(g);

        _isAdvancedMode = _workspace.IsAdvancedMode;
        _deviceRegistry.StateChanged += OnRegistryChanged;
        _workspace.ModeChanged += OnModeChanged;
        _workspace.SectionChanged += OnSectionChanged;
        SynchronizeDeviceState();
    }

    public ObservableCollection<OemUnlockGuide> OemGuides { get; } = [];
    public ObservableCollection<string> Prerequisites { get; } = [];

    [ObservableProperty]
    private string _deviceBannerText = "Connect a device in Bootloader (Fastboot) mode to inspect lock state and OEM unlock eligibility.";

    [ObservableProperty]
    private bool _hasSelectedDevice;

    [ObservableProperty]
    private bool _isAdvancedMode;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private BootloaderUnlockStatus? _bootloaderStatus;

    [ObservableProperty]
    private string _lockStateDisplay = "Not Inspected";

    [ObservableProperty]
    private string _unlockAbilityDisplay = "Unknown";

    [ObservableProperty]
    private string _statusSummary = "Click Inspect Bootloader State to read official Fastboot lock and OEM unlock-ability variables.";

    [ObservableProperty]
    private bool _acknowledgedDataErasure;

    public bool CanInspect => !IsBusy && HasSelectedDevice;
    public bool CanRebootToBootloader => !IsBusy && HasSelectedDevice && _maintenanceService is not null;
    public bool CanExecuteUnlock =>
        !IsBusy
        && HasSelectedDevice
        && IsAdvancedMode
        && AcknowledgedDataErasure
        && BootloaderStatus?.IsInBootloaderMode == true
        && BootloaderStatus.LockState == BootloaderLockState.Locked
        && BootloaderStatus.UnlockAllowedByOem != false;

    partial void OnIsBusyChanged(bool value) => NotifyCommands();
    partial void OnHasSelectedDeviceChanged(bool value) => NotifyCommands();
    partial void OnIsAdvancedModeChanged(bool value) => NotifyCommands();
    partial void OnAcknowledgedDataErasureChanged(bool value) => NotifyCommands();

    partial void OnBootloaderStatusChanged(BootloaderUnlockStatus? value)
    {
        Prerequisites.Clear();
        if (value is not null)
        {
            LockStateDisplay = value.LockState.ToString();
            UnlockAbilityDisplay = value.UnlockAllowedByOem switch
            {
                true => "Allowed (1)",
                false => "Blocked (0 — Enable OEM Unlocking)",
                null => "Not Reported",
            };
            StatusSummary = value.Summary;
            foreach (var p in value.Prerequisites) Prerequisites.Add(p);
        }

        NotifyCommands();
    }

    [RelayCommand(CanExecute = nameof(CanInspect))]
    public async Task InspectBootloaderAsync()
    {
        if (string.IsNullOrWhiteSpace(_activeSerial) || IsBusy) return;
        IsBusy = true;
        try
        {
            var res = await _unlockService.InspectBootloaderStatusAsync(_activeSerial).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                if (res.IsSuccess)
                {
                    BootloaderStatus = res.Value;
                    SetFeedback(res.Value.Summary, res.Value.IsInBootloaderMode ? NotificationTone.Success : NotificationTone.Warning);
                }
                else
                {
                    SetFeedback(res.Error.Message, NotificationTone.Error);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            _dispatcher.Post(() => IsBusy = false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanRebootToBootloader))]
    public async Task RebootToBootloaderAsync()
    {
        if (string.IsNullOrWhiteSpace(_activeSerial) || _maintenanceService is null || IsBusy) return;
        IsBusy = true;
        try
        {
            var (_, res) = await _maintenanceService.RebootDeviceAsync(_activeSerial, RebootMode.Bootloader).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                if (res.IsSuccess)
                {
                    SetFeedback("Rebooting device to Bootloader (Fastboot) mode.", NotificationTone.Success);
                    _workspace.Notify("Rebooting device to Bootloader (Fastboot) mode.", NotificationTone.Success);
                }
                else if (res.Error.Code != ErrorCode.ConfirmationDeclined)
                {
                    SetFeedback(res.Error.Message, NotificationTone.Error);
                    _workspace.Notify(res.Error.Message, NotificationTone.Error);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            _dispatcher.Post(() => IsBusy = false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanExecuteUnlock))]
    public async Task ExecuteUnlockAsync()
    {
        if (string.IsNullOrWhiteSpace(_activeSerial) || IsBusy) return;
        IsBusy = true;
        try
        {
            using var busy = _workspace.BeginBusyOperation(
                Localization.Strings.BusyUnlockingBootloaderTitle,
                Localization.Strings.BusyUnlockingBootloaderDetail);
            var res = await _unlockService.ExecuteAuditedUnlockAsync(_activeSerial, IsAdvancedMode, AcknowledgedDataErasure).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                var tone = res.IsSuccess ? NotificationTone.Warning : NotificationTone.Error;
                SetFeedback(res.IsSuccess ? res.Value : res.Error.Message, tone);
                _workspace.Notify(FeedbackMessage, tone);
            }).ConfigureAwait(false);
        }
        finally
        {
            _dispatcher.Post(() => IsBusy = false);
        }
    }

    private void OnRegistryChanged(object? sender, EventArgs e) => _dispatcher.Post(SynchronizeDeviceState);
    private void OnModeChanged(object? sender, EventArgs e) => _dispatcher.Post(() => IsAdvancedMode = _workspace.IsAdvancedMode);
    private void OnSectionChanged(object? sender, NavigationSectionId section)
    {
        if (section == NavigationSectionId.UnlockCenter) _dispatcher.Post(SynchronizeDeviceState);
    }

    private void SynchronizeDeviceState()
    {
        var d = _deviceRegistry.SelectedDevice;
        var ok = d is not null && d.Status == DeviceStatus.Online;
        var nextSerial = ok ? d!.Serial : null;
        var nextMode = ok ? d!.Mode : (DeviceMode?)null;
        var targetChanged = !string.Equals(_activeSerial, nextSerial, StringComparison.Ordinal)
            || _lastObservedMode != nextMode;

        _activeSerial = nextSerial;
        _lastObservedMode = nextMode;
        HasSelectedDevice = ok;

        if (targetChanged)
        {
            BootloaderStatus = null;
            AcknowledgedDataErasure = false;
            LockStateDisplay = "Not Inspected";
            UnlockAbilityDisplay = "Unknown";
            StatusSummary = "Click Inspect Bootloader State to read official Fastboot lock and OEM unlock-ability variables.";
        }

        DeviceBannerText = ok
            ? $"Selected Device: {d!.DisplayName} • Mode: {d.Mode} ({d.Engine}) • Bootloader: {d.FastbootInfo?.LockState.ToString() ?? "Inspect in Fastboot"}"
            : "No online device selected. Review official OEM unlock policies and prerequisites below.";
        NotifyCommands();
    }

    private void NotifyCommands()
    {
        OnPropertyChanged(nameof(CanInspect));
        OnPropertyChanged(nameof(CanRebootToBootloader));
        OnPropertyChanged(nameof(CanExecuteUnlock));
        InspectBootloaderCommand.NotifyCanExecuteChanged();
        RebootToBootloaderCommand.NotifyCanExecuteChanged();
        ExecuteUnlockCommand.NotifyCanExecuteChanged();
    }

    private Task DispatchAsync(Action action)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _dispatcher.Post(() => { try { action(); tcs.TrySetResult(); } catch (Exception ex) { tcs.TrySetException(ex); } });
        return tcs.Task;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _deviceRegistry.StateChanged -= OnRegistryChanged;
        _workspace.ModeChanged -= OnModeChanged;
        _workspace.SectionChanged -= OnSectionChanged;
    }
}
