using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DroidForge.Application.Operations;
using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.ValueObjects;
using DroidForge.Desktop.Dialogs;
using DroidForge.Desktop.Localization;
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
    private OperationRecord? _lastOperationRecord;
    private bool _disposed;

    /// <summary>Auto-dismiss timeout for shell toast messages (defaults to 4 seconds).</summary>
    public TimeSpan NotificationAutoDismissDelay { get; set; } = TimeSpan.FromSeconds(4);

    public string AppVersion { get; } = ResolveAppVersion();

    public string WindowTitle => $"{Strings.AppTitle} {AppVersion} — {Strings.AppTagline}";

    public FlowDirection WorkspaceFlowDirection => LocalizationService.Instance.CurrentFlowDirection;

    internal static string ResolveAppVersion() =>
        AppVersionResolver.Resolve(typeof(MainWindowViewModel).Assembly);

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
    private string _statusBarAdbText = Strings.StatusAdbChecking;

    [ObservableProperty]
    private string _statusBarDevicesText = "0 connected";

    [ObservableProperty]
    private string _statusBarOperationText = Strings.StatusOpIdle;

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
    [NotifyPropertyChangedFor(nameof(IsShellInteractive), nameof(ShowBusyOverlay))]
    private bool _hasActiveConfirmation;

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(HasActiveBusyOperation),
        nameof(ShowBusyOverlay),
        nameof(BusyDialogTitle),
        nameof(BusyDialogDetail),
        nameof(HasBusyDialogDetail),
        nameof(HasDeterminateBusyProgress),
        nameof(BusyProgressValue),
        nameof(BusyProgressPercentText),
        nameof(CanCancelBusyOperation),
        nameof(IsShellInteractive))]
    private BusyOperationSnapshot? _activeBusyOperation;

    public bool HasActiveBusyOperation => ActiveBusyOperation is not null;

    public bool CanCancelBusyOperation => ActiveBusyOperation?.CanCancel == true;

    partial void OnActiveBusyOperationChanged(BusyOperationSnapshot? value) =>
        CancelBusyOperationCommand.NotifyCanExecuteChanged();

    [RelayCommand(CanExecute = nameof(CanCancelBusyOperation))]
    public void CancelBusyOperation() => _workspace.CancelActiveBusyOperation();

    public bool ShowBusyOverlay => HasActiveBusyOperation && !HasActiveConfirmation && !IsCommandPaletteOpen;

    public string BusyDialogTitle => ActiveBusyOperation?.Title ?? string.Empty;

    public string BusyDialogDetail => ActiveBusyOperation?.Detail ?? string.Empty;

    public bool HasBusyDialogDetail => !string.IsNullOrWhiteSpace(BusyDialogDetail);

    public bool HasDeterminateBusyProgress => ActiveBusyOperation?.ProgressPercent is not null;

    public double BusyProgressValue => Math.Clamp(ActiveBusyOperation?.ProgressPercent ?? 0.0, 0.0, 100.0);

    public string BusyProgressPercentText => HasDeterminateBusyProgress ? $"{BusyProgressValue:0}%" : string.Empty;

    [ObservableProperty]
    private bool _isSidebarCollapsed;

    [ObservableProperty]
    private bool _isFocusMode;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsShellInteractive), nameof(ShowBusyOverlay))]
    private bool _isCommandPaletteOpen;

    public bool IsShellInteractive => !HasActiveConfirmation && !IsCommandPaletteOpen && !HasActiveBusyOperation;

    [ObservableProperty]
    private string _commandPaletteQuery = string.Empty;

    [ObservableProperty]
    private CommandPaletteItem? _selectedPaletteItem;

    public double SidebarWidth => IsSidebarCollapsed ? 68 : 256;

    public string SidebarToggleToolTip => IsSidebarCollapsed ? Strings.SidebarExpandToolTip : Strings.SidebarCollapseToolTip;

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
        _workspace.BusyOperationChanged += OnBusyOperationChanged;
        _deviceRegistry.StateChanged += OnRegistryChanged;
        _operationEngine.OperationUpdated += OnOperationUpdated;
        _confirmationService.PromptChanged += OnConfirmationChanged;
        LocalizationService.Instance.LanguageChanged += OnLocalizationChanged;

        ActiveBusyOperation = _workspace.ActiveBusyOperation;
        ApplyNavigation(NavigationSectionId.Dashboard);
        SynchronizeHeaderAndStatus();
    }

    public ObservableCollection<NavigationItemViewModel> NavigationItems { get; } = [];

    public ObservableCollection<CommandPaletteItem> FilteredPaletteItems { get; } = [];

    partial void OnCommandPaletteQueryChanged(string value) => RebuildCommandPaletteItems();

    partial void OnIsCommandPaletteOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(IsShellInteractive));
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
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelNotificationAutoDismiss();
        _workspace.SectionChanged -= OnSectionChanged;
        _workspace.ModeChanged -= OnWorkspaceModeChanged;
        _workspace.PrivacyChanged -= OnRegistryChanged;
        _workspace.FocusModeChanged -= OnFocusModeChanged;
        _workspace.NotificationChanged -= OnNotificationChanged;
        _workspace.BusyOperationChanged -= OnBusyOperationChanged;
        _deviceRegistry.StateChanged -= OnRegistryChanged;
        _operationEngine.OperationUpdated -= OnOperationUpdated;
        _confirmationService.PromptChanged -= OnConfirmationChanged;
        LocalizationService.Instance.LanguageChanged -= OnLocalizationChanged;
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
            _lastOperationRecord = record;
            RefreshOperationStatusText();
        });

    private void RefreshOperationStatusText()
    {
        if (_lastOperationRecord is null)
        {
            StatusBarOperationText = Strings.StatusOpIdle;
            return;
        }

        StatusBarOperationText = _lastOperationRecord.IsTerminal
            ? string.Format(
                LocalizationService.Instance.CurrentCulture,
                Strings.StatusOpLastFormat,
                _lastOperationRecord.Name,
                _lastOperationRecord.State)
            : string.Format(
                LocalizationService.Instance.CurrentCulture,
                Strings.StatusOpRunningFormat,
                _lastOperationRecord.Name,
                _lastOperationRecord.StatusMessage);
    }

    private void OnLocalizationChanged(object? sender, EventArgs e) =>
        _dispatcher.Post(() =>
        {
            OnPropertyChanged(nameof(WorkspaceFlowDirection));
            OnPropertyChanged(nameof(WindowTitle));
            OnPropertyChanged(nameof(SidebarToggleToolTip));
            UpdateModeLabel(IsAdvancedMode);

            foreach (var item in NavigationItems)
            {
                item.RefreshLocalization();
            }

            var descriptor = ModuleCatalog.Get(_workspace.CurrentSection);
            CurrentPageTitle = Strings.GetModuleTitle(descriptor.Id, descriptor.Title);
            CurrentPageSubtitle = Strings.GetModuleSubtitle(descriptor.Id, descriptor.Subtitle);

            SynchronizeHeaderAndStatus();
            RefreshOperationStatusText();

            if (IsCommandPaletteOpen)
            {
                RebuildCommandPaletteItems();
            }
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

    private void OnBusyOperationChanged(object? sender, EventArgs e) =>
        _dispatcher.Post(() =>
        {
            if (!_disposed)
            {
                ActiveBusyOperation = _workspace.ActiveBusyOperation;
            }
        });

    private void ApplyNavigation(NavigationSectionId section)
    {
        var descriptor = ModuleCatalog.Get(section);
        CurrentPageTitle = Strings.GetModuleTitle(descriptor.Id, descriptor.Title);
        CurrentPageSubtitle = Strings.GetModuleSubtitle(descriptor.Id, descriptor.Subtitle);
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
        var culture = LocalizationService.Instance.CurrentCulture;

        // Do not tie IsRefreshing to silent background polling (which fires every 5s and flickers the Scan Devices button).
        StatusBarAdbText = state.AdbTool.IsAvailable
            ? string.Format(culture, Strings.StatusAdbVersionFormat, state.AdbTool.Version)
            : string.Format(culture, Strings.StatusAdbStatusFormat, state.AdbTool.Status);
        StatusBarDevicesText = string.Format(
            culture,
            Strings.StatusDevicesConnectedFormat,
            state.TotalConnectedDevices,
            state.AuthorizedDevices);

        if (selected is null)
        {
            ActiveDevicePillText = Strings.ActiveDeviceNone;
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
        ModeLabel = advanced ? Strings.ModeAdvanced : Strings.ModeNormal;

    private void RebuildCommandPaletteItems()
    {
        var allItems = new List<CommandPaletteItem>();
        var culture = LocalizationService.Instance.CurrentCulture;

        foreach (var descriptor in ModuleCatalog.All)
        {
            var sec = descriptor.Id;
            var localizedTitle = Strings.GetModuleTitle(sec, descriptor.Title);
            var localizedSubtitle = Strings.GetModuleSubtitle(sec, descriptor.Subtitle);
            allItems.Add(new CommandPaletteItem(
                Id: $"nav:{sec}",
                Category: Strings.PaletteCategoryNavigate,
                Title: string.Format(culture, Strings.PaletteGoToFormat, localizedTitle),
                Subtitle: localizedSubtitle,
                ShortcutHint: descriptor.Group.ToString(),
                ExecuteAction: () => _workspace.NavigateTo(sec)));
        }

        allItems.Add(new CommandPaletteItem(
            "action:scan",
            Strings.PaletteCategoryActions,
            Strings.PaletteActionScanTitle,
            Strings.PaletteActionScanSubtitle,
            Strings.PaletteHintGlobal,
            () => _ = RefreshDevicesAsync()));

        allItems.Add(new CommandPaletteItem(
            "action:mode",
            Strings.PaletteCategoryActions,
            IsAdvancedMode ? Strings.PaletteActionModeNormalTitle : Strings.PaletteActionModeAdvancedTitle,
            Strings.PaletteActionModeSubtitle,
            Strings.PaletteHintMode,
            ToggleAdvancedMode));

        allItems.Add(new CommandPaletteItem(
            "action:sidebar",
            Strings.PaletteCategoryActions,
            IsSidebarCollapsed ? Strings.PaletteActionSidebarExpandTitle : Strings.PaletteActionSidebarCollapseTitle,
            Strings.PaletteActionSidebarSubtitle,
            Strings.PaletteHintView,
            ToggleSidebar));

        allItems.Add(new CommandPaletteItem(
            "action:qr",
            Strings.PaletteCategoryWireless,
            Strings.PaletteActionQrTitle,
            Strings.PaletteActionQrSubtitle,
            Strings.PaletteHintConnection,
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
                Strings.PaletteCategoryDevice,
                Strings.PaletteActionScreenshotTitle,
                Strings.PaletteActionScreenshotSubtitle,
                Strings.PaletteHintDevice,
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
                Strings.PaletteCategoryDevice,
                Strings.PaletteActionScrcpyTitle,
                Strings.PaletteActionScrcpySubtitle,
                Strings.PaletteHintDevice,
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
                Strings.PaletteCategoryDiagnostics,
                Strings.PaletteActionLogcatTitle,
                Strings.PaletteActionLogcatSubtitle,
                Strings.PaletteHintRepair,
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
                Strings.PaletteCategoryDiagnostics,
                Strings.PaletteActionHealthTitle,
                Strings.PaletteActionHealthSubtitle,
                Strings.PaletteHintRepair,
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
                Strings.PaletteCategoryApplications,
                Strings.PaletteActionInstallApkTitle,
                Strings.PaletteActionInstallApkSubtitle,
                Strings.PaletteHintApps,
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
                Strings.PaletteCategorySwitchDevice,
                string.Format(culture, Strings.PaletteSelectDeviceFormat, dev.DisplayName),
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

        CommandPaletteTruncationHint = filtered.Count > 20
            ? $"Showing top 20 of {filtered.Count} matches — type to filter."
            : string.Empty;
        OnPropertyChanged(nameof(HasCommandPaletteTruncation));
        SelectedPaletteItem = FilteredPaletteItems.FirstOrDefault();
    }

    [ObservableProperty]
    private string _commandPaletteTruncationHint = string.Empty;

    public bool HasCommandPaletteTruncation => !string.IsNullOrWhiteSpace(CommandPaletteTruncationHint);
}
