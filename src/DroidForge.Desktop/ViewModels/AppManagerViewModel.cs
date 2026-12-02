using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using DroidForge.Core.ValueObjects;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;
using DroidForge.Modules;

namespace DroidForge.Desktop.ViewModels;

/// <summary>Presentation item for a single installed Android package in Application Manager.</summary>
public sealed class PackageItemViewModel
{
    public PackageItemViewModel(AndroidPackageSummary summary)
    {
        Summary = summary ?? throw new ArgumentNullException(nameof(summary));
        PackageName = summary.PackageName.Value;
        ShortName = DeriveShortName(summary.PackageName.Value);
        CategoryLabel = summary.IsSystemApp ? "System" : "User";
        StatusLabel = summary.IsDisabled ? "Disabled" : "Enabled";
        InstallerDisplay = string.IsNullOrWhiteSpace(summary.InstallerPackage)
            ? "Sideloaded / Preinstalled"
            : summary.InstallerPackage;
        BaseApkPath = summary.BaseApkPath ?? "Unavailable";
    }

    public AndroidPackageSummary Summary { get; }

    public string PackageName { get; }

    public string ShortName { get; }

    public string CategoryLabel { get; }

    public string StatusLabel { get; }

    public string InstallerDisplay { get; }

    public string BaseApkPath { get; }

    public bool IsSystemApp => Summary.IsSystemApp;

    public bool IsUserApp => !Summary.IsSystemApp;

    public bool IsDisabled => Summary.IsDisabled;

    public bool IsEnabled => !Summary.IsDisabled;

    public bool IsProtectedSystemPackage => Summary.IsProtectedSystemPackage;

    private static string DeriveShortName(string packageName)
    {
        var parts = packageName.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return packageName;
        }

        var last = parts[^1];
        if ((last.Equals("android", StringComparison.OrdinalIgnoreCase)
             || last.Equals("app", StringComparison.OrdinalIgnoreCase)
             || last.Equals("mobile", StringComparison.OrdinalIgnoreCase))
            && parts.Length >= 2)
        {
            last = parts[^2];
        }

        return char.ToUpperInvariant(last[0]) + last[1..];
    }
}

/// <summary>
/// Presentation-layer ViewModel for Milestone 2C — Application Manager.
/// Manages package discovery, scope/search filtering, on-demand <c>dumpsys package</c> inspection,
/// single &amp; split APK installation, confirmation-gated uninstall/disable, force-stop, and APK export.
/// </summary>
public sealed partial class AppManagerViewModel : ViewModelBase, IDisposable
{
    private readonly IAppManagerService _appManagerService;
    private readonly IDeviceRegistry _deviceRegistry;
    private readonly IWorkspaceContext _workspace;
    private readonly IHostFilePicker _hostFilePicker;
    private readonly IUiDispatcher _dispatcher;
    private readonly IClipboardService? _clipboardService;

    private readonly List<PackageItemViewModel> _allPackages = [];
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _detailsCts;
    private CancellationTokenSource? _feedbackCts;
    private long _loadGeneration;
    private long _detailsGeneration;
    private string? _activeSerial;
    private bool _hasAttemptedLoadForDevice;
    private bool _disposed;

    /// <summary>Auto-dismiss delay for App Manager feedback toasts (defaults to 4 seconds).</summary>
    public TimeSpan FeedbackAutoDismissDelay { get; set; } = TimeSpan.FromSeconds(4);

    [ObservableProperty]
    private bool _isDeviceAvailable;

    [ObservableProperty]
    private string _deviceTitle = "No device selected";

    [ObservableProperty]
    private string _deviceUnavailableMessage = "Connect an online Android device over ADB (System mode) to inspect and manage installed applications.";

    [ObservableProperty]
    private bool _isLoadingPackages;

    [ObservableProperty]
    private bool _isLoadingDetails;

    [ObservableProperty]
    private bool _isOperationRunning;

