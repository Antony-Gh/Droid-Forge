using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DroidForge.Application.Operations;
using DroidForge.Application.Services;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.ValueObjects;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;
using DroidForge.Infrastructure.Storage;
using DroidForge.Platform.Abstractions;

namespace DroidForge.Desktop.ViewModels;

public sealed partial class LogsHistoryViewModel : ViewModelBase, IDisposable
{
    private readonly IOperationEngine _operationEngine;
    private readonly ILiveLogBuffer _liveLogBuffer;
    private readonly ILogExportService _logExportService;
    private readonly IConfirmationService _confirmationService;
    private readonly IPlatformService _platformService;
    private readonly IWorkspaceContext _workspace;
    private readonly IUiDispatcher _dispatcher;
    private readonly IDeviceRegistry? _deviceRegistry;
    private readonly IRuntimeStoragePaths? _runtimeStoragePaths;
    private readonly ILogLevelController? _logLevelController;
    private readonly ISettingsService? _settingsService;
    private string _lastOperationsSignature = string.Empty;
    private string _lastLogsSignature = string.Empty;
    private string _lastSessionsSignature = string.Empty;
    private int _operationsSyncQueued;
    private int _logsSyncQueued;
    private bool _syncingVerboseState;
    private bool _disposed;

    [ObservableProperty]
    private OperationItemViewModel? _selectedOperation;

    [ObservableProperty]
    private bool _hasOperations;

    [ObservableProperty]
    private bool _hasSessions;

    [ObservableProperty]
    private bool _hasSelectedOperation;

    [ObservableProperty]
    private bool _isAdvancedMode;

    [ObservableProperty]
    private string _logDirectoryPath;

    [ObservableProperty]
    private string _liveLogSearchQuery = string.Empty;

    [ObservableProperty]
    private string _selectedLogSeverityFilter = "All";

    [ObservableProperty]
    private bool _isVerboseDiagnosticsEnabled;

    [ObservableProperty]
    private bool _hasFilteredLiveLogs;

    [ObservableProperty]
    private string _liveLogSummary = string.Empty;

    public bool IsFilterAll => string.Equals(SelectedLogSeverityFilter, "All", StringComparison.Ordinal);
    public bool IsFilterDebug => string.Equals(SelectedLogSeverityFilter, "Debug", StringComparison.Ordinal);
    public bool IsFilterInfo => string.Equals(SelectedLogSeverityFilter, "Information", StringComparison.Ordinal);
    public bool IsFilterWarning => string.Equals(SelectedLogSeverityFilter, "Warning", StringComparison.Ordinal);
    public bool IsFilterError => string.Equals(SelectedLogSeverityFilter, "Error", StringComparison.Ordinal);

    public LogsHistoryViewModel(
        IOperationEngine operationEngine,
        ILiveLogBuffer liveLogBuffer,
        ILogExportService logExportService,
        IConfirmationService confirmationService,
        IPlatformService platformService,
        IWorkspaceContext workspace,
        IUiDispatcher dispatcher,
        IDeviceRegistry? deviceRegistry = null,
        IRuntimeStoragePaths? runtimeStoragePaths = null,
        ILogLevelController? logLevelController = null,
        ISettingsService? settingsService = null)
    {
        _operationEngine = operationEngine ?? throw new ArgumentNullException(nameof(operationEngine));
        _liveLogBuffer = liveLogBuffer ?? throw new ArgumentNullException(nameof(liveLogBuffer));
        _logExportService = logExportService ?? throw new ArgumentNullException(nameof(logExportService));
        _confirmationService = confirmationService ?? throw new ArgumentNullException(nameof(confirmationService));
        _platformService = platformService ?? throw new ArgumentNullException(nameof(platformService));
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _deviceRegistry = deviceRegistry;
        _runtimeStoragePaths = runtimeStoragePaths;
        _logLevelController = logLevelController;
        _settingsService = settingsService;

        _logDirectoryPath = _logExportService.LogDirectory;
        _isVerboseDiagnosticsEnabled = _logLevelController?.IsVerboseEnabled
            ?? _settingsService?.Current.VerboseDiagnosticsLogging
            ?? false;

        _operationEngine.OperationUpdated += OnOperationUpdated;
        _operationEngine.HistoryCleared += OnExternalChanged;
        _liveLogBuffer.EntryAdded += OnLogAdded;
        _liveLogBuffer.Cleared += OnExternalChanged;
        _workspace.ModeChanged += OnExternalChanged;
        _workspace.PrivacyChanged += OnExternalChanged;
        if (_deviceRegistry is not null)
        {
            _deviceRegistry.StateChanged += OnDeviceStateChanged;
        }

        if (_runtimeStoragePaths is not null)
        {
            _runtimeStoragePaths.PathsChanged += OnRuntimePathsChanged;
        }

        if (_logLevelController is not null)
        {
            _logLevelController.VerboseChanged += OnVerboseLevelChanged;
        }

        SynchronizeOperations();
        SynchronizeLiveLogs();
        _ = RefreshSessionsAsync();
    }

