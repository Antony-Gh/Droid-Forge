using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;
using DroidForge.Modules;

namespace DroidForge.Desktop.ViewModels;

public sealed partial class RecoveryCenterViewModel : FeedbackViewModelBase, IDisposable
{
    private readonly IRecoveryCenterService _recoveryService;
    private readonly IDeviceRegistry _deviceRegistry;
    private readonly IWorkspaceContext _workspace;
    private readonly IHostFilePicker _filePicker;
    private readonly IUiDispatcher _dispatcher;
    private string? _activeSerial;
    private bool _disposed;

    public RecoveryCenterViewModel(
        IRecoveryCenterService recoveryService,
        IDeviceRegistry deviceRegistry,
        IWorkspaceContext workspace,
        IHostFilePicker filePicker,
        IUiDispatcher dispatcher)
    {
        _recoveryService = recoveryService ?? throw new ArgumentNullException(nameof(recoveryService));
        _deviceRegistry = deviceRegistry ?? throw new ArgumentNullException(nameof(deviceRegistry));
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _filePicker = filePicker ?? throw new ArgumentNullException(nameof(filePicker));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));

        foreach (var g in _recoveryService.EntryGuides) EntryGuides.Add(g);

        _deviceRegistry.StateChanged += OnRegistryChanged;
        _workspace.SectionChanged += OnSectionChanged;
        SynchronizeDeviceState();
    }

    public ObservableCollection<RecoveryEntryGuide> EntryGuides { get; } = [];
    public ObservableCollection<string> ValidationNotes { get; } = [];

    [ObservableProperty]
    private string _deviceBannerText = "Connect a device in ADB System, Recovery, or Sideload mode.";

    [ObservableProperty]
    private bool _isAdbOnline;

    [ObservableProperty]
    private bool _isInRecoveryMode;

    [ObservableProperty]
    private bool _isInSideloadMode;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _otaPackagePath = string.Empty;

    [ObservableProperty]
    private string _expectedSha256 = string.Empty;

    [ObservableProperty]
    private OtaPackageValidation? _otaValidation;

    [ObservableProperty]
    private string _otaSummaryText = "Select an official signed OTA .zip package to verify SHA-256 and inspect payload metadata.";

    [ObservableProperty]
    private string _recoveryLogText = string.Empty;

    public bool CanValidateOta => !IsBusy && !string.IsNullOrWhiteSpace(OtaPackagePath);
    public bool CanSideload => !IsBusy && IsInSideloadMode && OtaValidation?.IsValidOtaZip == true;
    public bool CanReadRecoveryLog => !IsBusy && IsInRecoveryMode;
    public bool CanRebootToRecovery => !IsBusy && IsAdbOnline;

    partial void OnOtaPackagePathChanged(string value)
    {
        OtaValidation = null;
        ValidationNotes.Clear();
        OtaSummaryText = "Select an official signed OTA .zip package to verify SHA-256 and inspect payload metadata.";
        NotifyCommands();
    }

    partial void OnExpectedSha256Changed(string value)
    {
        OtaValidation = null;
        ValidationNotes.Clear();
        if (!string.IsNullOrWhiteSpace(OtaPackagePath))
        {
            OtaSummaryText = "Expected SHA-256 changed. Re-run Validate OTA Package before sideloading.";
        }
        NotifyCommands();
    }
    partial void OnIsBusyChanged(bool value) => NotifyCommands();
    partial void OnIsAdbOnlineChanged(bool value) => NotifyCommands();
    partial void OnIsInRecoveryModeChanged(bool value) => NotifyCommands();
    partial void OnIsInSideloadModeChanged(bool value) => NotifyCommands();
    partial void OnOtaValidationChanged(OtaPackageValidation? value) => NotifyCommands();

    [RelayCommand]
    public async Task BrowseOtaPackageAsync()
    {
        var path = await _filePicker.PickFileForUploadAsync("Select Signed Android OTA Package (.zip)").ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(path))
        {
            OtaPackagePath = path;
        }
    }

    [RelayCommand(CanExecute = nameof(CanValidateOta))]
    public async Task ValidateOtaAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var res = await _recoveryService.ValidateOtaPackageAsync(OtaPackagePath, ExpectedSha256).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                ValidationNotes.Clear();
                if (res.IsSuccess)
                {
                    OtaValidation = res.Value;
                    foreach (var n in res.Value.Notes) ValidationNotes.Add(n);
                    OtaSummaryText = res.Value.IsValidOtaZip
                        ? $"Valid OTA Package • SHA-256: {res.Value.Sha256[..20]}... • Target: {res.Value.TargetDevice ?? "Unspecified"}"
                        : "Archive failed OTA structure validation.";
                    SetFeedback(OtaSummaryText, res.Value.IsValidOtaZip ? NotificationTone.Success : NotificationTone.Warning);
                }
                else
                {
                    OtaValidation = null;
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

    [RelayCommand(CanExecute = nameof(CanSideload))]
    public async Task StartSideloadAsync()
    {
        if (string.IsNullOrWhiteSpace(_activeSerial) || IsBusy) return;
        IsBusy = true;
        try
        {
            using var busy = _workspace.BeginBusyOperation(
                Localization.Strings.BusySideloadingOtaTitle,
                string.Format(Localization.Strings.BusySideloadingOtaDetailFormat, Path.GetFileName(OtaPackagePath)));
            var res = await _recoveryService.SideloadOtaPackageAsync(_activeSerial, OtaPackagePath, ExpectedSha256).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                var tone = res.IsSuccess ? NotificationTone.Success : NotificationTone.Error;
                SetFeedback(res.IsSuccess ? res.Value : res.Error.Message, tone);
                _workspace.Notify(FeedbackMessage, tone);
            }).ConfigureAwait(false);
        }
        finally
        {
            _dispatcher.Post(() => IsBusy = false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanReadRecoveryLog))]
    public async Task ReadRecoveryLogAsync()
    {
        if (string.IsNullOrWhiteSpace(_activeSerial) || IsBusy) return;
        IsBusy = true;
        try
        {
            var res = await _recoveryService.ReadRecoveryLogAsync(_activeSerial).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                if (res.IsSuccess)
                {
                    RecoveryLogText = res.Value.Content;
                    SetFeedback($"Loaded recovery log ({res.Value.SourcePath}).", NotificationTone.Success);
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

    [RelayCommand(CanExecute = nameof(CanRebootToRecovery))]
    public async Task RebootRecoveryAsync(string? mode)
    {
        if (string.IsNullOrWhiteSpace(_activeSerial) || IsBusy) return;
        var sideload = string.Equals(mode, "sideload", StringComparison.OrdinalIgnoreCase);
        IsBusy = true;
        try
        {
            var res = await _recoveryService.RebootToRecoveryModeAsync(_activeSerial, sideload).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                var msg = res.IsSuccess
                    ? (sideload ? "Rebooting device to ADB Sideload mode." : "Rebooting device to Android Recovery.")
                    : res.Error.Message;
                var tone = res.IsSuccess ? NotificationTone.Success : NotificationTone.Warning;
                SetFeedback(msg, tone);
                _workspace.Notify(msg, tone);
            }).ConfigureAwait(false);
        }
        finally
        {
            _dispatcher.Post(() => IsBusy = false);
        }
    }

    private void OnRegistryChanged(object? sender, EventArgs e) => _dispatcher.Post(SynchronizeDeviceState);
    private void OnSectionChanged(object? sender, NavigationSectionId section)
    {
        if (section == NavigationSectionId.RecoveryCenter) _dispatcher.Post(SynchronizeDeviceState);
    }

    private void SynchronizeDeviceState()
    {
        var d = _deviceRegistry.SelectedDevice;
        var isAdb = d is not null && d.Engine == DeviceEngine.Adb && d.Status == DeviceStatus.Online;
        _activeSerial = isAdb ? d!.Serial : null;
        IsAdbOnline = isAdb;
        IsInRecoveryMode = isAdb && d!.Mode == DeviceMode.Recovery;
        IsInSideloadMode = isAdb && d!.Mode == DeviceMode.Sideload;
        DeviceBannerText = d is null
            ? "No device selected. Review OEM recovery entry guides below or validate OTA packages offline."
            : $"Selected Device: {d.DisplayName} • Engine: {d.Engine} • Mode: {d.Mode}";
    }

    private void NotifyCommands()
    {
        OnPropertyChanged(nameof(CanValidateOta));
        OnPropertyChanged(nameof(CanSideload));
        OnPropertyChanged(nameof(CanReadRecoveryLog));
        OnPropertyChanged(nameof(CanRebootToRecovery));
        ValidateOtaCommand.NotifyCanExecuteChanged();
        StartSideloadCommand.NotifyCanExecuteChanged();
        ReadRecoveryLogCommand.NotifyCanExecuteChanged();
        RebootRecoveryCommand.NotifyCanExecuteChanged();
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
        _workspace.SectionChanged -= OnSectionChanged;
    }
}