    [ObservableProperty]
    private bool _isAdvancedMode;

    [ObservableProperty]
    private PackageListScope _selectedScope = PackageListScope.User;

    [ObservableProperty]
    private string _searchQuery = string.Empty;

    [ObservableProperty]
    private PackageItemViewModel? _selectedPackage;

    [ObservableProperty]
    private AndroidPackageDetails? _selectedDetails;

    [ObservableProperty]
    private string _statusSummary = "Select an online ADB device to load installed packages.";

    [ObservableProperty]
    private string _errorMessage = string.Empty;

    [ObservableProperty]
    private string _feedbackMessage = string.Empty;

    [ObservableProperty]
    private bool _isFeedbackSuccess;

    [ObservableProperty]
    private bool _isFeedbackWarning;

    [ObservableProperty]
    private bool _isFeedbackError;

    // Install options
    [ObservableProperty]
    private bool _replaceExistingOnInstall = true;

    [ObservableProperty]
    private bool _grantPermissionsOnInstall;

    [ObservableProperty]
    private bool _allowDowngradeOnInstall;

    [ObservableProperty]
    private bool _allowTestApksOnInstall;

    [ObservableProperty]
    private int _userAppCount;

    [ObservableProperty]
    private int _systemAppCount;

    [ObservableProperty]
    private int _disabledAppCount;

    [ObservableProperty]
    private int _totalPackageCount;

    public AppManagerViewModel(
        IAppManagerService appManagerService,
        IDeviceRegistry deviceRegistry,
        IWorkspaceContext workspace,
        IHostFilePicker hostFilePicker,
        IUiDispatcher dispatcher,
        IClipboardService? clipboardService = null)
    {
        _appManagerService = appManagerService ?? throw new ArgumentNullException(nameof(appManagerService));
        _deviceRegistry = deviceRegistry ?? throw new ArgumentNullException(nameof(deviceRegistry));
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _hostFilePicker = hostFilePicker ?? throw new ArgumentNullException(nameof(hostFilePicker));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _clipboardService = clipboardService;

        _isAdvancedMode = _workspace.IsAdvancedMode;

        _deviceRegistry.StateChanged += OnRegistryStateChanged;
        _workspace.ModeChanged += OnWorkspaceModeChanged;
        _workspace.SectionChanged += OnWorkspaceSectionChanged;

        SynchronizeDeviceContext(triggerLoadIfActive: _workspace.CurrentSection == NavigationSectionId.AppManager);
    }

    public ObservableCollection<PackageItemViewModel> VisiblePackages { get; } = [];

    public ObservableCollection<string> SelectedApkPaths { get; } = [];

    public ObservableCollection<string> SelectedPermissions { get; } = [];

    public bool HasPackages => VisiblePackages.Count > 0;

    public bool HasSelectedPackage => SelectedPackage is not null;

    public bool HasSelectedApkPaths => SelectedApkPaths.Count > 0;

    public bool HasSelectedPermissions => SelectedPermissions.Count > 0;

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    public bool HasFeedback => !string.IsNullOrWhiteSpace(FeedbackMessage);

    public bool IsFeedbackInfo => HasFeedback && !IsFeedbackSuccess && !IsFeedbackWarning && !IsFeedbackError;

    public bool HasSearchQuery => !string.IsNullOrWhiteSpace(SearchQuery);

    public bool IsScopeUser => SelectedScope == PackageListScope.User;

    public bool IsScopeSystem => SelectedScope == PackageListScope.System;

    public bool IsScopeDisabled => SelectedScope == PackageListScope.Disabled;

    public bool IsScopeAll => SelectedScope == PackageListScope.All;

    public bool CanRefresh => IsDeviceAvailable && !IsLoadingPackages && !IsOperationRunning;

    public bool CanInstallApk => IsDeviceAvailable && !IsOperationRunning;