    partial void OnLiveLogSearchQueryChanged(string value) => SynchronizeLiveLogs();

    partial void OnSelectedLogSeverityFilterChanged(string value)
    {
        OnPropertyChanged(nameof(IsFilterAll));
        OnPropertyChanged(nameof(IsFilterDebug));
        OnPropertyChanged(nameof(IsFilterInfo));
        OnPropertyChanged(nameof(IsFilterWarning));
        OnPropertyChanged(nameof(IsFilterError));
        SynchronizeLiveLogs();
    }

    partial void OnIsVerboseDiagnosticsEnabledChanged(bool value)
    {
        if (_syncingVerboseState)
        {
            return;
        }

        _logLevelController?.SetVerbose(value);
        if (_settingsService is not null)
        {
            var updated = _settingsService.Current with { VerboseDiagnosticsLogging = value };
            _ = _settingsService.UpdateAsync(updated);
        }
    }

    [RelayCommand]
    private void SetLogSeverityFilter(string? filterKey)
    {
        if (!string.IsNullOrWhiteSpace(filterKey))
        {
            SelectedLogSeverityFilter = filterKey;
        }
    }

    public ObservableCollection<OperationItemViewModel> Operations { get; } = [];

    public ObservableCollection<DeviceSessionItemViewModel> DeviceSessions { get; } = [];

    public ObservableCollection<string> LiveLogs { get; } = [];

    partial void OnSelectedOperationChanged(OperationItemViewModel? value) =>
        HasSelectedOperation = value is not null;

    [RelayCommand]
    private async Task ExportLogsAsync()
    {
        try
        {
            var dataRoot = _runtimeStoragePaths?.EffectiveDataDirectory ?? _platformService.ApplicationDataDirectory;
            var exportDir = Path.Combine(dataRoot, "exports");
            Directory.CreateDirectory(exportDir);
            var timestamp = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var targetFile = Path.Combine(exportDir, $"droidforge-logs-{timestamp}.zip");

            var count = await _logExportService.ExportAsync(targetFile).ConfigureAwait(true);
            _workspace.Notify($"Exported {count} log file(s) to {targetFile}.", NotificationTone.Success);
        }
        catch (Exception ex)
        {
            _workspace.Notify($"Failed to export logs: {ex.Message}", NotificationTone.Error);
        }
    }

    [RelayCommand]
    private async Task ClearHistoryAsync()
    {
        var confirmed = await _confirmationService.ConfirmAsync(new ConfirmationRequest
        {
            Title = "Clear Operation History",
            Message = "Delete all completed, failed, and cancelled operation records from local SQLite history?",
            Risk = RiskLevel.Low,
            DataLossPossible = false,
            ConfirmButtonText = "Clear History",
            Details =
            [
                "Running operations are not affected.",
                "Diagnostic log files on disk are preserved until their configured retention period expires.",
            ],
        }).ConfigureAwait(true);

        if (!confirmed)
        {
            return;
        }

        await _operationEngine.ClearHistoryAsync().ConfigureAwait(true);
        _workspace.Notify("Cleared completed operation history.", NotificationTone.Success);
    }

