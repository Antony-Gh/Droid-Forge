using System.Collections.ObjectModel;
using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DroidForge.Application.Operations;
using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.ValueObjects;
using DroidForge.Desktop.Dialogs;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;
using DroidForge.Modules;
using DroidForge.Platform.Abstractions;

namespace DroidForge.Desktop.ViewModels;

public sealed record CommandPaletteItem(
    string Id,
    string Category,
    string Title,
    string Subtitle,
    string ShortcutHint,
    Action ExecuteAction);

/// <summary>Shell ViewModel coordinating sidebar navigation, header context, Normal/Advanced mode, notifications, and modal confirmations.</summary>
public sealed partial class MainWindowViewModel : ViewModelBase, IDisposable
{
    private readonly IDeviceRegistry _deviceRegistry;
    private readonly IDeviceMaintenanceService _maintenanceService;
    private readonly IOperationEngine _operationEngine;
    private readonly IWorkspaceContext _workspace;
    private readonly ModalConfirmationService _confirmationService;
    private readonly IUiDispatcher _dispatcher;
    private readonly Dictionary<NavigationSectionId, ViewModelBase> _pages;
    private CancellationTokenSource? _notificationAutoDismissCts;

    /// <summary>Auto-dismiss timeout for shell toast messages (defaults to 4 seconds).</summary>
    public TimeSpan NotificationAutoDismissDelay { get; set; } = TimeSpan.FromSeconds(4);

    public string AppVersion { get; } = ResolveAppVersion();

    public string WindowTitle => $"DroidForge {AppVersion} — Control. Diagnose. Engineer.";

    internal static string ResolveAppVersion()
    {
        var raw = typeof(MainWindowViewModel).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(raw))
        {
            return raw.Split('+', 2)[0].Trim();
        }