    public bool CanExportApk => IsDeviceAvailable && !IsOperationRunning && SelectedPackage is not null;

    public bool CanForceStop => IsDeviceAvailable && !IsOperationRunning && SelectedPackage is not null;

    public bool CanUninstallSelected => IsDeviceAvailable
        && !IsOperationRunning
        && SelectedPackage is { IsProtectedSystemPackage: false } pkg
        && (!pkg.IsSystemApp || IsAdvancedMode);

    public bool CanToggleEnableSelected => IsDeviceAvailable
        && !IsOperationRunning
        && SelectedPackage is { } pkg
        && (pkg.IsDisabled || (!pkg.IsProtectedSystemPackage && (!pkg.IsSystemApp || IsAdvancedMode)));

    public string ToggleEnableLabel => SelectedPackage is { IsDisabled: true } ? "Enable" : "Disable";

    public string UninstallLabel => SelectedPackage is { IsSystemApp: true } ? "Remove (User 0)" : "Uninstall";

    public string DetailsVersionDisplay => SelectedDetails is { VersionName: not null } d
        ? (d.VersionCode is { } vc ? $"{d.VersionName} (code {vc})" : d.VersionName)
        : (SelectedDetails?.VersionCode?.ToString() ?? "Unavailable");

    public string DetailsSdkDisplay => SelectedDetails is { } d && (d.TargetSdk is not null || d.MinSdk is not null)
        ? $"Target API {d.TargetSdk?.ToString() ?? "?"} • Min API {d.MinSdk?.ToString() ?? "?"}"
        : "Unavailable";

    public string DetailsInstallerDisplay => SelectedDetails?.InstallerPackage
        ?? SelectedPackage?.InstallerDisplay
        ?? "Unavailable";

    public string DetailsFirstInstallDisplay => SelectedDetails?.FirstInstallTime ?? "Unavailable";

    public string DetailsLastUpdateDisplay => SelectedDetails?.LastUpdateTime ?? "Unavailable";

    public string DetailsDataDirDisplay => SelectedDetails?.DataDir ?? "Unavailable";

    public string DetailsPermissionsSummary => SelectedDetails is { } d
        ? $"{d.GrantedPermissions.Count} granted / {d.RequestedPermissions.Count} requested"
        : "Unavailable";

    partial void OnSelectedScopeChanged(PackageListScope value)
    {
        OnPropertyChanged(nameof(IsScopeUser));
        OnPropertyChanged(nameof(IsScopeSystem));
        OnPropertyChanged(nameof(IsScopeDisabled));
        OnPropertyChanged(nameof(IsScopeAll));
        ApplyFilter();
    }

    partial void OnSearchQueryChanged(string value)
    {
        OnPropertyChanged(nameof(HasSearchQuery));
        ApplyFilter();
    }

    partial void OnSelectedPackageChanged(PackageItemViewModel? value)
    {
        SelectedDetails = null;
        SelectedApkPaths.Clear();
        SelectedPermissions.Clear();
        NotifyActionStatesChanged();

        if (value is not null && IsDeviceAvailable && !string.IsNullOrWhiteSpace(_activeSerial))
        {
            _ = LoadSelectedDetailsAsync(_activeSerial, value.Summary.PackageName);
        }
    }

    partial void OnSelectedDetailsChanged(AndroidPackageDetails? value)
    {
        SelectedApkPaths.Clear();
        SelectedPermissions.Clear();
        if (value is not null)
        {
            foreach (var p in value.ApkPaths)
            {
                SelectedApkPaths.Add(p);
            }

            foreach (var perm in value.RequestedPermissions.Take(40))
            {
                var granted = value.GrantedPermissions.Contains(perm, StringComparer.Ordinal);
                SelectedPermissions.Add(granted ? $"✓ {perm}" : $"• {perm}");
            }
        }

        NotifyDetailsPropertiesChanged();
    }

