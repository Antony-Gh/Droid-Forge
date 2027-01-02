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

public sealed partial class RepairCenterViewModel : FeedbackViewModelBase, IDisposable
{
    private readonly IRepairCenterService _repairService;
    private readonly IDeviceRegistry _deviceRegistry;
    private readonly IWorkspaceContext _workspace;
    private readonly IHostFilePicker _filePicker;
    private readonly IClipboardService _clipboardService;
    private readonly IUiDispatcher _dispatcher;
    private readonly IDeviceMaintenanceService? _maintenanceService;
    private readonly IRootAccessService? _rootAccessService;
    private readonly ISettingsService? _settingsService;
    private readonly LogcatRingBuffer _liveBuffer = new(10_000);
    private CancellationTokenSource? _streamCts;
    private string? _activeSerial;
    private bool _disposed;
    private string _rawCapturedLogcat = string.Empty;
    private volatile bool _streamDirty;

    public static IReadOnlyList<SavedLogcatFilterPreset> BuiltInLogcatPresets { get; } =
    [
        new("All Logs", LogcatBuffer.All, LogcatSeverityLevel.Verbose, string.Empty),
        new("Crashes & Fatal", LogcatBuffer.Crash, LogcatSeverityLevel.Error, string.Empty),
        new("ANR & Watchdog", LogcatBuffer.System, LogcatSeverityLevel.Warning, "tag:ActivityManager ANR"),
        new("Companion & Mirror", LogcatBuffer.Main, LogcatSeverityLevel.Info, "DroidForge"),
    ];

    public RepairCenterViewModel(
        IRepairCenterService repairService,
        IDeviceRegistry deviceRegistry,
        IWorkspaceContext workspace,
        IHostFilePicker filePicker,
        IClipboardService clipboardService,
        IUiDispatcher dispatcher,
        IDeviceMaintenanceService? maintenanceService = null,
        IRootAccessService? rootAccessService = null,
        ISettingsService? settingsService = null)
    {
        _repairService = repairService ?? throw new ArgumentNullException(nameof(repairService));
        _deviceRegistry = deviceRegistry ?? throw new ArgumentNullException(nameof(deviceRegistry));
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _filePicker = filePicker ?? throw new ArgumentNullException(nameof(filePicker));
        _clipboardService = clipboardService ?? throw new ArgumentNullException(nameof(clipboardService));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _maintenanceService = maintenanceService;
        _rootAccessService = rootAccessService;
        _settingsService = settingsService;

        foreach (var wf in _repairService.MaintenanceWorkflows)
        {
            Workflows.Add(wf);
        }

        ReloadLogcatPresets();

        _deviceRegistry.StateChanged += OnRegistryChanged;
        _workspace.SectionChanged += OnSectionChanged;
        if (_rootAccessService is not null)
        {
            _rootAccessService.CapabilitiesChanged += OnRootCapabilitiesChanged;
        }
        if (_settingsService is not null)
        {
            _settingsService.SettingsChanged += OnSettingsChanged;
        }

        SynchronizeDeviceState();
        _ = LoadHistoryAsync();
    }

    public ObservableCollection<DeviceHealthCheckItem> HealthChecks { get; } = [];
    public ObservableCollection<DeviceHealthReport> ReportHistory { get; } = [];
    public ObservableCollection<MaintenanceWorkflowDescriptor> Workflows { get; } = [];
    public ObservableCollection<MemoryProcessUsage> TopMemoryProcesses { get; } = [];
    public ObservableCollection<SavedLogcatFilterPreset> LogcatPresets { get; } = [];
    public ObservableCollection<CrashAnrEventSummary> CrashAnrEvents { get; } = [];

    [ObservableProperty]
    private string _memorySummaryText = "Click 'Memory Info' to inspect RAM & top processes (dumpsys meminfo).";

    [ObservableProperty]
    private bool _hasMemoryDiagnostics;

    private MemoryDiagnosticsSummary? _lastMemoryDiagnostics;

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
    private LogcatSeverityLevel _selectedMinLevel = LogcatSeverityLevel.Verbose;

    [ObservableProperty]
    private bool _isStreamingLogcat;

    [ObservableProperty]
    private bool _isStreamPaused;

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
    private bool _isRootVerified;

    [ObservableProperty]
    private string _newPresetLabel = string.Empty;