        return typeof(MainWindowViewModel).Assembly.GetName().Version?.ToString() ?? "1.1.0";
    }

    [ObservableProperty]
    private ViewModelBase _currentPage;

    [ObservableProperty]
    private string _currentPageTitle = "Dashboard";

    [ObservableProperty]
    private string _currentPageSubtitle = string.Empty;

    [ObservableProperty]
    private bool _isAdvancedMode;

    [ObservableProperty]
    private string _modeLabel = "Normal Mode";

    [ObservableProperty]
    private string _activeDevicePillText = "No device selected";

    [ObservableProperty]
    private bool _hasActiveOnlineDevice;

    [ObservableProperty]
    private bool _isRefreshing;

    [ObservableProperty]
    private string _statusBarAdbText = "ADB: Checking...";

    [ObservableProperty]
    private string _statusBarDevicesText = "0 connected";

    [ObservableProperty]
    private string _statusBarOperationText = "Idle";

    [ObservableProperty]
    private string _statusBarHostText;

    [ObservableProperty]
    private bool _hasNotification;

    [ObservableProperty]
    private string _notificationText = string.Empty;

    [ObservableProperty]
    private bool _isNotificationError;

    [ObservableProperty]
    private bool _isNotificationWarning;

    [ObservableProperty]
    private bool _isNotificationSuccess;

    public bool IsNotificationInfo => HasNotification && !IsNotificationError && !IsNotificationWarning && !IsNotificationSuccess;

    [ObservableProperty]
    private ConfirmationPromptViewModel? _activeConfirmation;

    [ObservableProperty]
    private bool _hasActiveConfirmation;

    [ObservableProperty]
    private bool _isSidebarCollapsed;

    [ObservableProperty]
    private bool _isFocusMode;

    [ObservableProperty]
    private bool _isCommandPaletteOpen;

    [ObservableProperty]
    private string _commandPaletteQuery = string.Empty;

    [ObservableProperty]
    private CommandPaletteItem? _selectedPaletteItem;

    public double SidebarWidth => IsSidebarCollapsed ? 68 : 256;

    public string SidebarToggleToolTip => IsSidebarCollapsed ? "Expand navigation sidebar" : "Minimize navigation sidebar";

    partial void OnIsSidebarCollapsedChanged(bool value)
    {
        OnPropertyChanged(nameof(SidebarWidth));
        OnPropertyChanged(nameof(SidebarToggleToolTip));
    }

    [RelayCommand]
    public void ToggleSidebar() => IsSidebarCollapsed = !IsSidebarCollapsed;

    public MainWindowViewModel(
        IDeviceRegistry deviceRegistry,
        IDeviceMaintenanceService maintenanceService,
        IOperationEngine operationEngine,
        IPlatformService platformService,
        IWorkspaceContext workspace,
        ModalConfirmationService confirmationService,
        IUiDispatcher dispatcher,
        DashboardViewModel dashboardViewModel,
        DeviceManagerViewModel deviceManagerViewModel,
        ConnectionCenterViewModel connectionCenterViewModel,
        FileManagerViewModel fileManagerViewModel,
        AppManagerViewModel appManagerViewModel,
        BackupRestoreViewModel backupRestoreViewModel,
        RepairCenterViewModel repairCenterViewModel,
        FirmwareCenterViewModel firmwareCenterViewModel,
        RecoveryCenterViewModel recoveryCenterViewModel,
        UnlockCenterViewModel unlockCenterViewModel,
        LogsHistoryViewModel logsHistoryViewModel,
        SettingsViewModel settingsViewModel)
    {
        _deviceRegistry = deviceRegistry ?? throw new ArgumentNullException(nameof(deviceRegistry));
        _maintenanceService = maintenanceService ?? throw new ArgumentNullException(nameof(maintenanceService));
        _operationEngine = operationEngine ?? throw new ArgumentNullException(nameof(operationEngine));
        ArgumentNullException.ThrowIfNull(platformService);
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _confirmationService = confirmationService ?? throw new ArgumentNullException(nameof(confirmationService));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));

        _statusBarHostText = $"{platformService.OperatingSystem} • DroidForge {AppVersion}";

        _pages = new Dictionary<NavigationSectionId, ViewModelBase>
        {
            [NavigationSectionId.Dashboard] = dashboardViewModel,
            [NavigationSectionId.DeviceManager] = deviceManagerViewModel,
            [NavigationSectionId.ConnectionCenter] = connectionCenterViewModel,
            [NavigationSectionId.FileManager] = fileManagerViewModel,
            [NavigationSectionId.AppManager] = appManagerViewModel,
            [NavigationSectionId.BackupRestore] = backupRestoreViewModel,
            [NavigationSectionId.RepairCenter] = repairCenterViewModel,
            [NavigationSectionId.FirmwareCenter] = firmwareCenterViewModel,
            [NavigationSectionId.RecoveryCenter] = recoveryCenterViewModel,
            [NavigationSectionId.UnlockCenter] = unlockCenterViewModel,
            [NavigationSectionId.LogsAndHistory] = logsHistoryViewModel,
            [NavigationSectionId.Settings] = settingsViewModel,
        };

        NavigationGroup? previousGroup = null;
        foreach (var descriptor in ModuleCatalog.All)
        {
            var showGroup = previousGroup != descriptor.Group;
            previousGroup = descriptor.Group;

            if (!_pages.ContainsKey(descriptor.Id))
            {
                throw new InvalidOperationException($"No ViewModel is registered for navigation section '{descriptor.Id}'.");
            }

            NavigationItems.Add(new NavigationItemViewModel(descriptor, showGroup, _workspace.NavigateTo));
        }

        _currentPage = _pages[NavigationSectionId.Dashboard];
        _isAdvancedMode = _workspace.IsAdvancedMode;
        UpdateModeLabel(_isAdvancedMode);

        _workspace.SectionChanged += OnSectionChanged;
        _workspace.ModeChanged += OnWorkspaceModeChanged;
        _workspace.PrivacyChanged += OnRegistryChanged;
        _workspace.FocusModeChanged += OnFocusModeChanged;
        _workspace.NotificationChanged += OnNotificationChanged;
        _deviceRegistry.StateChanged += OnRegistryChanged;
        _operationEngine.OperationUpdated += OnOperationUpdated;
        _confirmationService.PromptChanged += OnConfirmationChanged;

        ApplyNavigation(NavigationSectionId.Dashboard);
        SynchronizeHeaderAndStatus();
    }

    public ObservableCollection<NavigationItemViewModel> NavigationItems { get; } = [];

    public ObservableCollection<CommandPaletteItem> FilteredPaletteItems { get; } = [];

    partial void OnCommandPaletteQueryChanged(string value) => RebuildCommandPaletteItems();

    partial void OnIsCommandPaletteOpenChanged(bool value)
    {
        if (value)
        {
            CommandPaletteQuery = string.Empty;
            RebuildCommandPaletteItems();
        }
    }

    [RelayCommand]
    public void ToggleCommandPalette() => IsCommandPaletteOpen = !IsCommandPaletteOpen;

    [RelayCommand]
    public void CloseCommandPalette() => IsCommandPaletteOpen = false;

    [RelayCommand]
    public void ExecutePaletteItem(CommandPaletteItem? item)
    {
        var target = item ?? SelectedPaletteItem ?? FilteredPaletteItems.FirstOrDefault();
        if (target is null)
        {
            return;
        }

        IsCommandPaletteOpen = false;
        target.ExecuteAction();
    }

    public void MovePaletteSelection(int delta)
    {
        if (FilteredPaletteItems.Count == 0)
        {
            SelectedPaletteItem = null;
            return;
        }

        var currentIdx = SelectedPaletteItem is null ? -1 : FilteredPaletteItems.IndexOf(SelectedPaletteItem);
        var nextIdx = currentIdx < 0
            ? (delta >= 0 ? 0 : FilteredPaletteItems.Count - 1)
            : Math.Clamp(currentIdx + delta, 0, FilteredPaletteItems.Count - 1);
        SelectedPaletteItem = FilteredPaletteItems[nextIdx];
    }

    partial void OnIsAdvancedModeChanged(bool value)
    {
        if (_workspace.IsAdvancedMode != value)
        {
            _workspace.IsAdvancedMode = value;
        }

        UpdateModeLabel(value);
    }

    [RelayCommand]
    private void ToggleAdvancedMode() => IsAdvancedMode = !IsAdvancedMode;

    [RelayCommand]
    private async Task RefreshDevicesAsync()
    {
        if (IsRefreshing)
        {
            return;
        }

        IsRefreshing = true;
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
            IsRefreshing = false;
        }
    }

    [RelayCommand]
    private void DismissNotification()
    {
        CancelNotificationAutoDismiss();
        _workspace.DismissNotification();
    }

    public void NavigateTo(NavigationSectionId section) => _workspace.NavigateTo(section);

    public void Dispose()
    {
        CancelNotificationAutoDismiss();
        _workspace.SectionChanged -= OnSectionChanged;
        _workspace.ModeChanged -= OnWorkspaceModeChanged;
        _workspace.PrivacyChanged -= OnRegistryChanged;
        _workspace.FocusModeChanged -= OnFocusModeChanged;
        _workspace.NotificationChanged -= OnNotificationChanged;
        _deviceRegistry.StateChanged -= OnRegistryChanged;
        _operationEngine.OperationUpdated -= OnOperationUpdated;
        _confirmationService.PromptChanged -= OnConfirmationChanged;

        foreach (var page in _pages.Values)
        {
            if (page is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
    }

    private void OnSectionChanged(object? sender, NavigationSectionId section) =>
        _dispatcher.Post(() => ApplyNavigation(section));

    private void OnWorkspaceModeChanged(object? sender, EventArgs e) =>
        _dispatcher.Post(() =>
        {
            IsAdvancedMode = _workspace.IsAdvancedMode;
            UpdateModeLabel(IsAdvancedMode);
        });

    private void OnRegistryChanged(object? sender, EventArgs e) =>
        _dispatcher.Post(SynchronizeHeaderAndStatus);

    private void OnFocusModeChanged(object? sender, EventArgs e) =>
        _dispatcher.Post(() => IsFocusMode = _workspace.IsFocusMode);

    private void OnOperationUpdated(object? sender, OperationRecord record) =>
        _dispatcher.Post(() =>
        {
            StatusBarOperationText = record.IsTerminal
                ? $"Last op: {record.Name} ({record.State})"
                : $"Running: {record.Name} ({record.StatusMessage})";
        });

    private void OnNotificationChanged(object? sender, EventArgs e) =>
        _dispatcher.Post(() =>
        {
            var msg = _workspace.NotificationMessage;
            HasNotification = !string.IsNullOrWhiteSpace(msg);
            NotificationText = msg ?? string.Empty;
            var tone = _workspace.NotificationTone;
            IsNotificationError = tone == NotificationTone.Error;
            IsNotificationWarning = tone == NotificationTone.Warning;
            IsNotificationSuccess = tone == NotificationTone.Success;
            OnPropertyChanged(nameof(IsNotificationInfo));

            if (HasNotification)
            {
                ScheduleNotificationAutoDismiss(NotificationText);
            }
            else
            {
                CancelNotificationAutoDismiss();
            }
        });

    private void ScheduleNotificationAutoDismiss(string expectedMessage)
    {
        CancelNotificationAutoDismiss();
        var delay = NotificationAutoDismissDelay;
        if (delay <= TimeSpan.Zero)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _notificationAutoDismissCts = cts;
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, token).ConfigureAwait(false);
                if (!token.IsCancellationRequested)
                {
                    _dispatcher.Post(() =>
                    {
                        if (!token.IsCancellationRequested
                            && HasNotification
                            && string.Equals(_workspace.NotificationMessage, expectedMessage, StringComparison.Ordinal))
                        {
                            _workspace.DismissNotification();
                        }
                    });
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, CancellationToken.None);
    }

    private void CancelNotificationAutoDismiss()
    {
        var previous = Interlocked.Exchange(ref _notificationAutoDismissCts, null);
        if (previous is not null)
        {
            try
            {
                previous.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                previous.Dispose();
            }
        }
    }

    private void OnConfirmationChanged(object? sender, EventArgs e) =>
        _dispatcher.Post(() =>
        {
            ActiveConfirmation = _confirmationService.CurrentPrompt;
            HasActiveConfirmation = ActiveConfirmation is not null;
        });

    private void ApplyNavigation(NavigationSectionId section)
    {
        var descriptor = ModuleCatalog.Get(section);
        CurrentPageTitle = descriptor.Title;
        CurrentPageSubtitle = descriptor.Subtitle;
        CurrentPage = _pages[section];

        foreach (var item in NavigationItems)
        {
            item.IsSelected = item.SectionId == section;
        }
    }

    private void SynchronizeHeaderAndStatus()
    {
        var state = _deviceRegistry.ConnectionState;
        var selected = _deviceRegistry.SelectedDevice;

        // Do not tie IsRefreshing to silent background polling (which fires every 5s and flickers the Scan Devices button).
        StatusBarAdbText = state.AdbTool.IsAvailable
            ? $"ADB {state.AdbTool.Version}"
            : $"ADB: {state.AdbTool.Status}";
        StatusBarDevicesText = $"{state.TotalConnectedDevices} connected ({state.AuthorizedDevices} authorized)";

        if (selected is null)
        {
            ActiveDevicePillText = "No active device";
            HasActiveOnlineDevice = false;
        }
        else
        {
            var serial = _workspace.MaskSerialNumbers ? SerialMasker.Mask(selected.Serial) : selected.Serial;
            ActiveDevicePillText = $"{selected.DisplayName} ({serial}) • {selected.Status}";
            HasActiveOnlineDevice = selected.Status == DeviceStatus.Online;
        }
    }

    private void UpdateModeLabel(bool advanced) =>
        ModeLabel = advanced ? Localization.Strings.ModeAdvanced : Localization.Strings.ModeNormal;

    private void RebuildCommandPaletteItems()
    {
        var allItems = new List<CommandPaletteItem>();

        foreach (var descriptor in ModuleCatalog.All)
        {
            var sec = descriptor.Id;
            allItems.Add(new CommandPaletteItem(
                Id: $"nav:{sec}",
                Category: "Navigate",
                Title: $"Go to {descriptor.Title}",
                Subtitle: descriptor.Subtitle,
                ShortcutHint: descriptor.Group.ToString(),
                ExecuteAction: () => _workspace.NavigateTo(sec)));
        }

        allItems.Add(new CommandPaletteItem(
            "action:scan",
            "Actions",
            "Scan Connected Devices",
            "Refresh ADB & Fastboot device inventory",
            "Global",
            () => _ = RefreshDevicesAsync()));

        allItems.Add(new CommandPaletteItem(
            "action:mode",
            "Actions",
            IsAdvancedMode ? "Switch to Normal Mode" : "Switch to Advanced Mode",
            "Toggle guarded system/bootloader engineering controls",
            "Mode",
            ToggleAdvancedMode));

        allItems.Add(new CommandPaletteItem(
            "action:sidebar",
            "Actions",
            IsSidebarCollapsed ? "Expand Navigation Sidebar" : "Collapse Navigation Sidebar",
            "Toggle compact navigation rail",
            "View",
            ToggleSidebar));

        allItems.Add(new CommandPaletteItem(
            "action:qr",
            "Wireless",
            "Pair Wireless Device via QR Code",
            "Generate ephemeral Android 11+ ADB Wi-Fi pairing QR code",
            "Connection",
            () =>
            {
                _workspace.NavigateTo(NavigationSectionId.ConnectionCenter);
                if (_pages[NavigationSectionId.ConnectionCenter] is ConnectionCenterViewModel cc)
                {
                    cc.StartQrPairingCommand.Execute(null);
                }
            }));

        if (HasActiveOnlineDevice)
        {
            allItems.Add(new CommandPaletteItem(
                "action:screenshot",
                "Device",
                "Capture Device Screenshot (.png)",
                "Save lossless display PNG via adb exec-out screencap -p",
                "Device",
                () =>
                {
                    _workspace.NavigateTo(NavigationSectionId.DeviceManager);
                    if (_pages[NavigationSectionId.DeviceManager] is DeviceManagerViewModel dm && dm.CaptureScreenshotCommand.CanExecute(null))
                    {
                        dm.CaptureScreenshotCommand.Execute(null);
                    }
                }));

            allItems.Add(new CommandPaletteItem(
                "action:scrcpy",
                "Device",
                "Mirror Device Screen (scrcpy)",
                "Launch external scrcpy screen mirroring window",
                "Device",
                () =>
                {
                    _workspace.NavigateTo(NavigationSectionId.DeviceManager);
                    if (_pages[NavigationSectionId.DeviceManager] is DeviceManagerViewModel dm && dm.StartMirroringCommand.CanExecute(null))
                    {
                        dm.StartMirroringCommand.Execute(null);
                    }
                }));

            allItems.Add(new CommandPaletteItem(
                "action:logcat",
                "Diagnostics",
                "Toggle Live Streaming Logcat",
                "Open Repair Center and stream real-time device logs",
                "Repair",
                () =>
                {
                    _workspace.NavigateTo(NavigationSectionId.RepairCenter);
                    if (_pages[NavigationSectionId.RepairCenter] is RepairCenterViewModel rc && rc.ToggleLiveLogcatCommand.CanExecute(null))
                    {
                        rc.ToggleLiveLogcatCommand.Execute(null);
                    }
                }));

            allItems.Add(new CommandPaletteItem(
                "action:health",
                "Diagnostics",
                "Run Device Health Check",
                "Execute multi-point Android storage, battery, PM, and security diagnostics",
                "Repair",
                () =>
                {
                    _workspace.NavigateTo(NavigationSectionId.RepairCenter);
                    if (_pages[NavigationSectionId.RepairCenter] is RepairCenterViewModel rc && rc.RunHealthCheckCommand.CanExecute(null))
                    {
                        rc.RunHealthCheckCommand.Execute(null);
                    }
                }));

            allItems.Add(new CommandPaletteItem(
                "action:installapk",
                "Applications",
                "Inspect & Install APK or App Bundle (.apk/.apks/.xapk)",
                "Open Application Manager package installer & analyzer",
                "Apps",
                () =>
                {
                    _workspace.NavigateTo(NavigationSectionId.AppManager);
                    if (_pages[NavigationSectionId.AppManager] is AppManagerViewModel am && am.InstallApkCommand.CanExecute(null))
                    {
                        am.InstallApkCommand.Execute(null);
                    }
                }));
        }

        foreach (var dev in _deviceRegistry.Devices.Where(d => d.IsConnected))
        {
            var serial = dev.Serial;
            var displaySerial = _workspace.MaskSerialNumbers ? SerialMasker.Mask(serial) : serial;
            allItems.Add(new CommandPaletteItem(
                $"device:{serial}",
                "Switch Device",
                $"Select Device: {dev.DisplayName}",
                $"{displaySerial} • {dev.Engine} / {dev.Status} / {dev.Mode}",
                dev.ConnectionType.ToString(),
                () => _deviceRegistry.SelectDevice(serial)));
        }

        var query = CommandPaletteQuery.Trim();
        var filtered = string.IsNullOrEmpty(query)
            ? allItems
            : allItems.Where(i =>
                i.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                || i.Subtitle.Contains(query, StringComparison.OrdinalIgnoreCase)
                || i.Category.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();

        FilteredPaletteItems.Clear();
        foreach (var item in filtered.Take(20))
        {
            FilteredPaletteItems.Add(item);
        }

        SelectedPaletteItem = FilteredPaletteItems.FirstOrDefault();
    }
}