    partial void OnIsLoadingPackagesChanged(bool value) => NotifyActionStatesChanged();

    partial void OnIsOperationRunningChanged(bool value) => NotifyActionStatesChanged();

    partial void OnIsDeviceAvailableChanged(bool value) => NotifyActionStatesChanged();

    partial void OnIsAdvancedModeChanged(bool value) => NotifyActionStatesChanged();

    partial void OnErrorMessageChanged(string value) => OnPropertyChanged(nameof(HasError));

    partial void OnFeedbackMessageChanged(string value)
    {
        OnPropertyChanged(nameof(HasFeedback));
        OnPropertyChanged(nameof(IsFeedbackInfo));
    }

    [RelayCommand]
    public void SelectScope(string? scopeName)
    {
        if (Enum.TryParse<PackageListScope>(scopeName, ignoreCase: true, out var scope))
        {
            SelectedScope = scope;
        }
    }

    [RelayCommand]
    public void ClearSearch() => SearchQuery = string.Empty;

    [RelayCommand]
    public void DismissFeedback()
    {
        CancelFeedbackAutoDismiss();
        FeedbackMessage = string.Empty;
        IsFeedbackSuccess = false;
        IsFeedbackWarning = false;
        IsFeedbackError = false;
    }

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    public async Task RefreshPackagesAsync()
    {
        var serial = _activeSerial;
        if (!IsDeviceAvailable || string.IsNullOrWhiteSpace(serial))
        {
            return;
        }

        CancelAndDispose(ref _loadCts);
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        var generation = Interlocked.Increment(ref _loadGeneration);
        var token = cts.Token;

        _hasAttemptedLoadForDevice = true;
        IsLoadingPackages = true;
        ErrorMessage = string.Empty;
        StatusSummary = "Enumerating installed Android packages...";

        try
        {
            var res = await _appManagerService.ListPackagesAsync(serial, token).ConfigureAwait(false);
            if (_disposed || token.IsCancellationRequested || generation != Interlocked.Read(ref _loadGeneration))
            {
                return;
            }

            await DispatchAsync(() =>
            {
                if (_disposed || generation != Interlocked.Read(ref _loadGeneration))
                {
                    return;
                }

                IsLoadingPackages = false;
                if (!res.IsSuccess)
                {
                    ErrorMessage = res.Error.Message;
                    StatusSummary = "Package enumeration failed.";
                    return;
                }

                var previousPkg = SelectedPackage?.PackageName;
                _allPackages.Clear();
                foreach (var pkg in res.Value)
                {
                    _allPackages.Add(new PackageItemViewModel(pkg));
                }

                UserAppCount = _allPackages.Count(p => p.IsUserApp);
                SystemAppCount = _allPackages.Count(p => p.IsSystemApp);
                DisabledAppCount = _allPackages.Count(p => p.IsDisabled);
                TotalPackageCount = _allPackages.Count;

                ApplyFilter(previousPkg);
                StatusSummary = $"{TotalPackageCount} packages ({UserAppCount} user • {SystemAppCount} system • {DisabledAppCount} disabled)";
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await DispatchAsync(() =>
            {
                if (generation == Interlocked.Read(ref _loadGeneration))
                {
                    IsLoadingPackages = false;
                }
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await DispatchAsync(() =>
            {
                if (generation == Interlocked.Read(ref _loadGeneration))
                {
                    IsLoadingPackages = false;
                    ErrorMessage = $"Unexpected error loading packages: {ex.Message}";
                    StatusSummary = "Package enumeration failed.";
                }
            }).ConfigureAwait(false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanInstallApk))]
    public async Task InstallApkAsync()
    {
        var serial = _activeSerial;
        if (!CanInstallApk || string.IsNullOrWhiteSpace(serial))
        {
            return;
        }

        IsOperationRunning = true;
        try
        {
            var picked = await _hostFilePicker.PickApkFilesForInstallAsync(
                "Select APK or Split APK Bundle (*.apk) to install",
                CancellationToken.None).ConfigureAwait(true);

            if (picked.Count == 0)
            {
                SetFeedback("APK installation cancelled (no file selected).", success: false, warning: false, error: false);
                return;
            }

            if (!string.Equals(_activeSerial, serial, StringComparison.Ordinal) || !IsDeviceAvailable)
            {
                SetFeedback("Target device changed before installation started; aborted.", success: false, warning: true, error: false);
                return;
            }

            SetFeedback(
                picked.Count == 1
                    ? $"Installing '{Path.GetFileName(picked[0])}'..."
                    : $"Installing split APK bundle ({picked.Count} APKs)...",
                success: false,
                warning: false,
                error: false);

            var options = new ApkInstallOptions
            {
                ReplaceExisting = ReplaceExistingOnInstall,
                AllowDowngrade = AllowDowngradeOnInstall,
                GrantRuntimePermissions = GrantPermissionsOnInstall,
                AllowTestPackages = AllowTestApksOnInstall,
            };

            var (_, outcome) = await _appManagerService.InstallApksAsync(serial, picked, options).ConfigureAwait(true);
            if (!outcome.IsSuccess)
            {
                SetFeedback(outcome.Error.Message, success: false, warning: false, error: true);
                return;
            }

            SetFeedback(
                picked.Count == 1
                    ? $"Installed '{Path.GetFileName(picked[0])}' successfully."
                    : $"Installed {picked.Count} split APKs successfully.",
                success: true,
                warning: false,
                error: false);

            await RefreshPackagesAsync().ConfigureAwait(true);
        }
        finally
        {
            IsOperationRunning = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanUninstallSelected))]
    public async Task UninstallSelectedAsync()
    {
        var serial = _activeSerial;
        var target = SelectedPackage;
        if (!CanUninstallSelected || string.IsNullOrWhiteSpace(serial) || target is null)
        {
            return;
        }

        IsOperationRunning = true;
        try
        {
            var (_, outcome) = await _appManagerService.UninstallPackageAsync(
                serial,
                target.Summary,
                keepData: false,
                allowSystemUserUninstall: IsAdvancedMode).ConfigureAwait(true);

            if (!outcome.IsSuccess)
            {
                if (outcome.Error.Code == ErrorCode.ConfirmationDeclined)
                {
                    SetFeedback($"Uninstall cancelled — '{target.PackageName}' was preserved.", success: false, warning: false, error: false);
                    return;
                }

                SetFeedback($"Uninstall failed: {outcome.Error.Message}", success: false, warning: false, error: true);
                return;
            }

            SetFeedback($"Uninstalled '{target.PackageName}'.", success: true, warning: false, error: false);
            await RefreshPackagesAsync().ConfigureAwait(true);
        }
        finally
        {
            IsOperationRunning = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanToggleEnableSelected))]
    public async Task ToggleEnableSelectedAsync()
    {
        var serial = _activeSerial;
        var target = SelectedPackage;
        if (!CanToggleEnableSelected || string.IsNullOrWhiteSpace(serial) || target is null)
        {
            return;
        }

        var nextEnabled = target.IsDisabled;
        IsOperationRunning = true;
        try
        {
            var (_, outcome) = await _appManagerService.SetPackageEnabledAsync(
                serial,
                target.Summary,
                enabled: nextEnabled,
                allowSystemModification: IsAdvancedMode).ConfigureAwait(true);

            if (!outcome.IsSuccess)
            {
                if (outcome.Error.Code == ErrorCode.ConfirmationDeclined)
                {
                    SetFeedback("Package state change cancelled.", success: false, warning: false, error: false);
                    return;
                }

                SetFeedback($"Could not {(nextEnabled ? "enable" : "disable")} '{target.PackageName}': {outcome.Error.Message}", success: false, warning: false, error: true);
                return;
            }

            SetFeedback($"{(nextEnabled ? "Enabled" : "Disabled")} '{target.PackageName}'.", success: true, warning: false, error: false);
            await RefreshPackagesAsync().ConfigureAwait(true);
        }
        finally
        {
            IsOperationRunning = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanForceStop))]
    public async Task ForceStopSelectedAsync()
    {
        var serial = _activeSerial;
        var target = SelectedPackage;
        if (!CanForceStop || string.IsNullOrWhiteSpace(serial) || target is null)
        {
            return;
        }

        IsOperationRunning = true;
        try
        {
            var (_, outcome) = await _appManagerService.ForceStopPackageAsync(serial, target.Summary.PackageName).ConfigureAwait(true);
            if (!outcome.IsSuccess)
            {
                SetFeedback($"Force stop failed: {outcome.Error.Message}", success: false, warning: false, error: true);
                return;
            }

            SetFeedback($"Force-stopped '{target.PackageName}'.", success: true, warning: false, error: false);
        }
        finally
        {
            IsOperationRunning = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanExportApk))]
    public async Task ExportSelectedApkAsync()
    {
        var serial = _activeSerial;
        var target = SelectedPackage;
        if (!CanExportApk || string.IsNullOrWhiteSpace(serial) || target is null)
        {
            return;
        }

        IsOperationRunning = true;
        try
        {
            var folder = await _hostFilePicker.PickDestinationFolderAsync(
                $"Export APK for {target.PackageName}",
                CancellationToken.None).ConfigureAwait(true);

            if (string.IsNullOrWhiteSpace(folder))
            {
                SetFeedback("APK export cancelled.", success: false, warning: false, error: false);
                return;
            }

            SetFeedback($"Exporting '{target.PackageName}.apk'...", success: false, warning: false, error: false);
            var (_, outcome) = await _appManagerService.ExportApkAsync(serial, target.Summary, folder).ConfigureAwait(true);
            if (!outcome.IsSuccess)
            {
                SetFeedback($"APK export failed: {outcome.Error.Message}", success: false, warning: false, error: true);
                return;
            }

            SetFeedback($"Exported APK to '{outcome.Value}'.", success: true, warning: false, error: false);
        }
        finally
        {
            IsOperationRunning = false;
        }
    }