    [ObservableProperty]
    private string _crashAnrPackageFilter = string.Empty;

    [ObservableProperty]
    private string _crashAnrSummaryText = "Extract DropBox, exit-info & crash buffer summaries with privacy redaction.";

    [ObservableProperty]
    private bool _hasCrashAnrEvents;

    private KernelDmesgCaptureResult? _lastDmesg;
    private CrashAnrDiagnosticsReport? _lastCrashAnr;

    public bool CanRunDeviceChecks => IsDeviceAvailable && !IsBusy;
    public bool CanSaveLogcatPreset => _settingsService is not null && !IsBusy;
    public bool CanCaptureDmesg => IsDeviceAvailable && !IsBusy && _rootAccessService is not null && IsRootVerified;
    public bool CanToggleLiveStream => IsDeviceAvailable || IsStreamingLogcat;
    public bool CanExport => (CurrentReport is not null || LastLogcat is not null || _lastMemoryDiagnostics is not null || _lastDmesg is not null || _lastCrashAnr is not null || _lastFrameJank is not null || _liveBuffer.Count > 0) && !IsBusy;
    public bool IsBufferCrash => SelectedBuffer == LogcatBuffer.Crash;
    public bool IsBufferMain => SelectedBuffer == LogcatBuffer.Main;
    public bool IsBufferSystem => SelectedBuffer == LogcatBuffer.System;
    public bool IsBufferAll => SelectedBuffer == LogcatBuffer.All;
    public bool IsLevelVerbose => SelectedMinLevel == LogcatSeverityLevel.Verbose;
    public bool IsLevelDebug => SelectedMinLevel == LogcatSeverityLevel.Debug;
    public bool IsLevelInfo => SelectedMinLevel == LogcatSeverityLevel.Info;
    public bool IsLevelWarning => SelectedMinLevel == LogcatSeverityLevel.Warning;
    public bool IsLevelError => SelectedMinLevel == LogcatSeverityLevel.Error;
    public string LiveStreamButtonLabel => IsStreamingLogcat ? "Stop Stream" : "Live Stream";
    public string PauseStreamButtonLabel => IsStreamPaused ? "Resume UI" : "Pause UI";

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
    partial void OnSelectedBufferChanged(LogcatBuffer value)
    {
        OnPropertyChanged(nameof(IsBufferCrash));
        OnPropertyChanged(nameof(IsBufferMain));
        OnPropertyChanged(nameof(IsBufferSystem));
        OnPropertyChanged(nameof(IsBufferAll));
    }

    partial void OnSelectedMinLevelChanged(LogcatSeverityLevel value)
    {
        OnPropertyChanged(nameof(IsLevelVerbose));
        OnPropertyChanged(nameof(IsLevelDebug));
        OnPropertyChanged(nameof(IsLevelInfo));
        OnPropertyChanged(nameof(IsLevelWarning));
        OnPropertyChanged(nameof(IsLevelError));
        ApplyLogcatFilter();
    }

