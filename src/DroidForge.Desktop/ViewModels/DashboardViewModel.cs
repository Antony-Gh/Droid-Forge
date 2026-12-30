using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DroidForge.Application.Operations;
using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Desktop.Converters;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;
using DroidForge.Modules;

namespace DroidForge.Desktop.ViewModels;

/// <summary>Primary Dashboard ViewModel backed strictly by live <see cref="IDeviceRegistry"/> and <see cref="IOperationEngine"/> state.</summary>
public sealed partial class DashboardViewModel : ViewModelBase, IDisposable
{
    private readonly IDeviceRegistry _deviceRegistry;
    private readonly IDeviceMaintenanceService _maintenanceService;
    private readonly IOperationEngine _operationEngine;
    private readonly IDiagnosticsService _diagnosticsService;
    private readonly ILiveLogBuffer _liveLogBuffer;
    private readonly IWorkspaceContext _workspace;
    private readonly IUiDispatcher _dispatcher;
    private readonly ICompanionSessionService? _companionSessionService;

    private string _lastDeviceCardsSignature = string.Empty;
    private string _lastOperationsSignature = string.Empty;
    private string _lastLogsSignature = string.Empty;
    private bool _isManualRefresh;
    private bool _disposed;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RefreshDevicesCommand))]
    [NotifyCanExecuteChangedFor(nameof(RedetectToolsCommand))]
    [NotifyCanExecuteChangedFor(nameof(RebootSelectedSystemCommand))]
    private bool _isBusyMaintenance;

    [ObservableProperty]
    private int _connectedCount;

    [ObservableProperty]
    private int _authorizedCount;

    [ObservableProperty]
    private int _unauthorizedCount;

    [ObservableProperty]
    private int _offlineCount;

    [ObservableProperty]
    private bool _isScanning;

    [ObservableProperty]
    private bool _hasConnectedDevices;

    [ObservableProperty]
    private bool _showEmptyState;

    [ObservableProperty]
    private bool _showAdbUnavailableBanner;

    [ObservableProperty]
    private string _adbBannerTitle = string.Empty;

    [ObservableProperty]
    private string _adbBannerMessage = string.Empty;

    [ObservableProperty]
    private bool _showAttentionBanner;

    [ObservableProperty]
    private string _attentionBannerMessage = string.Empty;

    [ObservableProperty]
    private bool _showScanErrorBanner;

    [ObservableProperty]
    private string _scanErrorMessage = string.Empty;

    [ObservableProperty]
    private string _adbStatusBadge = "Checking...";

    [ObservableProperty]
    private string _adbVersionSummary = "Detecting...";

    [ObservableProperty]
    private bool _isAdbReady;

    [ObservableProperty]
    private string _fastbootStatusBadge = "Checking...";

    [ObservableProperty]
    private string _fastbootVersionSummary = "Detecting...";

    [ObservableProperty]
    private bool _isFastbootReady;

    [ObservableProperty]
    private string _connectionSummaryText = "Initializing...";

    [ObservableProperty]
    private string _appHealthLabel = "Checking";

    [ObservableProperty]
    private bool _isAppHealthy;

    [ObservableProperty]
    private bool _hasSelectedDevice;

    [ObservableProperty]
    private DeviceCardViewModel? _selectedDeviceCard;

    [ObservableProperty]
    private string _selectedSecurityPatch = "Unavailable";

    [ObservableProperty]
    private string _selectedBuildFingerprint = "Unavailable";

    [ObservableProperty]
    private bool _canRebootSelected;

    [ObservableProperty]
    private bool _isAdvancedMode;

    [ObservableProperty]
    private string _adbExecutablePath = "Not resolved";

    [ObservableProperty]
    private string _adbProtocolVersion = "Unavailable";

    [ObservableProperty]
    private string _usbMonitorSummary = "Periodic Polling";

    [ObservableProperty]
    private string _lastScanMetrics = "No scan completed yet";

    public DashboardViewModel(
        IDeviceRegistry deviceRegistry,
        IDeviceMaintenanceService maintenanceService,
        IOperationEngine operationEngine,
        IDiagnosticsService diagnosticsService,
        ILiveLogBuffer liveLogBuffer,
        IWorkspaceContext workspace,
        IUiDispatcher dispatcher,
        ICompanionSessionService? companionSessionService = null)
    {
        _deviceRegistry = deviceRegistry ?? throw new ArgumentNullException(nameof(deviceRegistry));
        _maintenanceService = maintenanceService ?? throw new ArgumentNullException(nameof(maintenanceService));
        _operationEngine = operationEngine ?? throw new ArgumentNullException(nameof(operationEngine));
        _diagnosticsService = diagnosticsService ?? throw new ArgumentNullException(nameof(diagnosticsService));
        _liveLogBuffer = liveLogBuffer ?? throw new ArgumentNullException(nameof(liveLogBuffer));
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _companionSessionService = companionSessionService;

        _deviceRegistry.StateChanged += OnExternalChanged;
        _operationEngine.OperationUpdated += OnOperationUpdated;
        _operationEngine.HistoryCleared += OnExternalChanged;
        _liveLogBuffer.EntryAdded += OnLogAdded;
        _liveLogBuffer.Cleared += OnExternalChanged;
        _workspace.ModeChanged += OnExternalChanged;
        _workspace.PrivacyChanged += OnExternalChanged;

        Synchronize();
    }

    public ObservableCollection<DeviceCardViewModel> DeviceCards { get; } = [];

    public ObservableCollection<OperationItemViewModel> RecentOperations { get; } = [];

    public ObservableCollection<string> RecentErrors { get; } = [];

    public ObservableCollection<string> LiveLogPreview { get; } = [];

    public bool HasRecentErrors => RecentErrors.Count > 0;

    public bool HasRecentOperations => RecentOperations.Count > 0;

    private bool CanRefreshOrMaintain => !IsBusyMaintenance && !_isManualRefresh;
    private bool CanRebootSelectedDevice => !IsBusyMaintenance && CanRebootSelected;

    [RelayCommand(CanExecute = nameof(CanRefreshOrMaintain))]
    private async Task RefreshDevicesAsync()
    {
        if (_isManualRefresh || IsBusyMaintenance)
        {
            return;
        }

        _isManualRefresh = true;
        IsScanning = true;
        RefreshDevicesCommand.NotifyCanExecuteChanged();
        RedetectToolsCommand.NotifyCanExecuteChanged();
        RebootSelectedSystemCommand.NotifyCanExecuteChanged();
        try
        {
            var (_, outcome) = await _maintenanceService.ScanDevicesAsync().ConfigureAwait(true);
            if (!outcome.IsSuccess)
            {
                _workspace.Notify(outcome.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            _isManualRefresh = false;
            RefreshDevicesCommand.NotifyCanExecuteChanged();
            RedetectToolsCommand.NotifyCanExecuteChanged();
            RebootSelectedSystemCommand.NotifyCanExecuteChanged();
            Synchronize();
        }
    }

    [RelayCommand(CanExecute = nameof(CanRefreshOrMaintain))]
    private async Task RedetectToolsAsync()
    {
        if (IsBusyMaintenance)
        {
            return;
        }

        IsBusyMaintenance = true;
        try
        {
            var (_, outcome) = await _maintenanceService.RedetectToolsAsync().ConfigureAwait(true);
            if (outcome.IsSuccess)
            {
                _workspace.Notify("Platform tool detection completed.", NotificationTone.Success);
            }
            else
            {
                _workspace.Notify(outcome.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsBusyMaintenance = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRebootSelectedDevice))]
    private async Task RebootSelectedSystemAsync()
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (selected is null || IsBusyMaintenance)
        {
            return;
        }

        IsBusyMaintenance = true;
        try
        {
            var (_, outcome) = await _maintenanceService.RebootDeviceAsync(selected.Serial, RebootMode.System).ConfigureAwait(true);
            if (outcome.IsSuccess)
            {
                _workspace.Notify($"Sent reboot command to {selected.DisplayName}.", NotificationTone.Success);
            }
            else if (outcome.Error.Code != ErrorCode.ConfirmationDeclined)
            {
                _workspace.Notify(outcome.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsBusyMaintenance = false;
        }
    }

    [RelayCommand]
    private void OpenDeviceManager() => _workspace.NavigateTo(NavigationSectionId.DeviceManager);

    [RelayCommand]
    private void OpenConnectionCenter() => _workspace.NavigateTo(NavigationSectionId.ConnectionCenter);

    [RelayCommand]
    private void OpenSettings() => _workspace.NavigateTo(NavigationSectionId.Settings);

    [RelayCommand]
    private void OpenHistory() => _workspace.NavigateTo(NavigationSectionId.LogsAndHistory);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _deviceRegistry.StateChanged -= OnExternalChanged;
        _operationEngine.OperationUpdated -= OnOperationUpdated;
        _operationEngine.HistoryCleared -= OnExternalChanged;
        _liveLogBuffer.EntryAdded -= OnLogAdded;
        _liveLogBuffer.Cleared -= OnExternalChanged;
        _workspace.ModeChanged -= OnExternalChanged;
        _workspace.PrivacyChanged -= OnExternalChanged;
    }

    private void OnExternalChanged(object? sender, EventArgs e) => _dispatcher.Post(Synchronize);

    private void OnOperationUpdated(object? sender, OperationRecord e) => _dispatcher.Post(SynchronizeOperations);

    private void OnLogAdded(object? sender, LiveLogEntry e) => _dispatcher.Post(SynchronizeLogs);

    private void Synchronize()
    {
        var state = _deviceRegistry.ConnectionState;
        var devices = _deviceRegistry.Devices;
        var selected = _deviceRegistry.SelectedDevice;
        var mask = _workspace.MaskSerialNumbers;
        var adv = _workspace.IsAdvancedMode;

        IsAdvancedMode = adv;
        // Only surface scanning state on initial startup scan or explicit manual refresh, not silent 5s background polling.
        var showScanningIndicator = _isManualRefresh || (state.IsScanning && state.LastScan.CompletedAt is null);
        IsScanning = showScanningIndicator;
        ConnectedCount = state.TotalConnectedDevices;
        AuthorizedCount = state.AuthorizedDevices;
        UnauthorizedCount = state.UnauthorizedDevices;
        OfflineCount = state.OfflineDevices;

        IsAdbReady = state.AdbTool.IsAvailable;
        AdbStatusBadge = state.AdbTool.Status switch
        {
            ToolStatus.Available => "Ready",
            ToolStatus.NotFound => "Missing",
            ToolStatus.Invalid => "Invalid",
            ToolStatus.ConfiguredPathInvalid => "Path Invalid",
            _ => "Checking",
        };
        AdbVersionSummary = state.AdbTool.IsAvailable
            ? $"v{state.AdbTool.Version} ({state.AdbTool.Source})"
            : state.AdbTool.Message ?? "Not detected";
        AdbExecutablePath = state.AdbTool.Path ?? "Not resolved";
        AdbProtocolVersion = DisplayFormatters.OrUnavailable(state.AdbTool.ProtocolVersion);

        IsFastbootReady = state.FastbootTool.IsAvailable;
        FastbootStatusBadge = state.FastbootTool.Status switch
        {
            ToolStatus.Available => "Ready",
            ToolStatus.NotFound => "Missing",
            ToolStatus.Invalid or ToolStatus.ConfiguredPathInvalid => "Invalid",
            _ => "Checking",
        };
        FastbootVersionSummary = state.FastbootTool.IsAvailable
            ? $"v{state.FastbootTool.Version} • {state.FastbootDevices} bootloader device(s)"
            : state.FastbootTool.Message ?? "Not detected";

        UsbMonitorSummary = state.UsbMonitorDescription;

        ShowAdbUnavailableBanner = !state.AdbTool.IsAvailable && !state.FastbootTool.IsAvailable;
        if (ShowAdbUnavailableBanner)
        {
            AdbBannerTitle = state.AdbTool.Status == ToolStatus.NotFound
                ? "Android Debug Bridge (ADB) Was Not Found"
                : "ADB Installation Could Not Be Validated";
            AdbBannerMessage = state.AdbTool.Message ?? "Install official Android SDK Platform-Tools or configure the adb binary path in Settings.";
        }

        ShowScanErrorBanner = !ShowAdbUnavailableBanner && state.LastScan.Error is not null;
        ScanErrorMessage = state.LastScan.Error?.Message ?? string.Empty;

        if (state.UnauthorizedDevices > 0)
        {
            ShowAttentionBanner = true;
            AttentionBannerMessage = $"{state.UnauthorizedDevices} connected device(s) require USB debugging authorization on the phone screen.";
        }
        else if (state.PermissionBlockedDevices > 0)
        {
            ShowAttentionBanner = true;
            AttentionBannerMessage = $"{state.PermissionBlockedDevices} device(s) cannot be opened due to host USB permission restrictions.";
        }
        else if (state.OfflineDevices > 0)
        {
            ShowAttentionBanner = true;
            AttentionBannerMessage = $"{state.OfflineDevices} device(s) reported offline. Reconnect the USB cable or restart the ADB server.";
        }
        else
        {
            ShowAttentionBanner = false;
            AttentionBannerMessage = string.Empty;
        }

        ConnectionSummaryText = !state.AdbTool.IsAvailable
            ? "ADB unavailable"
            : showScanningIndicator
                ? "Scanning ADB transports..."
                : state.TotalConnectedDevices == 0
                    ? "Ready — No devices connected"
                    : $"{state.AuthorizedDevices} of {state.TotalConnectedDevices} device(s) authorized";

        LastScanMetrics = state.LastScan.CompletedAt is { } completed
            ? $"Last scan at {completed.ToLocalTime():HH:mm:ss} ({state.LastScan.Duration.TotalMilliseconds:0} ms)"
            : "Initial scan pending";

        var cardsSignature = BuildDeviceCardsSignature(devices, selected?.Serial, mask, adv);
        if (!string.Equals(cardsSignature, _lastDeviceCardsSignature, StringComparison.Ordinal))
        {
            _lastDeviceCardsSignature = cardsSignature;
            DeviceCards.Clear();
            foreach (var dev in devices)
            {
                var isSel = selected is not null && string.Equals(selected.Serial, dev.Serial, StringComparison.Ordinal);
                DeviceCards.Add(new DeviceCardViewModel(dev, isSel, mask, adv, _deviceRegistry.SelectDevice));
            }

            if (selected is not null)
            {
                SelectedDeviceCard = new DeviceCardViewModel(selected, true, mask, adv, _deviceRegistry.SelectDevice);
            }
            else
            {
                SelectedDeviceCard = null;
            }
        }

        HasConnectedDevices = DeviceCards.Count > 0;
        ShowEmptyState = !IsScanning && !ShowAdbUnavailableBanner && DeviceCards.Count == 0;

        if (selected is not null)
        {
            HasSelectedDevice = true;
            SelectedSecurityPatch = DisplayFormatters.OrUnavailable(selected.Info?.SecurityPatch);
            SelectedBuildFingerprint = DisplayFormatters.OrUnavailable(selected.Info?.BuildFingerprint);
            CanRebootSelected = selected.Capabilities.CanReboot;
        }
        else
        {
            HasSelectedDevice = false;
            SelectedSecurityPatch = "Unavailable";
            SelectedBuildFingerprint = "Unavailable";
            CanRebootSelected = false;
        }

        var diagnostics = _diagnosticsService.Evaluate(state, devices, mask);
        var hasErrors = diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
        var hasWarnings = diagnostics.Any(d => d.Severity == DiagnosticSeverity.Warning);
        IsAppHealthy = !hasErrors;
        AppHealthLabel = hasErrors
            ? "Action Required"
            : hasWarnings
                ? "Attention Needed"
                : "Healthy";

        SynchronizeOperations();
        SynchronizeLogs();
        SynchronizeTelemetryAndComparison();
    }

    private void SynchronizeOperations()
    {
        var mask = _workspace.MaskSerialNumbers;
        var adv = _workspace.IsAdvancedMode;
        var ops = _operationEngine.Operations;
        var scanErr = _deviceRegistry.ConnectionState.LastScan.Error?.Message;

        var opsSig = string.Join('|', ops.Take(6).Select(o => $"{o.Id}:{(int)o.State}:{o.StatusMessage}:{o.Error?.Message}:{o.CancellationRequested}:{o.Log.Count}"))
            + $"|{scanErr}|{mask}|{adv}";
        if (string.Equals(opsSig, _lastOperationsSignature, StringComparison.Ordinal))
        {
            return;
        }

        _lastOperationsSignature = opsSig;

        RecentOperations.Clear();
        foreach (var op in ops.Take(6))
        {
            RecentOperations.Add(new OperationItemViewModel(op, mask, adv, _operationEngine.CancelOperation));
        }

        RecentErrors.Clear();
        if (scanErr is not null)
        {
            RecentErrors.Add($"[Scan] {scanErr}");
        }

        foreach (var failed in ops.Where(o => o.State == OperationState.Failed && o.Error is not null).Take(4))
        {
            RecentErrors.Add($"[{failed.Name}] {failed.Error!.Message}");
        }

        OnPropertyChanged(nameof(HasRecentOperations));
        OnPropertyChanged(nameof(HasRecentErrors));
    }

    private void SynchronizeLogs()
    {
        var entries = _liveLogBuffer.Entries.Take(10).ToArray();
        var sig = string.Join('|', entries.Select(e => $"{e.Timestamp.UtcTicks}:{e.Severity}:{e.Message}"));
        if (string.Equals(sig, _lastLogsSignature, StringComparison.Ordinal))
        {
            return;
        }

        _lastLogsSignature = sig;
        LiveLogPreview.Clear();
        foreach (var entry in entries)
        {
            LiveLogPreview.Add($"[{entry.Timestamp.ToLocalTime():HH:mm:ss}] [{entry.Severity}] ({entry.Source}) {entry.Message}");
        }
    }

    private static string BuildDeviceCardsSignature(
        IReadOnlyList<DroidForge.Core.Models.AndroidDevice> devices,
        string? selectedSerial,
        bool mask,
        bool adv)
    {
        var sb = new System.Text.StringBuilder(256);
        sb.Append(selectedSerial ?? string.Empty).Append('|').Append(mask).Append('|').Append(adv);
        foreach (var d in devices)
        {
            sb.Append(';').Append(d.Serial)
              .Append(',').Append((int)d.Status)
              .Append(',').Append((int)d.Mode)
              .Append(',').Append((int)d.Engine)
              .Append(',').Append((int)d.ConnectionType)
              .Append(',').Append(d.DisplayName)
              .Append(',').Append(d.Info?.AndroidVersion)
              .Append(',').Append(d.Info?.SdkLevel)
              .Append(',').Append(d.Info?.Battery?.Percent)
              .Append(',').Append(d.Info?.Storage?.AvailableBytes)
              .Append(',').Append(d.Info?.SharedStorage?.AvailableBytes)
              .Append(',').Append(d.StateMessage);
        }

        return sb.ToString();
    }
}