    [RelayCommand]
    public async Task CopyPackageNameAsync()
    {
        if (SelectedPackage is null || _clipboardService is null)
        {
            return;
        }

        var ok = await _clipboardService.SetTextAsync(SelectedPackage.PackageName).ConfigureAwait(true);
        if (ok)
        {
            SetFeedback($"Copied package name: {SelectedPackage.PackageName}", success: true, warning: false, error: false);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _deviceRegistry.StateChanged -= OnRegistryStateChanged;
        _workspace.ModeChanged -= OnWorkspaceModeChanged;
        _workspace.SectionChanged -= OnWorkspaceSectionChanged;
        CancelAndDispose(ref _loadCts);
        CancelAndDispose(ref _detailsCts);
        CancelFeedbackAutoDismiss();
    }

    private async Task LoadSelectedDetailsAsync(string serial, AndroidPackageName packageName)
    {
        CancelAndDispose(ref _detailsCts);
        var cts = new CancellationTokenSource();
        _detailsCts = cts;
        var gen = Interlocked.Increment(ref _detailsGeneration);
        var token = cts.Token;

        IsLoadingDetails = true;
        try
        {
            var res = await _appManagerService.GetPackageDetailsAsync(serial, packageName, token).ConfigureAwait(false);
            if (_disposed || token.IsCancellationRequested || gen != Interlocked.Read(ref _detailsGeneration))
            {
                return;
            }

            await DispatchAsync(() =>
            {
                if (_disposed || gen != Interlocked.Read(ref _detailsGeneration))
                {
                    return;
                }

                IsLoadingDetails = false;
                if (res.IsSuccess)
                {
                    SelectedDetails = res.Value;
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            await DispatchAsync(() =>
            {
                if (gen == Interlocked.Read(ref _detailsGeneration))
                {
                    IsLoadingDetails = false;
                }
            }).ConfigureAwait(false);
        }
    }

    private void ApplyFilter(string? preservePackageName = null)
    {
        var query = SearchQuery.Trim();
        IEnumerable<PackageItemViewModel> filtered = SelectedScope switch
        {
            PackageListScope.User => _allPackages.Where(p => p.IsUserApp),
            PackageListScope.System => _allPackages.Where(p => p.IsSystemApp),
            PackageListScope.Disabled => _allPackages.Where(p => p.IsDisabled),
            _ => _allPackages,
        };

        if (!string.IsNullOrEmpty(query))
        {
            filtered = filtered.Where(p =>
                p.PackageName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || p.ShortName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || p.InstallerDisplay.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        var items = filtered.ToArray();
        VisiblePackages.Clear();
        foreach (var item in items)
        {
            VisiblePackages.Add(item);
        }

        OnPropertyChanged(nameof(HasPackages));
        if (!string.IsNullOrWhiteSpace(preservePackageName))
        {
            SelectedPackage = items.FirstOrDefault(p => string.Equals(p.PackageName, preservePackageName, StringComparison.Ordinal));
        }
        else if (SelectedPackage is not null && !items.Contains(SelectedPackage))
        {
            SelectedPackage = null;
        }
    }

    private void OnRegistryStateChanged(object? sender, EventArgs e) =>
        _dispatcher.Post(() =>
        {
            if (!_disposed)
            {
                SynchronizeDeviceContext(triggerLoadIfActive: _workspace.CurrentSection == NavigationSectionId.AppManager);
            }
        });

    private void OnWorkspaceModeChanged(object? sender, EventArgs e) =>
        _dispatcher.Post(() =>
        {
            if (!_disposed)
            {
                IsAdvancedMode = _workspace.IsAdvancedMode;
            }
        });

    private void OnWorkspaceSectionChanged(object? sender, NavigationSectionId section)
    {
        if (section != NavigationSectionId.AppManager)
        {
            return;
        }

        _dispatcher.Post(() =>
        {
            if (!_disposed && IsDeviceAvailable && !_hasAttemptedLoadForDevice && !IsLoadingPackages)
            {
                _ = RefreshPackagesAsync();
            }
        });
    }

    private void SynchronizeDeviceContext(bool triggerLoadIfActive)
    {
        var selected = _deviceRegistry.SelectedDevice;
        var nextSerial = selected?.Serial;
        var nextAvailable = selected is not null
            && selected.Engine == DeviceEngine.Adb
            && selected.Status == DeviceStatus.Online
            && selected.Mode == DeviceMode.System;

        var changed = !string.Equals(_activeSerial, nextSerial, StringComparison.Ordinal);
        _activeSerial = nextSerial;
        IsDeviceAvailable = nextAvailable;
        DeviceTitle = selected?.DisplayName ?? "No device selected";
        DeviceUnavailableMessage = selected is null
            ? "Connect an online Android device over ADB (System mode) to inspect and manage installed applications."
            : $"'{selected.DisplayName}' is currently {selected.Engine} / {selected.Status} / {selected.Mode}. Application Manager requires an online ADB System device.";

        if (changed)
        {
            CancelAndDispose(ref _loadCts);
            CancelAndDispose(ref _detailsCts);
            _allPackages.Clear();
            VisiblePackages.Clear();
            SelectedPackage = null;
            SelectedDetails = null;
            UserAppCount = 0;
            SystemAppCount = 0;
            DisabledAppCount = 0;
            TotalPackageCount = 0;
            ErrorMessage = string.Empty;
            _hasAttemptedLoadForDevice = false;
            OnPropertyChanged(nameof(HasPackages));

            if (nextAvailable && triggerLoadIfActive)
            {
                _ = RefreshPackagesAsync();
            }
        }
        else if (nextAvailable && triggerLoadIfActive && !_hasAttemptedLoadForDevice && !IsLoadingPackages)
        {
            _ = RefreshPackagesAsync();
        }
    }

    private void SetFeedback(string message, bool success, bool warning, bool error)
    {
        IsFeedbackSuccess = success;
        IsFeedbackWarning = warning;
        IsFeedbackError = error;
        FeedbackMessage = message;
        ScheduleFeedbackAutoDismiss(message);
    }

    private void ScheduleFeedbackAutoDismiss(string expectedMessage)
    {
        CancelFeedbackAutoDismiss();
        var delay = FeedbackAutoDismissDelay;
        if (delay <= TimeSpan.Zero || string.IsNullOrWhiteSpace(expectedMessage) || _disposed)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _feedbackCts = cts;
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, token).ConfigureAwait(false);
                if (!token.IsCancellationRequested && !_disposed)
                {
                    _dispatcher.Post(() =>
                    {
                        if (!token.IsCancellationRequested && !_disposed && string.Equals(FeedbackMessage, expectedMessage, StringComparison.Ordinal))
                        {
                            FeedbackMessage = string.Empty;
                            IsFeedbackSuccess = false;
                            IsFeedbackWarning = false;
                            IsFeedbackError = false;
                        }
                    });
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, CancellationToken.None);
    }

    private void CancelFeedbackAutoDismiss() => CancelAndDispose(ref _feedbackCts);

    private static void CancelAndDispose(ref CancellationTokenSource? field)
    {
        var prev = Interlocked.Exchange(ref field, null);
        if (prev is not null)
        {
            try { prev.Cancel(); } catch (ObjectDisposedException) { } finally { prev.Dispose(); }
        }
    }

    private Task DispatchAsync(Action action)
    {
        if (_dispatcher.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _dispatcher.Post(() =>
        {
            try
            {
                action();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        return tcs.Task;
    }

    private void NotifyActionStatesChanged()
    {
        OnPropertyChanged(nameof(HasSelectedPackage));
        OnPropertyChanged(nameof(CanRefresh));
        OnPropertyChanged(nameof(CanInstallApk));
        OnPropertyChanged(nameof(CanExportApk));
        OnPropertyChanged(nameof(CanForceStop));
        OnPropertyChanged(nameof(CanUninstallSelected));
        OnPropertyChanged(nameof(CanToggleEnableSelected));
        OnPropertyChanged(nameof(ToggleEnableLabel));
        OnPropertyChanged(nameof(UninstallLabel));
        RefreshPackagesCommand.NotifyCanExecuteChanged();
        InstallApkCommand.NotifyCanExecuteChanged();
        UninstallSelectedCommand.NotifyCanExecuteChanged();
        ToggleEnableSelectedCommand.NotifyCanExecuteChanged();
        ForceStopSelectedCommand.NotifyCanExecuteChanged();
        ExportSelectedApkCommand.NotifyCanExecuteChanged();
        NotifyDetailsPropertiesChanged();
    }

    private void NotifyDetailsPropertiesChanged()
    {
        OnPropertyChanged(nameof(DetailsVersionDisplay));
        OnPropertyChanged(nameof(DetailsSdkDisplay));
        OnPropertyChanged(nameof(DetailsInstallerDisplay));
        OnPropertyChanged(nameof(DetailsFirstInstallDisplay));
        OnPropertyChanged(nameof(DetailsLastUpdateDisplay));
        OnPropertyChanged(nameof(DetailsDataDirDisplay));
        OnPropertyChanged(nameof(DetailsPermissionsSummary));
        OnPropertyChanged(nameof(HasSelectedApkPaths));
        OnPropertyChanged(nameof(HasSelectedPermissions));
    }
}