    partial void OnIsStreamingLogcatChanged(bool value)
    {
        OnPropertyChanged(nameof(LiveStreamButtonLabel));
        OnPropertyChanged(nameof(CanToggleLiveStream));
        ToggleLiveLogcatCommand.NotifyCanExecuteChanged();
        TogglePauseLogcatCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsStreamPausedChanged(bool value)
    {
        OnPropertyChanged(nameof(PauseStreamButtonLabel));
        if (!value)
        {
            ApplyLogcatFilter();
        }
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

    [RelayCommand]
    public void SelectMinLevel(string? levelName)
    {
        if (Enum.TryParse<LogcatSeverityLevel>(levelName, ignoreCase: true, out var parsed))
        {
            SelectedMinLevel = parsed;
        }
    }

    [RelayCommand(CanExecute = nameof(CanToggleLiveStream))]
    public void ToggleLiveLogcat()
    {
        if (IsStreamingLogcat)
        {
            StopLiveStream();
            return;
        }

        if (!IsDeviceAvailable || string.IsNullOrWhiteSpace(_activeSerial))
        {
            return;
        }

        StartLiveStream(_activeSerial);
    }

    [RelayCommand(CanExecute = nameof(IsStreamingLogcat))]
    public void TogglePauseLogcat()
    {
        IsStreamPaused = !IsStreamPaused;
    }

    [RelayCommand]
    public void ClearLogcat()
    {
        _liveBuffer.Clear();
        _rawCapturedLogcat = string.Empty;
        FilteredLogcatText = string.Empty;
        LastLogcat = null;
        LogcatSummaryText = IsStreamingLogcat
            ? $"Live streaming '{SelectedBuffer}' buffer (cleared)."
            : "Capture crash, main, or system buffers or start live streaming with automatic privacy redaction.";
        NotifyCommandStates();
    }

    [RelayCommand]
    public void ApplyLogcatPreset(SavedLogcatFilterPreset? preset)
    {
        if (preset is null)
        {
            return;
        }

        var bufferChanged = SelectedBuffer != preset.Buffer;
        SelectedBuffer = preset.Buffer;
        SelectedMinLevel = preset.MinLevel;
        LogcatFilterQuery = preset.Query;
        ApplyLogcatFilter();
        if (bufferChanged && IsStreamingLogcat && !string.IsNullOrWhiteSpace(_activeSerial))
        {
            StartLiveStream(_activeSerial);
        }
    }

    [RelayCommand(CanExecute = nameof(CanSaveLogcatPreset))]
    public async Task SaveCurrentLogcatPresetAsync()
    {
        if (_settingsService is null)
        {
            return;
        }

        var label = string.IsNullOrWhiteSpace(NewPresetLabel)
            ? $"{SelectedBuffer} [{SelectedMinLevel}+]"
            : NewPresetLabel.Trim();
        var preset = new SavedLogcatFilterPreset(label, SelectedBuffer, SelectedMinLevel, (LogcatFilterQuery ?? string.Empty).Trim());
        var existing = _settingsService.Current.LogcatFilterPresets ?? [];
        var updatedList = existing
            .Where(p => !string.Equals(p.Label, preset.Label, StringComparison.OrdinalIgnoreCase))
            .Prepend(preset)
            .Take(25)
            .ToArray();

        var res = await _settingsService.UpdateAsync(_settingsService.Current with { LogcatFilterPresets = updatedList }).ConfigureAwait(true);
        if (res.IsSuccess)
        {
            NewPresetLabel = string.Empty;
            ReloadLogcatPresets();
            SetFeedback($"Saved Logcat preset '{preset.Label}'.", NotificationTone.Success);
        }
        else
        {
            SetFeedback(res.Error.Message, NotificationTone.Error);
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunDeviceChecks))]
    public async Task ExtractCrashAnrAsync()
    {
        if (string.IsNullOrWhiteSpace(_activeSerial) || IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var pkg = string.IsNullOrWhiteSpace(CrashAnrPackageFilter) ? null : CrashAnrPackageFilter.Trim();
            var res = await _repairService.ExtractCrashAnrDiagnosticsAsync(_activeSerial, pkg, PrivacyRedactionEnabled).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                if (res.IsSuccess)
                {
                    _lastCrashAnr = res.Value;
                    CrashAnrEvents.Clear();
                    foreach (var ev in res.Value.Events)
                    {
                        CrashAnrEvents.Add(ev);
                    }

                    HasCrashAnrEvents = CrashAnrEvents.Count > 0;
                    CrashAnrSummaryText = res.Value.Summary;
                    FilteredLogcatText = res.Value.RawReport;
                    LogcatSummaryText = res.Value.Summary;
                    SetFeedback(res.Value.Summary, res.Value.Events.Count > 0 ? NotificationTone.Warning : NotificationTone.Info);
                    NotifyCommandStates();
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

    [RelayCommand(CanExecute = nameof(CanRunDeviceChecks))]
    public async Task RunHealthCheckAsync()
    {
        if (string.IsNullOrWhiteSpace(_activeSerial) || IsBusy) return;
        IsBusy = true;
        try
        {
            using var busy = _workspace.BeginBusyOperation(
                Localization.Strings.BusyRunningHealthTitle,
                Localization.Strings.BusyRunningHealthDetail);
            var res = await _repairService.RunHealthReportAsync(_activeSerial).ConfigureAwait(false);
            await DispatchAsync(async () =>
            {
                if (res.IsSuccess)
                {
                    CurrentReport = res.Value;
                    var tone = res.Value.OverallStatus == HealthCheckStatus.Critical ? NotificationTone.Warning : NotificationTone.Success;
                    SetFeedback($"Health diagnostics completed: {res.Value.HealthScore}/100 ({res.Value.OverallStatus}).", tone);
                    _workspace.Notify(FeedbackMessage, tone);
                    await LoadHistoryAsync().ConfigureAwait(true);
                }
                else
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

    [RelayCommand(CanExecute = nameof(CanRunDeviceChecks))]
    public async Task InspectMemoryAsync()
    {
        if (string.IsNullOrWhiteSpace(_activeSerial) || IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var res = await _repairService.GetMemoryDiagnosticsAsync(_activeSerial).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                if (res.IsSuccess)
                {
                    _lastMemoryDiagnostics = res.Value;
                    MemorySummaryText = res.Value.OverviewSummary;
                    TopMemoryProcesses.Clear();
                    foreach (var proc in res.Value.TopProcesses)
                    {
                        TopMemoryProcesses.Add(proc);
                    }

                    HasMemoryDiagnostics = true;
                    SetFeedback(res.Value.OverviewSummary, NotificationTone.Info);
                    _workspace.Notify("Loaded read-only RAM & process memory diagnostics.", NotificationTone.Info);
                    NotifyCommandStates();
                }
                else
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

    [RelayCommand(CanExecute = nameof(CanRunDeviceChecks))]
    public async Task CaptureLogcatAsync()
    {
        if (string.IsNullOrWhiteSpace(_activeSerial) || IsBusy) return;
        StopLiveStream();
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
                    _liveBuffer.Clear();
                    foreach (var line in res.Value.Content.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                    {
                        _liveBuffer.AppendLine(line, applyPrivacyRedaction: false, _activeSerial);
                    }

                    ApplyLogcatFilter();
                    LogcatSummaryText = $"Captured {res.Value.LineCount} lines from '{res.Value.Buffer}' buffer • " +
                                        (res.Value.PrivacyRedacted
                                            ? $"Privacy filter active ({res.Value.RedactedMatches} sensitive match(es) redacted)"
                                            : "Raw unredacted output");
                    SetFeedback(LogcatSummaryText, NotificationTone.Success);
                }
                else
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

    [RelayCommand]
    public async Task CopyLogcatAsync()
    {
        if (!string.IsNullOrWhiteSpace(FilteredLogcatText))
        {
            await _clipboardService.SetTextAsync(FilteredLogcatText).ConfigureAwait(true);
            SetFeedback("Captured logcat copied to clipboard.", NotificationTone.Success);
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
                    SetFeedback(res.Value, NotificationTone.Success);
                    _workspace.Notify(res.Value, NotificationTone.Success);
                }
                else
                {
                    SetFeedback(res.Error.Message, NotificationTone.Warning);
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
        if (IsBusy) return;
        var folder = await _filePicker.PickDestinationFolderAsync("Export Diagnostics Report & Logcat").ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(folder)) return;

        IsBusy = true;
        try
        {
            using var busy = _workspace.BeginBusyOperation(
                Localization.Strings.BusyExportingDiagnosticsTitle,
                Localization.Strings.BusyExportingDiagnosticsDetail);
            var exportLogcat = LastLogcat;
            if (exportLogcat is null && _liveBuffer.Count > 0 && !string.IsNullOrWhiteSpace(_activeSerial))
            {
                var (text, matched, _, redacted) = _liveBuffer.QueryFiltered(SelectedMinLevel, LogcatFilterQuery, maxRenderedLines: 10_000);
                exportLogcat = new LogcatCaptureResult(
                    DeviceSerial: _activeSerial,
                    Buffer: SelectedBuffer,
                    LineCount: matched,
                    PrivacyRedacted: PrivacyRedactionEnabled,
                    RedactedMatches: redacted,
                    CapturedAt: DateTimeOffset.UtcNow,
                    Content: text);
            }

            var res = await _repairService.ExportDiagnosticsBundleAsync(CurrentReport, exportLogcat, _lastMemoryDiagnostics, folder).ConfigureAwait(false);
            if (res.IsSuccess && _lastDmesg is not null)
            {
                try
                {
                    var dmesgPath = Path.Combine(res.Value, "kernel-dmesg.txt");
                    var header = $"# DroidForge Root Kernel dmesg Capture (PrivacyRedacted={_lastDmesg.PrivacyRedacted}, RedactedMatches={_lastDmesg.RedactedMatches})\n";
                    await File.WriteAllTextAsync(dmesgPath, header + _lastDmesg.Content).ConfigureAwait(false);
                }
                catch
                {
                    // Best-effort attachment alongside diagnostics bundle.
                }
            }
            if (res.IsSuccess && _lastCrashAnr is not null)
            {
                try
                {
                    var (safeCrashReport, _) = LogcatPrivacyRedactor.Redact(_lastCrashAnr.RawReport, _lastCrashAnr.DeviceSerial);
                    var crashPath = Path.Combine(res.Value, "crash-anr-diagnostics.txt");
                    await File.WriteAllTextAsync(crashPath, $"# {_lastCrashAnr.Summary}\n\n{safeCrashReport}").ConfigureAwait(false);
                }
                catch
                {
                    // Best-effort attachment alongside diagnostics bundle.
                }
            }
            if (res.IsSuccess && _lastFrameJank is not null)
            {
                try
                {
                    var jankPath = Path.Combine(res.Value, "frame-jank.txt");
                    await File.WriteAllTextAsync(jankPath, $"# {_lastFrameJank.Summary}\n\n{_lastFrameJank.RawExcerpt}").ConfigureAwait(false);
                }
                catch
                {
                    // Best-effort attachment alongside diagnostics bundle.
                }
            }
            await DispatchAsync(() =>
            {
                var tone = res.IsSuccess ? NotificationTone.Success : NotificationTone.Error;
                SetFeedback(res.IsSuccess ? $"Exported diagnostics to {res.Value}" : res.Error.Message, tone);
                _workspace.Notify(FeedbackMessage, tone);
            }).ConfigureAwait(false);
        }
        finally
        {
            _dispatcher.Post(() => IsBusy = false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanCaptureDmesg))]
    public async Task CaptureDmesgAsync()
    {
        if (string.IsNullOrWhiteSpace(_activeSerial) || _rootAccessService is null || IsBusy)
        {
            return;
        }

        StopLiveStream();
        IsBusy = true;
        try
        {
            using var busy = _workspace.BeginBusyOperation(
                Localization.Strings.BusyCapturingDmesgTitle,
                Localization.Strings.BusyCapturingDmesgDetail);

            var res = await _rootAccessService.CaptureKernelDmesgAsync(_activeSerial, PrivacyRedactionEnabled).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                if (res.IsSuccess)
                {
                    _lastDmesg = res.Value;
                    _rawCapturedLogcat = res.Value.Content;
                    _liveBuffer.Clear();
                    FilteredLogcatText = res.Value.Content;
                    LogcatSummaryText = $"Captured {res.Value.LineCount} kernel dmesg line(s) via root • " +
                                        (res.Value.PrivacyRedacted
                                            ? $"Privacy filter active ({res.Value.RedactedMatches} redacted)"
                                            : "Raw kernel buffer");
                    SetFeedback(LogcatSummaryText, NotificationTone.Success);
                }
                else
                {
                    SetFeedback(res.Error.Message, NotificationTone.Error);
                    _workspace.Notify(res.Error.Message, NotificationTone.Error);
                }

                NotifyCommandStates();
            }).ConfigureAwait(false);
        }
        finally
        {
            _dispatcher.Post(() => IsBusy = false);
        }
    }

    private void OnRootCapabilitiesChanged(object? sender, RootCapabilities caps)
    {
        if (string.Equals(caps.DeviceSerial, _activeSerial, StringComparison.Ordinal))
        {
            _dispatcher.Post(() =>
            {
                IsRootVerified = caps.IsRootGranted;
                NotifyCommandStates();
            });
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunDeviceChecks))]
    public async Task CaptureScreenshotAsync()
    {
        if (string.IsNullOrWhiteSpace(_activeSerial) || _maintenanceService is null || IsBusy) return;
        var suggested = $"droidforge_screenshot_{DateTime.Now:yyyyMMdd_HHmmss}.png";
        var path = await _filePicker.PickSaveFileAsync("Save Device Screenshot", suggested, "png", "PNG Image (*.png)").ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(path)) return;

        IsBusy = true;
        try
        {
            var (_, outcome) = await _maintenanceService.CaptureScreenshotAsync(_activeSerial, path).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                var tone = outcome.IsSuccess ? NotificationTone.Success : NotificationTone.Error;
                SetFeedback(outcome.IsSuccess ? $"Screenshot saved to {outcome.Value}" : outcome.Error.Message, tone);
                _workspace.Notify(FeedbackMessage, tone);
            }).ConfigureAwait(false);
        }
        finally
        {
            _dispatcher.Post(() => IsBusy = false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunDeviceChecks))]
    public async Task CollectBugreportAsync()
    {
        if (string.IsNullOrWhiteSpace(_activeSerial) || _maintenanceService is null || IsBusy) return;
        var suggested = $"droidforge_bugreport_{DateTime.Now:yyyyMMdd_HHmmss}.zip";
        var path = await _filePicker.PickSaveFileAsync("Save ADB Bugreport", suggested, "zip", "ZIP Archive (*.zip)").ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(path)) return;

        IsBusy = true;
        try
        {
            using var busy = _workspace.BeginBusyOperation(
                Localization.Strings.BusyCollectingBugreportTitle,
                Localization.Strings.BusyCollectingBugreportGenericDetail);
            var (_, outcome) = await _maintenanceService.CaptureBugreportAsync(_activeSerial, path).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                if (outcome.IsSuccess)
                {
                    SetFeedback($"Bugreport saved to {outcome.Value}", NotificationTone.Success);
                    _workspace.Notify(FeedbackMessage, NotificationTone.Success);
                }
                else if (outcome.Error.Code != ErrorCode.ConfirmationDeclined)
                {
                    SetFeedback(outcome.Error.Message, NotificationTone.Error);
                    _workspace.Notify(FeedbackMessage, NotificationTone.Error);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            _dispatcher.Post(() => IsBusy = false);
        }
    }

    private void ApplyLogcatFilter()
    {
        if (_liveBuffer.Count > 0)
        {
            var (text, matched, total, redacted) = _liveBuffer.QueryFiltered(SelectedMinLevel, LogcatFilterQuery, maxRenderedLines: 2500);
            FilteredLogcatText = text;
            if (IsStreamingLogcat)
            {
                LogcatSummaryText = $"Live stream ({SelectedBuffer}) • Showing {matched}/{total} buffered line(s)" +
                                    (IsStreamPaused ? " [UI Paused]" : string.Empty) +
                                    (PrivacyRedactionEnabled ? $" • {redacted} redacted" : " • Raw");
            }

            return;
        }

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

    private void StartLiveStream(string serial)
    {
        StopLiveStream();
        _liveBuffer.Clear();
        _rawCapturedLogcat = string.Empty;
        FilteredLogcatText = string.Empty;
        IsStreamPaused = false;

        var cts = new CancellationTokenSource();
        _streamCts = cts;
        IsStreamingLogcat = true;
        LogcatSummaryText = $"Streaming live '{SelectedBuffer}' buffer for {serial}...";
        NotifyCommandStates();

        var token = cts.Token;
        var buffer = SelectedBuffer;
        var redact = PrivacyRedactionEnabled;

        // 80 ms UI batching loop prevents UI-thread freezes under log floods.
        _ = Task.Run(async () =>
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await Task.Delay(80, token).ConfigureAwait(false);
                    if (_streamDirty && !IsStreamPaused && !_disposed)
                    {
                        _streamDirty = false;
                        _dispatcher.Post(() =>
                        {
                            if (!token.IsCancellationRequested && !_disposed && !IsStreamPaused)
                            {
                                ApplyLogcatFilter();
                            }
                        });
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, CancellationToken.None);

        _ = Task.Run(async () =>
        {
            var res = await _repairService.StreamLogcatAsync(
                serial,
                buffer,
                tailLines: 200,
                onLine: line =>
                {
                    if (token.IsCancellationRequested || _disposed) return;
                    _liveBuffer.AppendLine(line, redact, serial);
                    _streamDirty = true;
                },
                cancellationToken: token).ConfigureAwait(false);

            _dispatcher.Post(() =>
            {
                if (!ReferenceEquals(_streamCts, cts) || _disposed) return;
                IsStreamingLogcat = false;
                IsStreamPaused = false;
                if (!token.IsCancellationRequested && !res.IsSuccess)
                {
                    SetFeedback(res.Error.Message, NotificationTone.Warning);
                    _workspace.Notify(res.Error.Message, NotificationTone.Warning);
                }

                ApplyLogcatFilter();
                NotifyCommandStates();
            });
        }, CancellationToken.None);
    }

    private void StopLiveStream()
    {
        var prev = Interlocked.Exchange(ref _streamCts, null);
        if (prev is not null)
        {
            try { prev.Cancel(); } catch (ObjectDisposedException) { } finally { prev.Dispose(); }
        }

        if (IsStreamingLogcat)
        {
            IsStreamingLogcat = false;
            IsStreamPaused = false;
            ApplyLogcatFilter();
            NotifyCommandStates();
        }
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
        var nextSerial = ok ? d!.Serial : null;
        if (!string.Equals(_activeSerial, nextSerial, StringComparison.Ordinal))
        {
            StopLiveStream();
            _lastMemoryDiagnostics = null;
            TopMemoryProcesses.Clear();
            HasMemoryDiagnostics = false;
            MemorySummaryText = "Click 'Memory Info' to inspect RAM & top processes (dumpsys meminfo).";
        }

        _activeSerial = nextSerial;
        IsDeviceAvailable = ok;
        IsRootVerified = (ok && nextSerial is not null)
            && (_rootAccessService?.GetCachedCapabilities(nextSerial)?.IsRootGranted == true);
        if (!ok)
        {
            _lastDmesg = null;
            _lastCrashAnr = null;
            CrashAnrEvents.Clear();
            HasCrashAnrEvents = false;
            _lastFrameJank = null;
            FrameJankDetail = string.Empty;
            _lastMemoryDiagnostics = null;
            TopMemoryProcesses.Clear();
            HasMemoryDiagnostics = false;
            MemorySummaryText = "Click 'Memory Info' to inspect RAM & top processes (dumpsys meminfo).";
        }
        DeviceBannerText = ok
            ? $"Active Device: {d!.DisplayName} (Android {d.Info?.AndroidVersion ?? "Unknown"}) • Authorized Diagnostics & Maintenance"
            : "Connect an authorized Android device in ADB System mode to run diagnostics and logcat capture.";
        NotifyCommandStates();
    }

    private void OnSettingsChanged(object? sender, AppSettings e) => _dispatcher.Post(ReloadLogcatPresets);

    private void ReloadLogcatPresets()
    {
        LogcatPresets.Clear();
        foreach (var builtIn in BuiltInLogcatPresets)
        {
            LogcatPresets.Add(builtIn);
        }

        if (_settingsService?.Current.LogcatFilterPresets is { } custom)
        {
            foreach (var p in custom)
            {
                LogcatPresets.Add(p);
            }
        }
    }

    private void NotifyCommandStates()
    {
        OnPropertyChanged(nameof(CanRunDeviceChecks));
        OnPropertyChanged(nameof(CanSaveLogcatPreset));
        OnPropertyChanged(nameof(CanCaptureDmesg));
        OnPropertyChanged(nameof(CanToggleLiveStream));
        OnPropertyChanged(nameof(CanExport));
        RunHealthCheckCommand.NotifyCanExecuteChanged();
        InspectMemoryCommand.NotifyCanExecuteChanged();
        ExtractCrashAnrCommand.NotifyCanExecuteChanged();
        SaveCurrentLogcatPresetCommand.NotifyCanExecuteChanged();
        CaptureLogcatCommand.NotifyCanExecuteChanged();
        CaptureDmesgCommand.NotifyCanExecuteChanged();
        ToggleLiveLogcatCommand.NotifyCanExecuteChanged();
        TogglePauseLogcatCommand.NotifyCanExecuteChanged();
        ExportDiagnosticsCommand.NotifyCanExecuteChanged();
        CaptureScreenshotCommand.NotifyCanExecuteChanged();
        CollectBugreportCommand.NotifyCanExecuteChanged();
        NotifyDeveloperV2CommandsChanged();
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
        StopLiveStream();
        _deviceRegistry.StateChanged -= OnRegistryChanged;
        _workspace.SectionChanged -= OnSectionChanged;
        if (_rootAccessService is not null)
        {
            _rootAccessService.CapabilitiesChanged -= OnRootCapabilitiesChanged;
        }
        if (_settingsService is not null)
        {
            _settingsService.SettingsChanged -= OnSettingsChanged;
        }
    }
}