    [RelayCommand]
    private void ClearLiveLogView() => _liveLogBuffer.Clear();

    [RelayCommand]
    private async Task RefreshSessionsAsync()
    {
        if (_deviceRegistry is null)
        {
            return;
        }

        try
        {
            var sessions = await _deviceRegistry.GetRecentSessionsAsync(50).ConfigureAwait(true);
            _dispatcher.Post(() => ApplySessions(sessions));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _workspace.Notify($"Failed to refresh session history: {ex.Message}", NotificationTone.Warning);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _operationEngine.OperationUpdated -= OnOperationUpdated;
        _operationEngine.HistoryCleared -= OnExternalChanged;
        _liveLogBuffer.EntryAdded -= OnLogAdded;
        _liveLogBuffer.Cleared -= OnExternalChanged;
        _workspace.ModeChanged -= OnExternalChanged;
        _workspace.PrivacyChanged -= OnExternalChanged;
        if (_deviceRegistry is not null)
        {
            _deviceRegistry.StateChanged -= OnDeviceStateChanged;
        }

        if (_runtimeStoragePaths is not null)
        {
            _runtimeStoragePaths.PathsChanged -= OnRuntimePathsChanged;
        }

        if (_logLevelController is not null)
        {
            _logLevelController.VerboseChanged -= OnVerboseLevelChanged;
        }
    }

    private void OnVerboseLevelChanged(object? sender, bool enabled)
    {
        if (_disposed)
        {
            return;
        }

        _dispatcher.Post(() =>
        {
            if (_disposed)
            {
                return;
            }

            _syncingVerboseState = true;
            try
            {
                IsVerboseDiagnosticsEnabled = enabled;
            }
            finally
            {
                _syncingVerboseState = false;
            }
        });
    }

    private void OnRuntimePathsChanged(object? sender, EventArgs e) =>
        _dispatcher.Post(() => LogDirectoryPath = _logExportService.LogDirectory);

    private void OnOperationUpdated(object? sender, OperationRecord e) => QueueOperationsSync();

    private void OnLogAdded(object? sender, LiveLogEntry e) => QueueLogsSync();

    private void QueueOperationsSync()
    {
        if (Interlocked.Exchange(ref _operationsSyncQueued, 1) != 0)
        {
            return;
        }

        _dispatcher.Post(() =>
        {
            Interlocked.Exchange(ref _operationsSyncQueued, 0);
            SynchronizeOperations();
        });
    }

    private void QueueLogsSync()
    {
        if (Interlocked.Exchange(ref _logsSyncQueued, 1) != 0)
        {
            return;
        }

        _dispatcher.Post(() =>
        {
            Interlocked.Exchange(ref _logsSyncQueued, 0);
            SynchronizeLiveLogs();
        });
    }

    private void OnDeviceStateChanged(object? sender, EventArgs e) => _ = RefreshSessionsAsync();

    private void OnExternalChanged(object? sender, EventArgs e) => _dispatcher.Post(() =>
    {
        SynchronizeOperations();
        SynchronizeLiveLogs();
        _ = RefreshSessionsAsync();
    });

    private void ApplySessions(IReadOnlyList<DeviceSession> sessions)
    {
        var mask = _workspace.MaskSerialNumbers;
        var sig = string.Join('|', sessions.Select(s => $"{s.Serial}:{s.IsActive}:{s.LastStatus}:{s.DisconnectedAt?.UtcTicks}")) + $"|{mask}";
        if (string.Equals(sig, _lastSessionsSignature, StringComparison.Ordinal))
        {
            return;
        }

        _lastSessionsSignature = sig;
        DeviceSessions.Clear();
        foreach (var session in sessions)
        {
            DeviceSessions.Add(new DeviceSessionItemViewModel(session, mask));
        }

        HasSessions = DeviceSessions.Count > 0;
    }

    private void SynchronizeOperations()
    {
        IsAdvancedMode = _workspace.IsAdvancedMode;
        var mask = _workspace.MaskSerialNumbers;
        var ops = _operationEngine.Operations;
        var sig = string.Join('|', ops.Select(o => $"{o.Id}:{(int)o.State}:{o.StatusMessage}:{o.Error?.Message}:{o.CancellationRequested}:{o.Log.Count}"))
            + $"|{mask}|{IsAdvancedMode}";
        if (string.Equals(sig, _lastOperationsSignature, StringComparison.Ordinal))
        {
            return;
        }

        _lastOperationsSignature = sig;
        var prevId = SelectedOperation?.Id;

        Operations.Clear();
        foreach (var op in ops)
        {
            Operations.Add(new OperationItemViewModel(op, mask, IsAdvancedMode, _operationEngine.CancelOperation));
        }

        HasOperations = Operations.Count > 0;
        SelectedOperation = prevId is not null
            ? Operations.FirstOrDefault(o => o.Id == prevId.Value) ?? Operations.FirstOrDefault()
            : Operations.FirstOrDefault();
    }

    private void SynchronizeLiveLogs()
    {
        var allEntries = _liveLogBuffer.Entries;
        var filterKey = SelectedLogSeverityFilter;
        var query = LiveLogSearchQuery?.Trim() ?? string.Empty;

        var filtered = allEntries.Where(entry =>
        {
            var severityMatches = filterKey switch
            {
                "Debug" => entry.Severity == LiveLogSeverity.Debug,
                "Information" => entry.Severity == LiveLogSeverity.Information,
                "Warning" => entry.Severity is LiveLogSeverity.Warning or LiveLogSeverity.Error,
                "Error" => entry.Severity == LiveLogSeverity.Error,
                _ => true,
            };
            if (!severityMatches)
            {
                return false;
            }

            if (string.IsNullOrEmpty(query))
            {
                return true;
            }

            return entry.Source.Contains(query, StringComparison.OrdinalIgnoreCase)
                || entry.Message.Contains(query, StringComparison.OrdinalIgnoreCase)
                || entry.Severity.ToString().Contains(query, StringComparison.OrdinalIgnoreCase);
        }).Take(150).ToArray();

        var sig = $"{filterKey}|{query}|" + string.Join('|', filtered.Select(e => $"{e.Timestamp.UtcTicks}:{e.Severity}:{e.Source}:{e.Message}"));
        HasFilteredLiveLogs = filtered.Length > 0;
        LiveLogSummary = $"{filtered.Length} / {allEntries.Count}";
        if (string.Equals(sig, _lastLogsSignature, StringComparison.Ordinal))
        {
            return;
        }

        _lastLogsSignature = sig;
        LiveLogs.Clear();
        foreach (var entry in filtered)
        {
            LiveLogs.Add($"[{entry.Timestamp.ToLocalTime():HH:mm:ss.fff}] [{entry.Severity}] ({entry.Source}) {entry.Message}");
        }
    }
}

public sealed class DeviceSessionItemViewModel
{
    public DeviceSessionItemViewModel(DeviceSession session, bool maskSerial)
    {
        ArgumentNullException.ThrowIfNull(session);
        SerialDisplay = maskSerial ? SerialMasker.Mask(session.Serial) : session.Serial;
        TransportDisplay = $"{session.ConnectionType} ({session.LastMode})";
        var startText = session.ConnectedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var endText = session.DisconnectedAt is { } ended
            ? ended.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture)
            : "Active";
        TimeWindowDisplay = $"{startText} -> {endText}";
        StatusDisplay = session.IsActive ? "ACTIVE" : session.LastStatus.ToString().ToUpperInvariant();
    }

    public string SerialDisplay { get; }

    public string TransportDisplay { get; }

    public string TimeWindowDisplay { get; }

    public string StatusDisplay { get; }
}
