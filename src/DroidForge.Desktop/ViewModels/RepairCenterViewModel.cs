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

public sealed partial class RepairCenterViewModel : ViewModelBase, IDisposable
{
    private readonly IRepairCenterService _repairService;
    private readonly IDeviceRegistry _deviceRegistry;
    private readonly IWorkspaceContext _workspace;
    private readonly IHostFilePicker _filePicker;
    private readonly IClipboardService _clipboardService;
    private readonly IUiDispatcher _dispatcher;
    private string? _activeSerial;
    private bool _disposed;
    private string _rawCapturedLogcat = string.Empty;

    public RepairCenterViewModel(
        IRepairCenterService repairService,
        IDeviceRegistry deviceRegistry,
        IWorkspaceContext workspace,
        IHostFilePicker filePicker,
        IClipboardService clipboardService,
        IUiDispatcher dispatcher)
    {
        _repairService = repairService ?? throw new ArgumentNullException(nameof(repairService));
        _deviceRegistry = deviceRegistry ?? throw new ArgumentNullException(nameof(deviceRegistry));
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _filePicker = filePicker ?? throw new ArgumentNullException(nameof(filePicker));
        _clipboardService = clipboardService ?? throw new ArgumentNullException(nameof(clipboardService));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));

        foreach (var wf in _repairService.MaintenanceWorkflows)
        {
            Workflows.Add(wf);
        }

        _deviceRegistry.StateChanged += OnRegistryChanged;
        _workspace.SectionChanged += OnSectionChanged;

        SynchronizeDeviceState();
        _ = LoadHistoryAsync();
    }

    public ObservableCollection<DeviceHealthCheckItem> HealthChecks { get; } = [];
    public ObservableCollection<DeviceHealthReport> ReportHistory { get; } = [];
    public ObservableCollection<MaintenanceWorkflowDescriptor> Workflows { get; } = [];

    [ObservableProperty]
    private bool _isDeviceAvailable;

    [ObservableProperty]
    private string _deviceBannerText = "Connect an authorized Android device in ADB System mode to run diagnostics.";

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private DeviceHealthReport? _currentReport;

    [ObservableProperty]
    private string _healthScoreDisplay = "—";

    [ObservableProperty]
    private string _healthStatusLabel = "Not Run";

    [ObservableProperty]
    private LogcatBuffer _selectedBuffer = LogcatBuffer.Crash;

    [ObservableProperty]
    private int _selectedMaxLines = 400;

    [ObservableProperty]
    private bool _privacyRedactionEnabled = true;

    [ObservableProperty]
    private string _logcatFilterQuery = string.Empty;

    [ObservableProperty]
    private string _filteredLogcatText = string.Empty;

    [ObservableProperty]
    private string _logcatSummaryText = "Capture crash, main, or system buffers with automatic privacy redaction.";

    [ObservableProperty]
    private LogcatCaptureResult? _lastLogcat;

    [ObservableProperty]
    private string _feedbackMessage = string.Empty;

    public bool HasFeedback => !string.IsNullOrWhiteSpace(FeedbackMessage);
    public bool CanRunDeviceChecks => IsDeviceAvailable && !IsBusy;
    public bool CanExport => (CurrentReport is not null || LastLogcat is not null) && !IsBusy;
    public bool IsBufferCrash => SelectedBuffer == LogcatBuffer.Crash;
    public bool IsBufferMain => SelectedBuffer == LogcatBuffer.Main;
    public bool IsBufferSystem => SelectedBuffer == LogcatBuffer.System;

    partial void OnIsBusyChanged(bool value) => NotifyCommandStates();
    partial void OnIsDeviceAvailableChanged(bool value) => NotifyCommandStates();
    partial void OnCurrentReportChanged(DeviceHealthReport? value)
    {
        HealthChecks.Clear();
        if (value is not null)
        {
            HealthScoreDisplay = $"{value.HealthScore}/100";
            HealthStatusLabel = value.OverallStatus.ToString();
            foreach (var c in value.Checks) HealthChecks.Add(c);
        }
        else
        {
            HealthScoreDisplay = "—";
            HealthStatusLabel = "Not Run";
        }

        NotifyCommandStates();
    }

    partial void OnLastLogcatChanged(LogcatCaptureResult? value) => NotifyCommandStates();
    partial void OnFeedbackMessageChanged(string value) => OnPropertyChanged(nameof(HasFeedback));
    partial void OnSelectedBufferChanged(LogcatBuffer value)
    {
        OnPropertyChanged(nameof(IsBufferCrash));
        OnPropertyChanged(nameof(IsBufferMain));
        OnPropertyChanged(nameof(IsBufferSystem));
    }

    partial void OnLogcatFilterQueryChanged(string value) => ApplyLogcatFilter();

    [RelayCommand]
    public void SelectBuffer(string? name)
    {
        if (Enum.TryParse<LogcatBuffer>(name, ignoreCase: true, out var parsed))
        {
            SelectedBuffer = parsed;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunDeviceChecks))]
    public async Task RunHealthCheckAsync()
    {
        if (string.IsNullOrWhiteSpace(_activeSerial)) return;
        IsBusy = true;
        try
        {
            var res = await _repairService.RunHealthReportAsync(_activeSerial).ConfigureAwait(false);
            await DispatchAsync(async () =>
            {
                if (res.IsSuccess)
                {
                    CurrentReport = res.Value;
                    FeedbackMessage = $"Health diagnostics completed: {res.Value.HealthScore}/100 ({res.Value.OverallStatus}).";
                    _workspace.Notify(FeedbackMessage, res.Value.OverallStatus == HealthCheckStatus.Critical ? NotificationTone.Warning : NotificationTone.Success);
                    await LoadHistoryAsync().ConfigureAwait(true);
                }
                else
                {
                    FeedbackMessage = res.Error.Message;
                    _workspace.Notify(res.Error.Message, NotificationTone.Error);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            _dispatcher.Post(() => IsBusy = false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunDeviceChecks))]
    public async Task CaptureLogcatAsync()
    {
        if (string.IsNullOrWhiteSpace(_activeSerial)) return;
        IsBusy = true;
        try
        {
            var res = await _repairService.CaptureLogcatAsync(
                _activeSerial,
                SelectedBuffer,
                SelectedMaxLines,
                PrivacyRedactionEnabled).ConfigureAwait(false);

            await DispatchAsync(() =>
            {
                if (res.IsSuccess)
                {
                    LastLogcat = res.Value;
                    _rawCapturedLogcat = res.Value.Content;
                    ApplyLogcatFilter();
                    LogcatSummaryText = $"Captured {res.Value.LineCount} lines from '{res.Value.Buffer}' buffer • " +
                                        (res.Value.PrivacyRedacted
                                            ? $"Privacy filter active ({res.Value.RedactedMatches} sensitive match(es) redacted)"
                                            : "Raw unredacted output");
                    FeedbackMessage = LogcatSummaryText;
                }
                else
                {
                    FeedbackMessage = res.Error.Message;
                    _workspace.Notify(res.Error.Message, NotificationTone.Error);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            _dispatcher.Post(() => IsBusy = false);
        }
    }

    [RelayCommand]
    public async Task CopyLogcatAsync()
    {
        if (!string.IsNullOrWhiteSpace(FilteredLogcatText))
        {
            await _clipboardService.SetTextAsync(FilteredLogcatText).ConfigureAwait(true);
            FeedbackMessage = "Captured logcat copied to clipboard.";
        }
    }

    [RelayCommand]
    public async Task RunWorkflowAsync(MaintenanceWorkflowDescriptor? descriptor)
    {
        if (descriptor is null || IsBusy) return;
        IsBusy = true;
        try
        {
            var res = await _repairService.ExecuteMaintenanceWorkflowAsync(_activeSerial, descriptor.Kind).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                if (res.IsSuccess)
                {
                    FeedbackMessage = res.Value;
                    _workspace.Notify(res.Value, NotificationTone.Success);
                }
                else
                {
                    FeedbackMessage = res.Error.Message;
                    _workspace.Notify(res.Error.Message, NotificationTone.Warning);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            _dispatcher.Post(() => IsBusy = false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanExport))]
    public async Task ExportDiagnosticsAsync()
    {
        var folder = await _filePicker.PickDestinationFolderAsync("Export Diagnostics Report & Logcat").ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(folder)) return;

        var res = await _repairService.ExportDiagnosticsBundleAsync(CurrentReport, LastLogcat, folder).ConfigureAwait(false);
        await DispatchAsync(() =>
        {
            FeedbackMessage = res.IsSuccess ? $"Exported diagnostics to {res.Value}" : res.Error.Message;
            _workspace.Notify(FeedbackMessage, res.IsSuccess ? NotificationTone.Success : NotificationTone.Error);
        }).ConfigureAwait(false);
    }

    private void ApplyLogcatFilter()
    {
        if (string.IsNullOrWhiteSpace(LogcatFilterQuery))
        {
            FilteredLogcatText = _rawCapturedLogcat;
            return;
        }

        var q = LogcatFilterQuery.Trim();
        var matching = _rawCapturedLogcat
            .Split('\n')
            .Where(line => line.Contains(q, StringComparison.OrdinalIgnoreCase));
        FilteredLogcatText = string.Join('\n', matching);
    }

    private async Task LoadHistoryAsync()
    {
        var res = await _repairService.GetReportHistoryAsync(20).ConfigureAwait(false);
        if (!res.IsSuccess) return;

        await DispatchAsync(() =>
        {
            ReportHistory.Clear();
            foreach (var r in res.Value) ReportHistory.Add(r);
        }).ConfigureAwait(false);
    }

    private void OnRegistryChanged(object? sender, EventArgs e) => _dispatcher.Post(SynchronizeDeviceState);

    private void OnSectionChanged(object? sender, NavigationSectionId section)
    {
        if (section == NavigationSectionId.RepairCenter)
        {
            _dispatcher.Post(() =>
            {
                SynchronizeDeviceState();
                _ = LoadHistoryAsync();
            });
        }
    }

    private void SynchronizeDeviceState()
    {
        var d = _deviceRegistry.SelectedDevice;
        var ok = d is not null && d.Engine == DeviceEngine.Adb && d.Status == DeviceStatus.Online && d.Mode == DeviceMode.System;
        _activeSerial = ok ? d!.Serial : null;
        IsDeviceAvailable = ok;
        DeviceBannerText = ok
            ? $"Active Device: {d!.DisplayName} (Android {d.Info?.AndroidVersion ?? "Unknown"}) • Authorized Diagnostics & Maintenance"
            : "Connect an authorized Android device in ADB System mode to run diagnostics and logcat capture.";
    }

    private void NotifyCommandStates()
    {
        OnPropertyChanged(nameof(CanRunDeviceChecks));
        OnPropertyChanged(nameof(CanExport));
        RunHealthCheckCommand.NotifyCanExecuteChanged();
        CaptureLogcatCommand.NotifyCanExecuteChanged();
        ExportDiagnosticsCommand.NotifyCanExecuteChanged();
    }

    private Task DispatchAsync(Action action)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _dispatcher.Post(() => { try { action(); tcs.TrySetResult(); } catch (Exception ex) { tcs.TrySetException(ex); } });
        return tcs.Task;
    }

    private Task DispatchAsync(Func<Task> action)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _dispatcher.Post(async () => { try { await action().ConfigureAwait(true); tcs.TrySetResult(); } catch (Exception ex) { tcs.TrySetException(ex); } });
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
