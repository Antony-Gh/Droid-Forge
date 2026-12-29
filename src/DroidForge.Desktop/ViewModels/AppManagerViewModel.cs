using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.ValueObjects;
using DroidForge.Desktop.Converters;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;
using DroidForge.Modules;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DroidForge.Desktop.ViewModels;

public enum PackageSortColumn
{
    Name = 0,
    Installer,
    Type,
    State,
}

public sealed record PackagePermissionItemViewModel(string Name, bool IsGranted)
{
    public string StatusLabel => IsGranted ? "Granted" : "Denied";
    public string ActionLabel => IsGranted ? "Revoke" : "Grant";
}

/// <summary>Presentation item for a single installed Android package in Application Manager.</summary>
public sealed partial class PackageItemViewModel : ViewModelBase
{
    private static readonly string[] MonogramPalette =
    [
        "#2997FF",
        "#22D3EE",
        "#7C5CFF",
        "#10B981",
        "#F59E0B",
        "#EC4899",
        "#6366F1",
        "#14B8A6",
    ];

    private readonly Action? _onBatchSelectionChanged;

    public PackageItemViewModel(
        AndroidPackageSummary summary,
        OemPackageCatalogEntry? catalogEntry = null,
        Action? onBatchSelectionChanged = null)
    {
        Summary = summary ?? throw new ArgumentNullException(nameof(summary));
        _onBatchSelectionChanged = onBatchSelectionChanged;
        PackageName = summary.PackageName.Value;
        CatalogEntry = catalogEntry;
        _shortName = catalogEntry?.FriendlyName ?? DeriveShortName(summary.PackageName.Value);
        _monogramLetter = _shortName.Length > 0 ? char.ToUpperInvariant(_shortName[0]).ToString() : "A";
        MonogramColorHex = MonogramPalette[Math.Abs(StringComparer.Ordinal.GetHashCode(PackageName)) % MonogramPalette.Length];

        CategoryLabel = summary.IsSystemApp ? "System" : "User";
        _isDisabled = summary.IsDisabled;
        _isSleeping = summary.IsSleeping && !summary.IsDisabled;
        InstallerDisplay = string.IsNullOrWhiteSpace(summary.InstallerPackage)
            ? (summary.IsSystemApp ? "Preinstalled" : "Sideloaded")
            : summary.InstallerPackage;
        BaseApkPath = summary.BaseApkPath ?? "Unavailable";
    }

    public AndroidPackageSummary Summary { get; }

    public OemPackageCatalogEntry? CatalogEntry { get; }

    public bool HasCatalogEntry => CatalogEntry is not null;

    public string CatalogBadgeText => CatalogEntry is null
        ? string.Empty
        : $"{CatalogEntry.Vendor} • {CatalogEntry.SafetyTier}";

    public string CatalogTooltip => CatalogEntry is null
        ? string.Empty
        : $"{CatalogEntry.Vendor} ({CatalogEntry.SafetyTier}): {CatalogEntry.Description}";

    public string PackageName { get; }

    [ObservableProperty]
    private string _shortName;

    [ObservableProperty]
    private string _monogramLetter;

    partial void OnShortNameChanged(string value)
    {
        MonogramLetter = !string.IsNullOrWhiteSpace(value)
            ? char.ToUpperInvariant(value[0]).ToString()
            : "A";
    }

    public string MonogramColorHex { get; }

    public string CategoryLabel { get; }

    public string StatusLabel => IsDisabled ? "Disabled" : (IsArchived ? "Archived" : (IsSleeping ? "Sleeping" : "Enabled"));

    public string InstallerDisplay { get; }

    public string BaseApkPath { get; }

    public bool IsSystemApp => Summary.IsSystemApp;

    public bool IsUserApp => !Summary.IsSystemApp;

    public bool IsArchived => Summary.IsArchived;

    [ObservableProperty]
    private bool _isDisabled;

    [ObservableProperty]
    private bool _isSleeping;

    public bool IsEnabled => !IsDisabled && !IsSleeping && !IsArchived;

    partial void OnIsDisabledChanged(bool value)
    {
        OnPropertyChanged(nameof(IsEnabled));
        OnPropertyChanged(nameof(StatusLabel));
    }

    partial void OnIsSleepingChanged(bool value)
    {
        OnPropertyChanged(nameof(IsEnabled));
        OnPropertyChanged(nameof(StatusLabel));
    }

    public void ApplyDetailsState(bool isDisabled, bool isSleeping)
    {
        IsDisabled = isDisabled;
        IsSleeping = isSleeping && !isDisabled;
    }

    public bool IsProtectedSystemPackage => Summary.IsProtectedSystemPackage;

    public bool CanSelectForBatch => !IsProtectedSystemPackage;

    [ObservableProperty]
    private bool _isSelectedForBatch;

    partial void OnIsSelectedForBatchChanged(bool value) => _onBatchSelectionChanged?.Invoke();

    [ObservableProperty]
    private IImage? _icon;

    [ObservableProperty]
    private bool _isLoadingIcon;

    public bool HasIcon => Icon is not null;

    partial void OnIconChanged(IImage? oldValue, IImage? newValue)
    {
        if (oldValue is IDisposable disposable && !ReferenceEquals(oldValue, newValue))
        {
            disposable.Dispose();
        }

        OnPropertyChanged(nameof(HasIcon));
    }

    public void DisposeIcon()
    {
        if (Icon is IDisposable disposable)
        {
            Icon = null;
            disposable.Dispose();
        }
        else
        {
            Icon = null;
        }
    }

    private static string DeriveShortName(string packageName)
    {
        var parts = packageName.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return packageName;
        }

        var idx = parts.Length - 1;
        while (idx > 0 && (parts[idx].Equals("android", StringComparison.OrdinalIgnoreCase)
                           || parts[idx].Equals("app", StringComparison.OrdinalIgnoreCase)
                           || parts[idx].Equals("mobile", StringComparison.OrdinalIgnoreCase)
                           || parts[idx].Equals("client", StringComparison.OrdinalIgnoreCase)))
        {
            idx--;
        }

        var last = parts[idx];
        return char.ToUpperInvariant(last[0]) + last[1..];
    }
}

/// <summary>
/// Presentation-layer ViewModel for the Application Manager module.
/// Manages package discovery, scope/search/sort filtering, lazy APK launcher icon extraction,
/// on-demand <c>dumpsys package</c> inspection, single &amp; split APK installation,
/// confirmation-gated uninstall/disable, force-stop, copyable app report, and APK export.
/// </summary>
public sealed partial class AppManagerViewModel : ViewModelBase, IDisposable
{
    private readonly IAppManagerService _appManagerService;
    private readonly IDeviceRegistry _deviceRegistry;
    private readonly IWorkspaceContext _workspace;
    private readonly IHostFilePicker _hostFilePicker;
    private readonly IUiDispatcher _dispatcher;
    private readonly IClipboardService? _clipboardService;
    private readonly IAppIconService? _appIconService;
    private readonly IImageThumbnailDecoder? _iconDecoder;
    private readonly ILocalApkInspector? _localApkInspector;
    private readonly IOemCatalogService _oemCatalogService;
    private readonly IFleetExecutionService? _fleetExecutionService;
    private readonly IConfirmationService? _confirmationService;
    private readonly IRootAccessService? _rootAccessService;
    private readonly ILogger<AppManagerViewModel> _logger;

    private readonly List<PackageItemViewModel> _allPackages = [];
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _detailsCts;
    private CancellationTokenSource? _iconsCts;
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
    private PackageSortColumn _sortColumn = PackageSortColumn.Name;

    [ObservableProperty]
    private bool _sortAscending = true;

    [ObservableProperty]
    private string _searchQuery = string.Empty;

    [ObservableProperty]
    private string _permissionSearchQuery = string.Empty;

    [ObservableProperty]
    private string _appOpsSearchQuery = string.Empty;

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

    // Install & uninstall options
    [ObservableProperty]
    private bool _replaceExistingOnInstall = true;

    [ObservableProperty]
    private bool _grantPermissionsOnInstall;

    [ObservableProperty]
    private bool _allowDowngradeOnInstall;

    [ObservableProperty]
    private bool _allowTestApksOnInstall;

    [ObservableProperty]
    private bool _bypassLowTargetSdkBlockOnInstall;

    [ObservableProperty]
    private bool _keepDataOnUninstall;

    [ObservableProperty]
    private string _restoreSystemPackageIdInput = string.Empty;

    partial void OnRestoreSystemPackageIdInputChanged(string value)
    {
        OnPropertyChanged(nameof(CanRestoreSystemPackage));
        RestoreSystemPackageCommand.NotifyCanExecuteChanged();
    }

    [ObservableProperty]
    private int _userAppCount;

    [ObservableProperty]
    private int _systemAppCount;

    [ObservableProperty]
    private int _disabledAppCount;

    [ObservableProperty]
    private int _archivedAppCount;

    [ObservableProperty]
    private int _totalPackageCount;

    [ObservableProperty]
    private int _catalogAppCount;

    [ObservableProperty]
    private int _batchSelectedCount;

    [ObservableProperty]
    private bool _filterCatalogOnly;

    partial void OnFilterCatalogOnlyChanged(bool value) => ApplyFilter();

    partial void OnBatchSelectedCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasBatchSelection));
        OnPropertyChanged(nameof(CanBatchDebloat));
        SaveBatchAsProfileCommand.NotifyCanExecuteChanged();
        DisableBatchSelectedCommand.NotifyCanExecuteChanged();
    }

    [ObservableProperty]
    private LocalApkInspection? _pendingInstallInspection;

    [ObservableProperty]
    private IImage? _pendingInstallIcon;

    [ObservableProperty]
    private string _pendingInspectorPermissionFilter = string.Empty;

    public AppManagerViewModel(
        IAppManagerService appManagerService,
        IDeviceRegistry deviceRegistry,
        IWorkspaceContext workspace,
        IHostFilePicker hostFilePicker,
        IUiDispatcher dispatcher,
        IClipboardService? clipboardService = null,
        IAppIconService? appIconService = null,
        IImageThumbnailDecoder? iconDecoder = null,
        ILocalApkInspector? localApkInspector = null,
        IOemCatalogService? oemCatalogService = null,
        IFleetExecutionService? fleetExecutionService = null,
        IConfirmationService? confirmationService = null,
        ILogger<AppManagerViewModel>? logger = null,
        IRootAccessService? rootAccessService = null)
    {
        _appManagerService = appManagerService ?? throw new ArgumentNullException(nameof(appManagerService));
        _deviceRegistry = deviceRegistry ?? throw new ArgumentNullException(nameof(deviceRegistry));
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _hostFilePicker = hostFilePicker ?? throw new ArgumentNullException(nameof(hostFilePicker));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _clipboardService = clipboardService;
        _appIconService = appIconService;
        _iconDecoder = iconDecoder;
        _localApkInspector = localApkInspector;
        _oemCatalogService = oemCatalogService ?? new OemCatalogService();
        _fleetExecutionService = fleetExecutionService;
        _confirmationService = confirmationService;
        _rootAccessService = rootAccessService;
        _logger = logger ?? NullLogger<AppManagerViewModel>.Instance;

        _isAdvancedMode = _workspace.IsAdvancedMode;

        _deviceRegistry.StateChanged += OnRegistryStateChanged;
        _workspace.ModeChanged += OnWorkspaceModeChanged;
        _workspace.SectionChanged += OnWorkspaceSectionChanged;
        if (_rootAccessService is not null)
        {
            _rootAccessService.CapabilitiesChanged += OnRootCapabilitiesChanged;
        }

        SynchronizeDeviceContext(triggerLoadIfActive: _workspace.CurrentSection == NavigationSectionId.AppManager);
    }

    public ObservableCollection<AdbSyncEntry> RootSharedPrefFiles { get; } = [];

    public ObservableCollection<AdbSyncEntry> RootDatabaseFiles { get; } = [];

    public ObservableCollection<RootSharedPrefEntry> RootSharedPrefEntries { get; } = [];

    public ObservableCollection<RootSqliteTableInfo> RootSqliteSchemaObjects { get; } = [];

    [ObservableProperty]
    private bool _isRootSuPresent;

    [ObservableProperty]
    private bool _isRootVerified;

    [ObservableProperty]
    private string _rootPrivateStatusBanner = "Verify root access and enable Advanced Mode to inspect /data/user/0 or back up private app data.";

    [ObservableProperty]
    private AdbSyncEntry? _selectedRootSharedPrefFile;

    [ObservableProperty]
    private AdbSyncEntry? _selectedRootDatabaseFile;

    [ObservableProperty]
    private string _rootSqliteSummary = "Select a SQLite database from /data/user/0/<pkg>/databases to preview header & schema.";

    [ObservableProperty]
    private string? _rootSharedPrefNote;

    public bool ShowRootAppInspectorCard => _rootAccessService is not null && IsDeviceAvailable;
    public bool CanVerifyRootForAppManager => _rootAccessService is not null && IsDeviceAvailable && !IsOperationRunning && !IsRootVerified;
    public bool CanUseRootPrivateAppActions => _rootAccessService is not null && IsDeviceAvailable && IsAdvancedMode && IsRootVerified && SelectedPackage is not null && !IsOperationRunning;
    public bool CanRestoreRootPrivateBackup => _rootAccessService is not null && IsDeviceAvailable && IsAdvancedMode && IsRootVerified && !IsOperationRunning;
    public bool HasRootSharedPrefFiles => RootSharedPrefFiles.Count > 0;
    public bool HasRootDatabaseFiles => RootDatabaseFiles.Count > 0;
    public bool HasRootSharedPrefEntries => RootSharedPrefEntries.Count > 0;
    public bool HasRootSqliteSchemaObjects => RootSqliteSchemaObjects.Count > 0;

    public ObservableCollection<PackageItemViewModel> VisiblePackages { get; } = [];

    public ObservableCollection<string> SelectedApkPaths { get; } = [];

    public ObservableCollection<string> SelectedPermissions { get; } = [];

    public ObservableCollection<PackagePermissionItemViewModel> SelectedPermissionItems { get; } = [];

    public ObservableCollection<PackageAppOpEntry> SelectedAppOps { get; } = [];

    private readonly List<PackageAppOpEntry> _allSelectedAppOps = [];

    public ObservableCollection<LocalApkSplitEntry> PendingInstallSplits { get; } = [];

    public ObservableCollection<string> PendingInstallPermissions { get; } = [];

    public ObservableCollection<string> PendingInstallWarnings { get; } = [];

    public bool HasPackages => VisiblePackages.Count > 0;

    public bool HasBatchSelection => BatchSelectedCount > 0;

    public bool CanBatchDebloat => IsDeviceAvailable && !IsOperationRunning && HasBatchSelection;

    public bool IsFilteredEmpty => IsDeviceAvailable && !IsLoadingPackages && _allPackages.Count > 0 && VisiblePackages.Count == 0;

    public bool HasSelectedPackage => SelectedPackage is not null;

    public bool HasSelectedApkPaths => SelectedApkPaths.Count > 0;

    public bool HasSelectedPermissions => SelectedPermissions.Count > 0;

    public bool HasSelectedAppOps => SelectedAppOps.Count > 0;

    public bool HasAnySelectedAppOps => _allSelectedAppOps.Count > 0;

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    public bool HasFeedback => !string.IsNullOrWhiteSpace(FeedbackMessage);

    public bool IsFeedbackInfo => HasFeedback && !IsFeedbackSuccess && !IsFeedbackWarning && !IsFeedbackError;

    public bool HasSearchQuery => !string.IsNullOrWhiteSpace(SearchQuery);

    public bool IsScopeUser => SelectedScope == PackageListScope.User;

    public bool IsScopeSystem => SelectedScope == PackageListScope.System;

    public bool IsScopeDisabled => SelectedScope == PackageListScope.Disabled;

    public bool IsScopeArchived => SelectedScope == PackageListScope.Archived;

    public bool IsScopeAll => SelectedScope == PackageListScope.All;

    public string NameSortGlyph => SortColumn == PackageSortColumn.Name ? (SortAscending ? "▲" : "▼") : string.Empty;

    public string InstallerSortGlyph => SortColumn == PackageSortColumn.Installer ? (SortAscending ? "▲" : "▼") : string.Empty;

    public string TypeSortGlyph => SortColumn == PackageSortColumn.Type ? (SortAscending ? "▲" : "▼") : string.Empty;

    public string StateSortGlyph => SortColumn == PackageSortColumn.State ? (SortAscending ? "▲" : "▼") : string.Empty;

    public bool CanRefresh => IsDeviceAvailable && !IsLoadingPackages && !IsOperationRunning;

    public bool CanInstallApk => IsDeviceAvailable && !IsOperationRunning;

    public bool CanExportApk => IsDeviceAvailable && !IsOperationRunning && SelectedPackage is not null;

    public bool CanOpenSelectedApp => IsDeviceAvailable
        && !IsOperationRunning
        && SelectedPackage is { } pkg
        && (!pkg.IsDisabled || pkg.IsSleeping);

    public bool CanForceStop => IsDeviceAvailable && !IsOperationRunning && SelectedPackage is not null;

    public bool CanUninstallSelected => IsDeviceAvailable
        && !IsOperationRunning
        && SelectedPackage is { IsProtectedSystemPackage: false } pkg
        && (!pkg.IsSystemApp || IsAdvancedMode);

    public bool CanRestoreSystemPackage => IsDeviceAvailable
        && !IsOperationRunning
        && IsAdvancedMode
        && !string.IsNullOrWhiteSpace(RestoreSystemPackageIdInput);

    public bool CanClearDataSelected => IsDeviceAvailable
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
        ? $"Target {FormatSdkLabel(d.TargetSdk)} • Min {FormatSdkLabel(d.MinSdk)}"
        : "Unavailable";

    public string DetailsApkSizeDisplay => SelectedDetails?.BaseApkSizeBytes is { } bytes and > 0
        ? $"{DisplayFormatters.FormatBytes(bytes)} ({bytes:N0} B)"
        : "Unavailable";

    public string DetailsCpuAbiDisplay => string.IsNullOrWhiteSpace(SelectedDetails?.PrimaryCpuAbi)
        ? "Universal / No native libs"
        : SelectedDetails!.PrimaryCpuAbi!;

    public string DetailsSigningDisplay => string.IsNullOrWhiteSpace(SelectedDetails?.ApkSigningVersion)
        ? "Unavailable"
        : $"APK Signature v{SelectedDetails!.ApkSigningVersion}";

    public string DetailsInstallerDisplay => SelectedDetails?.InstallerPackage
        ?? SelectedPackage?.InstallerDisplay
        ?? "Unavailable";

    public string DetailsUidDisplay => SelectedDetails?.UserId is { } uid ? $"UID {uid}" : "Unavailable";

    public string DetailsSplitSummary => SelectedDetails is { ApkPaths.Count: > 1 } d
        ? $"Split Bundle ({d.ApkPaths.Count} APKs)"
        : (SelectedDetails?.ApkPaths.Count == 1 ? "Single Base APK" : "Unavailable");

    public string DetailsFirstInstallDisplay => SelectedDetails?.FirstInstallTime ?? "Unavailable";

    public string DetailsLastUpdateDisplay => SelectedDetails?.LastUpdateTime ?? "Unavailable";

    public string DetailsDataDirDisplay => SelectedDetails?.DataDir ?? "Unavailable";

    public string DetailsCodePathDisplay => SelectedDetails?.CodePath ?? SelectedPackage?.BaseApkPath ?? "Unavailable";

    public string DetailsNativeLibDisplay => SelectedDetails?.NativeLibraryPath ?? "None";

    public string DetailsPermissionsSummary => SelectedDetails is { } d
        ? $"{d.GrantedPermissions.Count} granted / {d.RequestedPermissions.Count} requested"
        : "Unavailable";

    public string DetailsAppOpsSummary
    {
        get
        {
            if (_allSelectedAppOps.Count == 0)
            {
                return "None recorded";
            }

            return string.IsNullOrWhiteSpace(AppOpsSearchQuery)
                ? $"{_allSelectedAppOps.Count} operation(s)"
                : $"{SelectedAppOps.Count} / {_allSelectedAppOps.Count} operation(s)";
        }
    }

    public bool IsSelectedStopped => SelectedDetails?.IsStopped == true;

    public bool IsSelectedDebuggable => SelectedDetails?.IsDebuggable == true;

    public bool IsSelectedSuspended => SelectedDetails?.IsSuspended == true;

    public bool IsSelectedArchived => SelectedDetails?.IsArchived == true || SelectedPackage?.IsArchived == true;

    public bool IsSelectedProtected => SelectedPackage?.IsProtectedSystemPackage == true;

    public bool IsSelectedIconLoading => SelectedPackage?.IsLoadingIcon == true;

    public bool IsInstallInspectorOpen => PendingInstallInspection is not null;

    public bool HasPendingInstallIcon => PendingInstallIcon is not null;

    public bool HasPendingInstallWarnings => PendingInstallWarnings.Count > 0;

    public bool HasPendingInstallSplits => PendingInstallSplits.Count > 0;

    public bool HasPendingInstallPermissions => PendingInstallPermissions.Count > 0;

    public string PendingInstallKindLabel => PendingInstallInspection?.Kind switch
    {
        LocalApkPackageKind.SingleApk => "Single APK",
        LocalApkPackageKind.SplitApkSet => "Split APK Set",
        LocalApkPackageKind.ApksBundle => ".apks Bundle",
        LocalApkPackageKind.XapkBundle => ".xapk Bundle",
        LocalApkPackageKind.ApkmBundle => ".apkm Bundle",
        _ => "Package",
    };

    public string PendingInstallTitle => PendingInstallInspection?.DisplayTitle ?? "Package Inspector";

    public string PendingInstallPackageDisplay => PendingInstallInspection?.PackageName ?? "Unknown package ID";

    public string PendingInstallVersionDisplay => PendingInstallInspection is { } insp
        ? (insp.VersionName is not null
            ? (insp.VersionCode is { } vc ? $"{insp.VersionName} (code {vc})" : insp.VersionName)
            : (insp.VersionCode?.ToString() ?? "Unavailable"))
        : "Unavailable";

    public string PendingInstallSdkDisplay => PendingInstallInspection is { } insp && (insp.TargetSdk is not null || insp.MinSdk is not null)
        ? $"Target {FormatSdkLabel(insp.TargetSdk)} • Min {FormatSdkLabel(insp.MinSdk)}"
        : "Unavailable";

    public string PendingInstallSizeDisplay => PendingInstallInspection is { TotalSizeBytes: > 0 } insp
        ? $"{DisplayFormatters.FormatBytes(insp.TotalSizeBytes)} ({insp.Splits.Count} APK{(insp.Splits.Count == 1 ? string.Empty : "s")})"
        : "Unavailable";

    public string PendingInstallAbiDisplay => PendingInstallInspection is { DetectedAbis.Count: > 0 } insp
        ? string.Join(", ", insp.DetectedAbis)
        : "Universal / Architecture-independent";

    public string PendingInstallSigningDisplay => PendingInstallInspection?.Signing is { } sig
        ? $"{sig.SchemeSummary}{(sig.Sha256Fingerprint is { Length: >= 12 } fp ? $" • SHA-256 {fp[..12]}..." : string.Empty)}"
        : "No v1/v2/v3 signature detected";

    public string PendingInstallSigningSubjectDisplay => PendingInstallInspection?.Signing?.Subject ?? "Unavailable";

    public string PendingInstallPermissionsSummary => PendingInstallInspection is { } insp
        ? $"{insp.RequestedPermissions.Count} requested permission{(insp.RequestedPermissions.Count == 1 ? string.Empty : "s")}"
        : "0 requested permissions";

    partial void OnSelectedScopeChanged(PackageListScope value)
    {
        OnPropertyChanged(nameof(IsScopeUser));
        OnPropertyChanged(nameof(IsScopeSystem));
        OnPropertyChanged(nameof(IsScopeDisabled));
        OnPropertyChanged(nameof(IsScopeArchived));
        OnPropertyChanged(nameof(IsScopeAll));
        ApplyFilter();
        if (!string.IsNullOrWhiteSpace(_activeSerial))
        {
            StartIconLoadingForVisiblePackages(_activeSerial, Interlocked.Read(ref _loadGeneration));
        }
    }

    partial void OnSortColumnChanged(PackageSortColumn value)
    {
        NotifySortGlyphsChanged();
        ApplyFilter(SelectedPackage?.PackageName);
    }

    partial void OnSortAscendingChanged(bool value)
    {
        NotifySortGlyphsChanged();
        ApplyFilter(SelectedPackage?.PackageName);
    }

    partial void OnSearchQueryChanged(string value)
    {
        OnPropertyChanged(nameof(HasSearchQuery));
        ApplyFilter(SelectedPackage?.PackageName);
    }

    partial void OnPermissionSearchQueryChanged(string value) => RebuildPermissionsList();

    partial void OnAppOpsSearchQueryChanged(string value) => RebuildAppOpsList();

    partial void OnPendingInspectorPermissionFilterChanged(string value) => RebuildPendingPermissionsList();

    partial void OnPendingInstallIconChanged(IImage? oldValue, IImage? newValue)
    {
        if (oldValue is IDisposable disposable && !ReferenceEquals(oldValue, newValue))
        {
            disposable.Dispose();
        }

        OnPropertyChanged(nameof(HasPendingInstallIcon));
    }

    partial void OnPendingInstallInspectionChanged(LocalApkInspection? value)
    {
        PendingInstallSplits.Clear();
        PendingInstallWarnings.Clear();
        PendingInspectorPermissionFilter = string.Empty;

        if (value is null)
        {
            PendingInstallIcon = null;
            PendingInstallPermissions.Clear();
        }
        else
        {
            foreach (var split in value.Splits)
            {
                PendingInstallSplits.Add(split);
            }

            foreach (var warning in value.Warnings)
            {
                PendingInstallWarnings.Add(warning);
            }

            PendingInstallIcon = value.IconBytes is { Length: > 0 } && _iconDecoder is not null
                ? _iconDecoder.DecodeThumbnail(value.IconBytes, decodeWidth: 96)
                : null;
            RebuildPendingPermissionsList();
        }

        OnPropertyChanged(nameof(IsInstallInspectorOpen));
        OnPropertyChanged(nameof(HasPendingInstallWarnings));
        OnPropertyChanged(nameof(HasPendingInstallSplits));
        OnPropertyChanged(nameof(PendingInstallKindLabel));
        OnPropertyChanged(nameof(PendingInstallTitle));
        OnPropertyChanged(nameof(PendingInstallPackageDisplay));
        OnPropertyChanged(nameof(PendingInstallVersionDisplay));
        OnPropertyChanged(nameof(PendingInstallSdkDisplay));
        OnPropertyChanged(nameof(PendingInstallSizeDisplay));
        OnPropertyChanged(nameof(PendingInstallAbiDisplay));
        OnPropertyChanged(nameof(PendingInstallSigningDisplay));
        OnPropertyChanged(nameof(PendingInstallSigningSubjectDisplay));
        OnPropertyChanged(nameof(PendingInstallPermissionsSummary));
    }

    partial void OnSelectedPackageChanged(PackageItemViewModel? value)
    {
        SelectedDetails = null;
        SelectedApkPaths.Clear();
        SelectedPermissions.Clear();
        SelectedPermissionItems.Clear();
        _allSelectedAppOps.Clear();
        SelectedAppOps.Clear();
        ClearRootPrivatePreviewCollections();
        OnPropertyChanged(nameof(HasAnySelectedAppOps));
        NotifyActionStatesChanged();

        if (value is not null && IsDeviceAvailable && !string.IsNullOrWhiteSpace(_activeSerial))
        {
            _ = LoadSelectedDetailsAsync(_activeSerial, value);
        }
    }

    partial void OnSelectedDetailsChanged(AndroidPackageDetails? value)
    {
        SelectedApkPaths.Clear();
        if (value is not null)
        {
            foreach (var p in value.ApkPaths)
            {
                SelectedApkPaths.Add(p);
            }

            if (SelectedPackage is not null
                && string.Equals(SelectedPackage.PackageName, value.PackageName.Value, StringComparison.Ordinal)
                && (value.IsSleeping || (!value.IsDisabled && SelectedPackage.IsDisabled)))
            {
                SelectedPackage.ApplyDetailsState(value.IsDisabled, value.IsSleeping);
                NotifyActionStatesChanged();
            }
        }

        RebuildPermissionsList();
        NotifyDetailsPropertiesChanged();
    }

    partial void OnIsLoadingPackagesChanged(bool value) => NotifyActionStatesChanged();

    partial void OnIsOperationRunningChanged(bool value) => NotifyActionStatesChanged();

    partial void OnIsDeviceAvailableChanged(bool value) => NotifyActionStatesChanged();

    partial void OnIsAdvancedModeChanged(bool value)
    {
        if (!value)
        {
            BypassLowTargetSdkBlockOnInstall = false;
        }

        NotifyActionStatesChanged();
    }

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
    public void SortBy(string? columnName)
    {
        if (!Enum.TryParse<PackageSortColumn>(columnName, ignoreCase: true, out var column))
        {
            return;
        }

        if (SortColumn == column)
        {
            SortAscending = !SortAscending;
        }
        else
        {
            SortColumn = column;
            SortAscending = true;
        }
    }

    [RelayCommand]
    public void ClearSearch() => SearchQuery = string.Empty;

    [RelayCommand]
    public void ToggleCatalogFilter() => FilterCatalogOnly = !FilterCatalogOnly;

    [RelayCommand]
    public void SelectSafeCatalogPackages()
    {
        var selected = 0;
        foreach (var item in _allPackages)
        {
            if (item.CanSelectForBatch
                && !item.IsDisabled
                && item.CatalogEntry is { SafetyTier: DebloatSafetyTier.Safe }
                && !_oemCatalogService.IsProtectedCriticalPackage(item.PackageName))
            {
                item.IsSelectedForBatch = true;
                selected++;
            }
        }

        UpdateBatchSelectedCount();
        if (selected == 0)
        {
            SetFeedback("No enabled Safe-tier OEM catalog packages were found on this device.", success: false, warning: false, error: false);
            return;
        }

        FilterCatalogOnly = true;
        SelectedScope = PackageListScope.All;
        SetFeedback($"Selected {selected} enabled Safe-tier OEM catalog package(s).", success: false, warning: false, error: false);
    }

    [RelayCommand]
    public void ClearBatchSelection()
    {
        foreach (var item in _allPackages)
        {
            item.IsSelectedForBatch = false;
        }

        UpdateBatchSelectedCount();
    }

    [RelayCommand(CanExecute = nameof(CanBatchDebloat))]
    public async Task SaveBatchAsProfileAsync()
    {
        var selectedPkgs = _allPackages
            .Where(p => p.IsSelectedForBatch && p.CanSelectForBatch && !_oemCatalogService.IsProtectedCriticalPackage(p.PackageName))
            .Select(p => p.PackageName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (selectedPkgs.Length == 0)
        {
            SetFeedback("No eligible packages selected.", success: false, warning: true, error: false);
            return;
        }

        var manufacturer = _deviceRegistry.SelectedDevice?.Info?.Manufacturer;
        var profile = new DeviceProfile
        {
            SchemaVersion = 1,
            Name = $"Custom Batch Profile ({selectedPkgs.Length} apps)",
            Description = "Generated from DroidForge App Manager batch selection.",
            TargetManufacturers = string.IsNullOrWhiteSpace(manufacturer) ? [] : [manufacturer.Trim()],
            DisablePackages = selectedPkgs,
        };

        var validation = DeviceProfileSerializer.Validate(profile, _oemCatalogService);
        if (!validation.IsSuccess)
        {
            SetFeedback(validation.Error.Message, success: false, warning: false, error: true);
            return;
        }

        var savePath = await _hostFilePicker.PickSaveFileAsync(
            "Save Selected Apps as Device Profile",
            $"droidforge-batch-profile-{DateTime.Now:yyyyMMdd_HHmmss}.json",
            "json",
            "DroidForge Device Profile (*.json)").ConfigureAwait(true);

        if (string.IsNullOrWhiteSpace(savePath))
        {
            return;
        }

        try
        {
            await AtomicFileWriter.WriteAllTextAsync(savePath, DeviceProfileSerializer.Serialize(profile)).ConfigureAwait(true);
            SetFeedback($"Saved {selectedPkgs.Length} rule(s) to '{savePath}'.", success: true, warning: false, error: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            _logger.LogWarning(ex, "Failed to save batch profile to {Path}.", savePath);
            SetFeedback($"Failed to save batch profile: {ex.Message}", success: false, warning: false, error: true);
        }
    }

    [RelayCommand(CanExecute = nameof(CanBatchDebloat))]
    public async Task DisableBatchSelectedAsync()
    {
        var serial = _activeSerial;
        var activeDevice = _deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, serial, StringComparison.Ordinal));
        if (!CanBatchDebloat || string.IsNullOrWhiteSpace(serial) || activeDevice is null)
        {
            return;
        }

        var selectedItems = _allPackages
            .Where(p => p.IsSelectedForBatch && p.CanSelectForBatch && !_oemCatalogService.IsProtectedCriticalPackage(p.PackageName))
            .ToArray();

        if (selectedItems.Length == 0)
        {
            SetFeedback("Select at least one non-protected package first.", success: false, warning: true, error: false);
            return;
        }

        if (_confirmationService is null)
        {
            SetFeedback("Confirmation service unavailable; refusing unconfirmed batch mutation.", success: false, warning: false, error: true);
            return;
        }

        var confirmed = await _confirmationService.ConfirmAsync(new ConfirmationRequest
        {
            Title = "Confirm Batch Package Disable",
            Message = $"Disable {selectedItems.Length} selected package(s) on '{activeDevice.DisplayName}'?",
            Risk = selectedItems.Any(i => i.IsSystemApp) ? RiskLevel.High : RiskLevel.Medium,
            DataLossPossible = false,
            ConfirmButtonText = $"Disable {selectedItems.Length} App(s)",
            DeviceSerial = serial,
            DeviceName = activeDevice.DisplayName,
            Details = selectedItems.Take(12).Select(i => i.PackageName).ToArray(),
        }).ConfigureAwait(true);

        if (!confirmed)
        {
            return;
        }

        IsOperationRunning = true;
        try
        {
            var allowSystem = IsAdvancedMode;
            if (_fleetExecutionService is not null && (allowSystem || !selectedItems.Any(i => i.IsSystemApp)))
            {
                var profile = new DeviceProfile
                {
                    SchemaVersion = 1,
                    Name = $"App Manager Batch ({selectedItems.Length} apps)",
                    Description = "Batch disabled via App Manager.",
                    DisablePackages = selectedItems.Select(i => i.PackageName).ToArray(),
                };

                var runRes = await _fleetExecutionService.ExecuteProfileAsync(
                    profile,
                    [activeDevice],
                    _workspace.MaskSerialNumbers).ConfigureAwait(true);

                if (!runRes.IsSuccess)
                {
                    SetFeedback(runRes.Error.Message, success: false, warning: false, error: true);
                    return;
                }

                var devRes = runRes.Value.Devices.FirstOrDefault();
                ClearBatchSelection();
                await RefreshPackagesAsync().ConfigureAwait(true);
                SetFeedback(devRes is null
                    ? "Batch debloat finished."
                    : $"Batch complete: {devRes.Summary} (recorded in Undo Journal).",
                    success: devRes is null || devRes.FailedActions == 0,
                    warning: devRes?.FailedActions > 0,
                    error: false);
                return;
            }

            var applied = 0;
            var failed = 0;
            foreach (var item in selectedItems)
            {
                if (item.IsSystemApp && !allowSystem)
                {
                    failed++;
                    continue;
                }

                var (_, res) = await _appManagerService.SetPackageEnabledAsync(
                    serial,
                    item.Summary,
                    enabled: false,
                    allowSystemModification: allowSystem).ConfigureAwait(true);
                if (res.IsSuccess) applied++; else failed++;
            }

            ClearBatchSelection();
            await RefreshPackagesAsync().ConfigureAwait(true);
            SetFeedback($"Batch disable finished: {applied} disabled, {failed} skipped/failed.",
                success: failed == 0,
                warning: failed > 0,
                error: false);
        }
        finally
        {
            IsOperationRunning = false;
        }
    }

    private void UpdateBatchSelectedCount() =>
        BatchSelectedCount = _allPackages.Count(p => p.IsSelectedForBatch);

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
        CancelAndDispose(ref _iconsCts);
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
                DisposeAllIcons();
                _allPackages.Clear();
                foreach (var pkg in res.Value)
                {
                    _allPackages.Add(new PackageItemViewModel(
                        pkg,
                        _oemCatalogService.TryGetEntry(pkg.PackageName.Value),
                        UpdateBatchSelectedCount));
                }

                UpdateBatchSelectedCount();

                UserAppCount = _allPackages.Count(p => p.IsUserApp);
                SystemAppCount = _allPackages.Count(p => p.IsSystemApp);
                DisabledAppCount = _allPackages.Count(p => p.IsDisabled);
                ArchivedAppCount = _allPackages.Count(p => p.IsArchived);
                CatalogAppCount = _allPackages.Count(p => p.HasCatalogEntry);
                TotalPackageCount = _allPackages.Count;

                ApplyFilter(previousPkg);
                StatusSummary = ArchivedAppCount > 0
                    ? $"{TotalPackageCount} packages ({UserAppCount} user • {SystemAppCount} system • {DisabledAppCount} disabled • {ArchivedAppCount} archived)"
                    : $"{TotalPackageCount} packages ({UserAppCount} user • {SystemAppCount} system • {DisabledAppCount} disabled)";
                StartIconLoadingForVisiblePackages(serial, generation);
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
                "Select APK or App Bundle (*.apk, *.apks, *.xapk, *.apkm) to install",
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

            if (_localApkInspector is not null)
            {
                var deviceAbi = _deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, serial, StringComparison.Ordinal))?.Info?.CpuAbi;
                SetFeedback($"Inspecting '{Path.GetFileName(picked[0])}'...", success: false, warning: false, error: false);
                var inspectRes = await _localApkInspector.InspectAsync(picked, deviceAbi).ConfigureAwait(true);
                if (!inspectRes.IsSuccess)
                {
                    SetFeedback(inspectRes.Error.Message, success: false, warning: false, error: true);
                    return;
                }

                DismissFeedback();
                PendingInstallInspection = inspectRes.Value;
                return;
            }

            await ExecuteInstallPathsAsync(serial, picked).ConfigureAwait(true);
        }
        finally
        {
            IsOperationRunning = false;
        }
    }

    [RelayCommand]
    public async Task ConfirmPendingInstallAsync()
    {
        var serial = _activeSerial;
        var inspection = PendingInstallInspection;
        if (inspection is null || string.IsNullOrWhiteSpace(serial) || !IsDeviceAvailable)
        {
            PendingInstallInspection = null;
            return;
        }

        PendingInstallInspection = null;
        IsOperationRunning = true;
        try
        {
            await ExecuteInstallPathsAsync(serial, inspection.SourcePaths).ConfigureAwait(true);
        }
        finally
        {
            IsOperationRunning = false;
        }
    }

    [RelayCommand]
    public void CancelPendingInstall()
    {
        if (PendingInstallInspection is not null)
        {
            PendingInstallInspection = null;
            SetFeedback("APK installation cancelled.", success: false, warning: false, error: false);
        }
    }

    private async Task ExecuteInstallPathsAsync(string serial, IReadOnlyList<string> picked)
    {
        var isBundleArchive = picked.Count == 1 && LocalApkInspector.IsBundleArchivePath(picked[0]);
        var summary = isBundleArchive
            ? $"Extracting & installing bundle '{Path.GetFileName(picked[0])}'..."
            : (picked.Count == 1
                ? $"Installing '{Path.GetFileName(picked[0])}'..."
                : $"Installing split APK bundle ({picked.Count} APKs)...");
        using var busy = _workspace.BeginBusyOperation(Localization.Strings.BusyInstallingAppTitle, summary);
        SetFeedback(
            summary,
            success: false,
            warning: false,
            error: false);

        var options = new ApkInstallOptions
        {
            ReplaceExisting = ReplaceExistingOnInstall,
            AllowDowngrade = IsAdvancedMode && AllowDowngradeOnInstall,
            GrantRuntimePermissions = GrantPermissionsOnInstall,
            AllowTestPackages = IsAdvancedMode && AllowTestApksOnInstall,
            BypassLowTargetSdkBlock = IsAdvancedMode && BypassLowTargetSdkBlockOnInstall,
        };

        var (_, outcome) = await _appManagerService.InstallApksAsync(serial, picked, options).ConfigureAwait(true);
        if (!outcome.IsSuccess)
        {
            if (outcome.Error.Code == ErrorCode.ConfirmationDeclined)
            {
                SetFeedback("APK installation cancelled — legacy targetSdk bypass was declined.", success: false, warning: false, error: false);
                return;
            }

            SetFeedback(outcome.Error.Message, success: false, warning: false, error: true);
            return;
        }

        SetFeedback(
            isBundleArchive || picked.Count == 1
                ? $"Installed '{Path.GetFileName(picked[0])}' successfully."
                : $"Installed {picked.Count} split APKs successfully.",
            success: true,
            warning: false,
            error: false);

        await RefreshPackagesAsync().ConfigureAwait(true);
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
                keepData: KeepDataOnUninstall,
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

            if (target.Summary.IsSystemApp)
            {
                RestoreSystemPackageIdInput = target.PackageName;
                SetFeedback(
                    $"Removed system package '{target.PackageName}' for user 0. Use Undo Journal or 'Restore System App' to reinstall it.",
                    success: true,
                    warning: false,
                    error: false);
            }
            else
            {
                SetFeedback($"Uninstalled '{target.PackageName}'.", success: true, warning: false, error: false);
            }

            await RefreshPackagesAsync().ConfigureAwait(true);
        }
        finally
        {
            IsOperationRunning = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRestoreSystemPackage))]
    public async Task RestoreSystemPackageAsync()
    {
        var serial = _activeSerial;
        var rawPackageId = RestoreSystemPackageIdInput.Trim();
        if (!CanRestoreSystemPackage || string.IsNullOrWhiteSpace(serial))
        {
            return;
        }

        if (!AndroidPackageName.TryCreate(rawPackageId, out var pkgName, out var errorMessage))
        {
            SetFeedback(errorMessage ?? $"'{rawPackageId}' is not a valid Android package ID.", success: false, warning: false, error: true);
            return;
        }

        IsOperationRunning = true;
        try
        {
            var (_, outcome) = await _appManagerService.RestoreSystemPackageAsync(
                serial,
                pkgName.Value,
                allowSystemModification: IsAdvancedMode).ConfigureAwait(true);

            if (!outcome.IsSuccess)
            {
                if (outcome.Error.Code == ErrorCode.ConfirmationDeclined)
                {
                    SetFeedback("System package restore cancelled.", success: false, warning: false, error: false);
                    return;
                }

                SetFeedback($"Restore failed: {outcome.Error.Message}", success: false, warning: false, error: true);
                return;
            }

            RestoreSystemPackageIdInput = string.Empty;
            SetFeedback($"Restored system package '{pkgName.Value.Value}' for user 0.", success: true, warning: false, error: false);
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

    [RelayCommand(CanExecute = nameof(CanOpenSelectedApp))]
    public async Task OpenSelectedAppAsync()
    {
        var serial = _activeSerial;
        var target = SelectedPackage;
        if (!CanOpenSelectedApp || string.IsNullOrWhiteSpace(serial) || target is null)
        {
            return;
        }

        IsOperationRunning = true;
        try
        {
            SetFeedback($"Opening '{target.ShortName}' on device...", success: false, warning: false, error: false);
            var effectiveSummary = target.Summary with { IsDisabled = target.IsDisabled, IsSleeping = target.IsSleeping };
            var (_, outcome) = await _appManagerService.LaunchPackageAsync(serial, effectiveSummary).ConfigureAwait(true);
            if (!outcome.IsSuccess)
            {
                SetFeedback($"Could not open '{target.ShortName}': {outcome.Error.Message}", success: false, warning: false, error: true);
                return;
            }

            if (target.IsSleeping)
            {
                target.ApplyDetailsState(isDisabled: false, isSleeping: false);
                NotifyActionStatesChanged();
            }

            SetFeedback($"Opened '{target.ShortName}' on device.", success: true, warning: false, error: false);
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
            await LoadSelectedDetailsAsync(serial, target).ConfigureAwait(true);
        }
        finally
        {
            IsOperationRunning = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanClearDataSelected))]
    public async Task ClearSelectedDataAsync()
    {
        var serial = _activeSerial;
        var target = SelectedPackage;
        if (!CanClearDataSelected || string.IsNullOrWhiteSpace(serial) || target is null)
        {
            return;
        }

        IsOperationRunning = true;
        try
        {
            var (_, outcome) = await _appManagerService.ClearPackageDataAsync(
                serial,
                target.Summary,
                allowSystemModification: IsAdvancedMode).ConfigureAwait(true);

            if (!outcome.IsSuccess)
            {
                if (outcome.Error.Code == ErrorCode.ConfirmationDeclined)
                {
                    SetFeedback($"Clear data cancelled — '{target.PackageName}' data was preserved.", success: false, warning: false, error: false);
                    return;
                }

                SetFeedback($"Clear data failed: {outcome.Error.Message}", success: false, warning: false, error: true);
                return;
            }

            SetFeedback($"Cleared app data for '{target.PackageName}'.", success: true, warning: false, error: false);
            await LoadSelectedDetailsAsync(serial, target).ConfigureAwait(true);
        }
        finally
        {
            IsOperationRunning = false;
        }
    }

    [RelayCommand]
    public async Task TogglePermissionAsync(PackagePermissionItemViewModel? item)
    {
        var serial = _activeSerial;
        var target = SelectedPackage;
        if (item is null || !IsDeviceAvailable || IsOperationRunning || string.IsNullOrWhiteSpace(serial) || target is null)
        {
            return;
        }

        var nextGrant = !item.IsGranted;
        IsOperationRunning = true;
        try
        {
            var (_, outcome) = await _appManagerService.SetPackagePermissionAsync(
                serial,
                target.Summary,
                item.Name,
                grant: nextGrant).ConfigureAwait(true);

            if (!outcome.IsSuccess)
            {
                SetFeedback(outcome.Error.Message, success: false, warning: false, error: true);
                return;
            }

            SetFeedback($"{(nextGrant ? "Granted" : "Revoked")} '{item.Name}' on '{target.ShortName}'.", success: true, warning: false, error: false);
            await LoadSelectedDetailsAsync(serial, target).ConfigureAwait(true);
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

            if (_disposed || !IsDeviceAvailable || !string.Equals(_activeSerial, serial, StringComparison.Ordinal))
            {
                SetFeedback("Target device disconnected or changed before APK export began.", success: false, warning: true, error: false);
                return;
            }

            var expectedExtension = SelectedApkPaths.Count > 1 ? ".apks" : ".apk";
            SetFeedback($"Exporting '{target.PackageName}{expectedExtension}'...", success: false, warning: false, error: false);
            var (_, outcome) = await _appManagerService.ExportApkAsync(serial, target.Summary, folder).ConfigureAwait(true);
            if (!outcome.IsSuccess)
            {
                SetFeedback($"APK export failed: {outcome.Error.Message}", success: false, warning: false, error: true);
                return;
            }

            var artifactLabel = outcome.Value.EndsWith(".apks", StringComparison.OrdinalIgnoreCase)
                ? "split APK bundle (.apks)"
                : "APK";
            SetFeedback($"Exported {artifactLabel} to '{outcome.Value}'.", success: true, warning: false, error: false);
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

    [RelayCommand]
    public async Task CopyAppInfoAsync()
    {
        if (SelectedPackage is null || _clipboardService is null)
        {
            return;
        }

        var report = FormatSelectedAppSummary();
        var ok = await _clipboardService.SetTextAsync(report).ConfigureAwait(true);
        if (ok)
        {
            SetFeedback($"Copied full app info for '{SelectedPackage.ShortName}' to clipboard.", success: true, warning: false, error: false);
        }
    }

    public string FormatSelectedAppSummary()
    {
        if (SelectedPackage is null)
        {
            return string.Empty;
        }

        var lines = new List<string>
        {
            $"App: {SelectedPackage.ShortName} ({SelectedPackage.PackageName})",
            $"Type / State: {SelectedPackage.CategoryLabel} | {SelectedPackage.StatusLabel}",
            $"Version: {DetailsVersionDisplay}",
            $"SDK: {DetailsSdkDisplay}",
            $"APK Size: {DetailsApkSizeDisplay} ({DetailsSplitSummary})",
            $"CPU ABI: {DetailsCpuAbiDisplay}",
            $"Signing: {DetailsSigningDisplay}",
            $"Installer: {DetailsInstallerDisplay}",
            $"UID: {DetailsUidDisplay}",
            $"First Install: {DetailsFirstInstallDisplay}",
            $"Last Update: {DetailsLastUpdateDisplay}",
            $"Code Path: {DetailsCodePathDisplay}",
            $"Data Dir: {DetailsDataDirDisplay}",
            $"Native Libs: {DetailsNativeLibDisplay}",
            $"Permissions: {DetailsPermissionsSummary}",
        };

        return string.Join(Environment.NewLine, lines);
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
        if (_rootAccessService is not null)
        {
            _rootAccessService.CapabilitiesChanged -= OnRootCapabilitiesChanged;
        }
        CancelAndDispose(ref _loadCts);
        CancelAndDispose(ref _detailsCts);
        CancelAndDispose(ref _iconsCts);
        CancelFeedbackAutoDismiss();
        PendingInstallInspection = null;
        DisposeAllIcons();
    }

    private async Task LoadSelectedDetailsAsync(string serial, PackageItemViewModel item)
    {
        CancelAndDispose(ref _detailsCts);
        var cts = new CancellationTokenSource();
        _detailsCts = cts;
        var gen = Interlocked.Increment(ref _detailsGeneration);
        var token = cts.Token;

        IsLoadingDetails = true;
        try
        {
            // Prioritize selected app: launch dumpsys inspection AND high-priority icon/label extraction in parallel
            var loadGen = Interlocked.Read(ref _loadGeneration);
            var initialApkPath = item.Summary.BaseApkPath;
            var iconTask = (!item.HasIcon && _appIconService is not null && _iconDecoder is not null && !string.IsNullOrWhiteSpace(initialApkPath))
                ? TryLoadSingleIconAsync(serial, item, initialApkPath, loadGen, token, highPriority: true)
                : Task.CompletedTask;

            var res = await _appManagerService.GetPackageDetailsAsync(serial, item.Summary.PackageName, token).ConfigureAwait(false);
            if (_disposed || token.IsCancellationRequested || gen != Interlocked.Read(ref _detailsGeneration))
            {
                return;
            }

            var appOpsRes = await _appManagerService.GetPackageAppOpsAsync(serial, item.Summary.PackageName, token).ConfigureAwait(false);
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
                _allSelectedAppOps.Clear();
                if (appOpsRes.IsSuccess)
                {
                    _allSelectedAppOps.AddRange(appOpsRes.Value);
                }

                RebuildAppOpsList();

                if (res.IsSuccess)
                {
                    SelectedDetails = res.Value;
                }
                else if (res.Error.Code != ErrorCode.Cancelled)
                {
                    _logger.LogWarning("Failed to inspect details for package {Package}: {Message}", item.PackageName, res.Error.Message);
                    SetFeedback($"Could not load details for '{item.ShortName}': {res.Error.Message}", success: false, warning: true, error: false);
                }
            }).ConfigureAwait(false);

            await iconTask.ConfigureAwait(false);

            // If BaseApkPath wasn't present on the initial summary, retry high-priority icon/label load now that details resolved it
            if (!item.HasIcon && _appIconService is not null && _iconDecoder is not null && string.IsNullOrWhiteSpace(initialApkPath)
                && res.IsSuccess && !string.IsNullOrWhiteSpace(res.Value.BaseApkPath))
            {
                await TryLoadSingleIconAsync(serial, item, res.Value.BaseApkPath, Interlocked.Read(ref _loadGeneration), token, highPriority: true)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unexpected error loading package details for {Package}.", item.PackageName);
            await DispatchAsync(() =>
            {
                if (gen == Interlocked.Read(ref _detailsGeneration))
                {
                    SetFeedback($"Could not load details for '{item.ShortName}': {ex.Message}", success: false, warning: false, error: true);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            await DispatchAsync(() =>
            {
                if (!_disposed && gen == Interlocked.Read(ref _detailsGeneration))
                {
                    IsLoadingDetails = false;
                }
            }).ConfigureAwait(false);
        }
    }

    private void StartIconLoadingForVisiblePackages(string serial, long generation)
    {
        if (_appIconService is null || _iconDecoder is null || _disposed)
        {
            return;
        }

        // Prioritize selected item and user apps, loading up to 300 visible icons per pass
        var selected = SelectedPackage;
        var targets = VisiblePackages
            .Where(p => !p.HasIcon && !string.IsNullOrWhiteSpace(p.Summary.BaseApkPath))
            .OrderByDescending(p => ReferenceEquals(p, selected))
            .ThenBy(p => p.IsSystemApp)
            .Take(300)
            .ToArray();

        if (targets.Length == 0)
        {
            return;
        }

        CancelAndDispose(ref _iconsCts);
        var cts = new CancellationTokenSource();
        _iconsCts = cts;
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            foreach (var item in targets)
            {
                if (_disposed || token.IsCancellationRequested || generation != Interlocked.Read(ref _loadGeneration))
                {
                    return;
                }

                await TryLoadSingleIconAsync(serial, item, item.Summary.BaseApkPath, generation, token).ConfigureAwait(false);
            }
        }, token);
    }

    private async Task TryLoadSingleIconAsync(
        string serial,
        PackageItemViewModel item,
        string? baseApkPath,
        long generation,
        CancellationToken token,
        bool highPriority = false)
    {
        if (_appIconService is null || _iconDecoder is null || _disposed || string.IsNullOrWhiteSpace(baseApkPath))
        {
            return;
        }

        _dispatcher.Post(() =>
        {
            if (!_disposed && generation == Interlocked.Read(ref _loadGeneration))
            {
                item.IsLoadingIcon = true;
                if (ReferenceEquals(SelectedPackage, item))
                {
                    OnPropertyChanged(nameof(IsSelectedIconLoading));
                }
            }
        });

        try
        {
            var metaRes = await _appIconService.GetPackageIconAndLabelAsync(serial, item.Summary.PackageName, baseApkPath, token, highPriority)
                .ConfigureAwait(false);

            if (!metaRes.IsSuccess || _disposed || token.IsCancellationRequested || generation != Interlocked.Read(ref _loadGeneration))
            {
                return;
            }

            var rawBytes = metaRes.Value.IconBytes;
            var isVector = rawBytes.Length > 0 && ApkVectorIconCodec.IsVectorPayload(rawBytes);
            var decodedRaster = (!isVector && rawBytes.Length > 0)
                ? _iconDecoder.DecodeThumbnail(rawBytes, decodeWidth: 96)
                : null;
            var resolvedLabel = metaRes.Value.AppLabel;
            if (!isVector && decodedRaster is null && string.IsNullOrWhiteSpace(resolvedLabel))
            {
                return;
            }

            _dispatcher.Post(() =>
            {
                if (_disposed || token.IsCancellationRequested || generation != Interlocked.Read(ref _loadGeneration))
                {
                    if (decodedRaster is IDisposable d)
                    {
                        d.Dispose();
                    }

                    return;
                }

                var finalIcon = isVector
                    ? _iconDecoder.DecodeThumbnail(rawBytes, decodeWidth: 96)
                    : decodedRaster;
                if (finalIcon is not null)
                {
                    item.Icon = finalIcon;
                }

                if (!string.IsNullOrWhiteSpace(resolvedLabel))
                {
                    item.ShortName = resolvedLabel;
                }
            });
        }
        finally
        {
            _dispatcher.Post(() =>
            {
                if (!_disposed)
                {
                    item.IsLoadingIcon = false;
                    if (ReferenceEquals(SelectedPackage, item))
                    {
                        OnPropertyChanged(nameof(IsSelectedIconLoading));
                    }
                }
            });
        }
    }

    private void DisposeAllIcons()
    {
        foreach (var item in _allPackages)
        {
            item.DisposeIcon();
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPermissionTruncation))]
    private string _permissionTruncationHint = string.Empty;

    public bool HasPermissionTruncation => !string.IsNullOrWhiteSpace(PermissionTruncationHint);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingInstallPermissionTruncation))]
    private string _pendingInstallPermissionTruncationHint = string.Empty;

    public bool HasPendingInstallPermissionTruncation => !string.IsNullOrWhiteSpace(PendingInstallPermissionTruncationHint);

    private void RebuildPermissionsList()
    {
        SelectedPermissions.Clear();
        SelectedPermissionItems.Clear();
        if (SelectedDetails is null)
        {
            PermissionTruncationHint = string.Empty;
            OnPropertyChanged(nameof(HasSelectedPermissions));
            return;
        }

        var filter = PermissionSearchQuery.Trim();
        var matching = (string.IsNullOrEmpty(filter)
            ? SelectedDetails.RequestedPermissions
            : SelectedDetails.RequestedPermissions.Where(p => p.Contains(filter, StringComparison.OrdinalIgnoreCase))).ToArray();

        const int maxShown = 80;
        foreach (var perm in matching.Take(maxShown))
        {
            var granted = SelectedDetails.GrantedPermissions.Contains(perm, StringComparer.Ordinal);
            SelectedPermissions.Add(granted ? $"✓ {perm}" : $"• {perm}");
            SelectedPermissionItems.Add(new PackagePermissionItemViewModel(perm, granted));
        }

        PermissionTruncationHint = matching.Length > maxShown
            ? $"Showing first {maxShown} of {matching.Length} matching permissions — filter to narrow."
            : string.Empty;
        OnPropertyChanged(nameof(HasSelectedPermissions));
    }

    private void RebuildAppOpsList()
    {
        SelectedAppOps.Clear();
        var filter = AppOpsSearchQuery.Trim();
        var items = string.IsNullOrEmpty(filter)
            ? _allSelectedAppOps
            : _allSelectedAppOps.Where(op =>
                op.Operation.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || op.Mode.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrWhiteSpace(op.Detail) && op.Detail.Contains(filter, StringComparison.OrdinalIgnoreCase)));

        foreach (var op in items)
        {
            SelectedAppOps.Add(op);
        }

        OnPropertyChanged(nameof(HasAnySelectedAppOps));
        OnPropertyChanged(nameof(HasSelectedAppOps));
        OnPropertyChanged(nameof(DetailsAppOpsSummary));
    }

    private void RebuildPendingPermissionsList()
    {
        PendingInstallPermissions.Clear();
        if (PendingInstallInspection is null)
        {
            PendingInstallPermissionTruncationHint = string.Empty;
            OnPropertyChanged(nameof(HasPendingInstallPermissions));
            return;
        }

        var filter = PendingInspectorPermissionFilter.Trim();
        var matching = (string.IsNullOrEmpty(filter)
            ? PendingInstallInspection.RequestedPermissions
            : PendingInstallInspection.RequestedPermissions.Where(p => p.Contains(filter, StringComparison.OrdinalIgnoreCase))).ToArray();

        const int maxShown = 100;
        foreach (var perm in matching.Take(maxShown))
        {
            PendingInstallPermissions.Add(perm);
        }

        PendingInstallPermissionTruncationHint = matching.Length > maxShown
            ? $"Showing first {maxShown} of {matching.Length} permissions — filter to view more."
            : string.Empty;
        OnPropertyChanged(nameof(HasPendingInstallPermissions));
    }

    private void ApplyFilter(string? preservePackageName = null)
    {
        var query = SearchQuery.Trim();
        IEnumerable<PackageItemViewModel> filtered = SelectedScope switch
        {
            PackageListScope.User => _allPackages.Where(p => p.IsUserApp),
            PackageListScope.System => _allPackages.Where(p => p.IsSystemApp),
            PackageListScope.Disabled => _allPackages.Where(p => p.IsDisabled),
            PackageListScope.Archived => _allPackages.Where(p => p.IsArchived),
            _ => _allPackages,
        };

        if (FilterCatalogOnly)
        {
            filtered = filtered.Where(p => p.HasCatalogEntry);
        }

        if (!string.IsNullOrEmpty(query))
        {
            filtered = filtered.Where(p =>
                p.PackageName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || p.ShortName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || p.InstallerDisplay.Contains(query, StringComparison.OrdinalIgnoreCase)
                || (p.CatalogEntry is { } cat && (cat.Vendor.Contains(query, StringComparison.OrdinalIgnoreCase)
                                                  || cat.Description.Contains(query, StringComparison.OrdinalIgnoreCase))));
        }

        IEnumerable<PackageItemViewModel> sorted = SortColumn switch
        {
            PackageSortColumn.Installer => SortAscending
                ? filtered.OrderBy(p => p.InstallerDisplay, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.ShortName, StringComparer.OrdinalIgnoreCase)
                : filtered.OrderByDescending(p => p.InstallerDisplay, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.ShortName, StringComparer.OrdinalIgnoreCase),
            PackageSortColumn.Type => SortAscending
                ? filtered.OrderBy(p => p.CategoryLabel, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.ShortName, StringComparer.OrdinalIgnoreCase)
                : filtered.OrderByDescending(p => p.CategoryLabel, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.ShortName, StringComparer.OrdinalIgnoreCase),
            PackageSortColumn.State => SortAscending
                ? filtered.OrderBy(p => p.StatusLabel, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.ShortName, StringComparer.OrdinalIgnoreCase)
                : filtered.OrderByDescending(p => p.StatusLabel, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.ShortName, StringComparer.OrdinalIgnoreCase),
            _ => SortAscending
                ? filtered.OrderBy(p => p.ShortName, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.PackageName, StringComparer.OrdinalIgnoreCase)
                : filtered.OrderByDescending(p => p.ShortName, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.PackageName, StringComparer.OrdinalIgnoreCase),
        };

        var items = sorted.ToArray();
        VisiblePackages.Clear();
        foreach (var item in items)
        {
            VisiblePackages.Add(item);
        }

        OnPropertyChanged(nameof(HasPackages));
        OnPropertyChanged(nameof(IsFilteredEmpty));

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

        var previousAvailable = IsDeviceAvailable;
        var changed = !string.Equals(_activeSerial, nextSerial, StringComparison.Ordinal);
        _activeSerial = nextSerial;
        IsDeviceAvailable = nextAvailable;
        DeviceTitle = selected?.DisplayName ?? "No device selected";
        DeviceUnavailableMessage = selected is null
            ? "Connect an online Android device over ADB (System mode) to inspect and manage installed applications."
            : $"'{selected.DisplayName}' is currently {selected.Engine} / {selected.Status} / {selected.Mode}. Application Manager requires an online ADB System device.";

        if (changed || (previousAvailable && !nextAvailable))
        {
            CancelAndDispose(ref _loadCts);
            CancelAndDispose(ref _detailsCts);
            CancelAndDispose(ref _iconsCts);
            DisposeAllIcons();
            _allPackages.Clear();
            VisiblePackages.Clear();
            SelectedPackage = null;
            SelectedDetails = null;
            PendingInstallInspection = null;
            ClearRootPrivatePreviewCollections();
            IsLoadingPackages = false;
            IsLoadingDetails = false;
            UserAppCount = 0;
            SystemAppCount = 0;
            DisabledAppCount = 0;
            ArchivedAppCount = 0;
            CatalogAppCount = 0;
            BatchSelectedCount = 0;
            TotalPackageCount = 0;
            ErrorMessage = string.Empty;
            _hasAttemptedLoadForDevice = false;
            OnPropertyChanged(nameof(HasPackages));
            OnPropertyChanged(nameof(IsFilteredEmpty));
            SynchronizeRootCapabilitiesState();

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

    private void NotifySortGlyphsChanged()
    {
        OnPropertyChanged(nameof(NameSortGlyph));
        OnPropertyChanged(nameof(InstallerSortGlyph));
        OnPropertyChanged(nameof(TypeSortGlyph));
        OnPropertyChanged(nameof(StateSortGlyph));
    }

    private void NotifyActionStatesChanged()
    {
        OnPropertyChanged(nameof(HasSelectedPackage));
        OnPropertyChanged(nameof(CanRefresh));
        OnPropertyChanged(nameof(CanInstallApk));
        OnPropertyChanged(nameof(CanExportApk));
        OnPropertyChanged(nameof(CanOpenSelectedApp));
        OnPropertyChanged(nameof(CanForceStop));
        OnPropertyChanged(nameof(CanUninstallSelected));
        OnPropertyChanged(nameof(CanRestoreSystemPackage));
        OnPropertyChanged(nameof(CanClearDataSelected));
        OnPropertyChanged(nameof(CanToggleEnableSelected));
        OnPropertyChanged(nameof(ToggleEnableLabel));
        OnPropertyChanged(nameof(UninstallLabel));
        OnPropertyChanged(nameof(IsSelectedProtected));
        OnPropertyChanged(nameof(IsSelectedArchived));
        OnPropertyChanged(nameof(IsSelectedIconLoading));
        RefreshPackagesCommand.NotifyCanExecuteChanged();
        InstallApkCommand.NotifyCanExecuteChanged();
        OpenSelectedAppCommand.NotifyCanExecuteChanged();
        UninstallSelectedCommand.NotifyCanExecuteChanged();
        RestoreSystemPackageCommand.NotifyCanExecuteChanged();
        ClearSelectedDataCommand.NotifyCanExecuteChanged();
        ToggleEnableSelectedCommand.NotifyCanExecuteChanged();
        ForceStopSelectedCommand.NotifyCanExecuteChanged();
        ExportSelectedApkCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanBatchDebloat));
        SaveBatchAsProfileCommand.NotifyCanExecuteChanged();
        DisableBatchSelectedCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ShowRootAppInspectorCard));
        OnPropertyChanged(nameof(CanVerifyRootForAppManager));
        OnPropertyChanged(nameof(CanUseRootPrivateAppActions));
        OnPropertyChanged(nameof(CanRestoreRootPrivateBackup));
        VerifyRootForAppManagerCommand.NotifyCanExecuteChanged();
        LoadSelectedAppPrivateFilesCommand.NotifyCanExecuteChanged();
        BackupSelectedAppWithRootDataCommand.NotifyCanExecuteChanged();
        RestoreAppWithRootDataCommand.NotifyCanExecuteChanged();
        NotifyDetailsPropertiesChanged();
    }

    private void OnRootCapabilitiesChanged(object? sender, RootCapabilities caps)
    {
        if (string.Equals(caps.DeviceSerial, _activeSerial, StringComparison.Ordinal))
        {
            _dispatcher.Post(SynchronizeRootCapabilitiesState);
        }
    }

    private void SynchronizeRootCapabilitiesState()
    {
        var caps = !string.IsNullOrWhiteSpace(_activeSerial)
            ? _rootAccessService?.GetCachedCapabilities(_activeSerial)
            : null;
        IsRootSuPresent = caps?.IsSuBinaryPresent == true;
        IsRootVerified = caps?.IsRootGranted == true;
        RootPrivateStatusBanner = caps is null
            ? "Root capabilities unchecked. Click 'Verify Root' (or probe in Device Manager) and enable Advanced Mode for /data/user/0 inspection."
            : IsRootVerified
                ? IsAdvancedMode
                    ? $"Root ready ({caps.StatusSummary}). Select 'Inspect /data/user/0' or 'Backup APK + /data'."
                    : $"Root verified ({caps.ProviderBadge}), but Advanced Mode is required to inspect or back up /data/user/0."
                : $"{caps.StatusSummary}. Verify root access and enable Advanced Mode to inspect /data/user/0.";

        OnPropertyChanged(nameof(ShowRootAppInspectorCard));
        OnPropertyChanged(nameof(CanVerifyRootForAppManager));
        OnPropertyChanged(nameof(CanUseRootPrivateAppActions));
        OnPropertyChanged(nameof(CanRestoreRootPrivateBackup));
        VerifyRootForAppManagerCommand.NotifyCanExecuteChanged();
        LoadSelectedAppPrivateFilesCommand.NotifyCanExecuteChanged();
        BackupSelectedAppWithRootDataCommand.NotifyCanExecuteChanged();
        RestoreAppWithRootDataCommand.NotifyCanExecuteChanged();
    }

    private void ClearRootPrivatePreviewCollections()
    {
        RootSharedPrefFiles.Clear();
        RootDatabaseFiles.Clear();
        RootSharedPrefEntries.Clear();
        RootSqliteSchemaObjects.Clear();
        SelectedRootSharedPrefFile = null;
        SelectedRootDatabaseFile = null;
        RootSharedPrefNote = null;
        RootSqliteSummary = "Select a SQLite database from /data/user/0/<pkg>/databases to preview header & schema.";
        OnPropertyChanged(nameof(HasRootSharedPrefFiles));
        OnPropertyChanged(nameof(HasRootDatabaseFiles));
        OnPropertyChanged(nameof(HasRootSharedPrefEntries));
        OnPropertyChanged(nameof(HasRootSqliteSchemaObjects));
    }

    partial void OnSelectedRootSharedPrefFileChanged(AdbSyncEntry? value)
    {
        if (value is not null && !string.IsNullOrWhiteSpace(_activeSerial) && IsRootVerified && IsAdvancedMode && !IsOperationRunning)
        {
            _ = LoadSharedPrefPreviewAsync(value);
        }
    }

    partial void OnSelectedRootDatabaseFileChanged(AdbSyncEntry? value)
    {
        if (value is not null && !string.IsNullOrWhiteSpace(_activeSerial) && IsRootVerified && IsAdvancedMode && !IsOperationRunning)
        {
            _ = LoadSqlitePreviewAsync(value);
        }
    }

    [RelayCommand(CanExecute = nameof(CanVerifyRootForAppManager))]
    public async Task VerifyRootForAppManagerAsync()
    {
        if (_rootAccessService is null || string.IsNullOrWhiteSpace(_activeSerial) || IsOperationRunning)
        {
            return;
        }

        IsOperationRunning = true;
        try
        {
            using var busy = _workspace.BeginBusyOperation(
                Localization.Strings.BusyVerifyingRootTitle,
                string.Format(Localization.Strings.BusyVerifyingRootDetailFormat, DeviceTitle));
            var res = await _rootAccessService.VerifyRootAccessAsync(_activeSerial).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                SynchronizeRootCapabilitiesState();
                if (res.IsSuccess)
                {
                    SetFeedback($"Root verified: {res.Value.StatusSummary}", success: true, warning: false, error: false);
                }
                else
                {
                    SetFeedback(res.Error.Message, success: false, warning: true, error: false);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            _dispatcher.Post(() => IsOperationRunning = false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanUseRootPrivateAppActions))]
    public async Task LoadSelectedAppPrivateFilesAsync()
    {
        if (_rootAccessService is null || string.IsNullOrWhiteSpace(_activeSerial) || SelectedPackage is null || IsOperationRunning)
        {
            return;
        }

        var serial = _activeSerial;
        var packageName = SelectedPackage.PackageName;
        IsOperationRunning = true;
        try
        {
            ClearRootPrivatePreviewCollections();
            var listRes = await _rootAccessService.InspectAppPrivateFilesAsync(serial, packageName, IsAdvancedMode).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                if (!listRes.IsSuccess)
                {
                    RootPrivateStatusBanner = listRes.Error.Message;
                    SetFeedback(listRes.Error.Message, success: false, warning: false, error: true);
                    return;
                }

                foreach (var p in listRes.Value.SharedPrefFiles) RootSharedPrefFiles.Add(p);
                foreach (var d in listRes.Value.DatabaseFiles) RootDatabaseFiles.Add(d);
                OnPropertyChanged(nameof(HasRootSharedPrefFiles));
                OnPropertyChanged(nameof(HasRootDatabaseFiles));

                RootPrivateStatusBanner = $"Read-only listing for {listRes.Value.RootPath}: {RootSharedPrefFiles.Count} SharedPreferences file(s), {RootDatabaseFiles.Count} database(s).";
                SetFeedback(RootPrivateStatusBanner, success: true, warning: false, error: false);
            }).ConfigureAwait(false);

            if (listRes.IsSuccess)
            {
                if (listRes.Value.SharedPrefFiles.Count > 0)
                {
                    await DispatchAsync(() => SelectedRootSharedPrefFile = RootSharedPrefFiles[0]).ConfigureAwait(false);
                    await LoadSharedPrefPreviewCoreAsync(serial, listRes.Value.SharedPrefFiles[0]).ConfigureAwait(false);
                }

                if (listRes.Value.DatabaseFiles.Count > 0)
                {
                    await DispatchAsync(() => SelectedRootDatabaseFile = RootDatabaseFiles[0]).ConfigureAwait(false);
                    await LoadSqlitePreviewCoreAsync(serial, listRes.Value.DatabaseFiles[0]).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _dispatcher.Post(() => IsOperationRunning = false);
        }
    }

    private async Task LoadSharedPrefPreviewAsync(AdbSyncEntry entry)
    {
        if (string.IsNullOrWhiteSpace(_activeSerial))
        {
            return;
        }

        await LoadSharedPrefPreviewCoreAsync(_activeSerial, entry).ConfigureAwait(false);
    }

    private async Task LoadSharedPrefPreviewCoreAsync(string serial, AdbSyncEntry entry)
    {
        if (_rootAccessService is null || !RemotePath.TryCreate(entry.FullPath, out var parsed) || parsed is not { } remotePath)
        {
            return;
        }

        var res = await _rootAccessService.ReadAppSharedPrefsFileAsync(serial, remotePath, IsAdvancedMode).ConfigureAwait(false);
        await DispatchAsync(() =>
        {
            RootSharedPrefEntries.Clear();
            if (!res.IsSuccess)
            {
                RootSharedPrefNote = res.Error.Message;
                OnPropertyChanged(nameof(HasRootSharedPrefEntries));
                return;
            }

            foreach (var item in res.Value.Entries)
            {
                RootSharedPrefEntries.Add(item);
            }

            RootSharedPrefNote = res.Value.Note;
            OnPropertyChanged(nameof(HasRootSharedPrefEntries));
        }).ConfigureAwait(false);
    }

    private async Task LoadSqlitePreviewAsync(AdbSyncEntry entry)
    {
        if (string.IsNullOrWhiteSpace(_activeSerial))
        {
            return;
        }

        await LoadSqlitePreviewCoreAsync(_activeSerial, entry).ConfigureAwait(false);
    }

    private async Task LoadSqlitePreviewCoreAsync(string serial, AdbSyncEntry entry)
    {
        if (_rootAccessService is null || !RemotePath.TryCreate(entry.FullPath, out var parsed) || parsed is not { } remotePath)
        {
            return;
        }

        var res = await _rootAccessService.ReadAppSqlitePreviewAsync(serial, remotePath, IsAdvancedMode).ConfigureAwait(false);
        await DispatchAsync(() =>
        {
            RootSqliteSchemaObjects.Clear();
            if (!res.IsSuccess)
            {
                RootSqliteSummary = res.Error.Message;
                OnPropertyChanged(nameof(HasRootSqliteSchemaObjects));
                return;
            }

            var db = res.Value;
            foreach (var obj in db.SchemaObjects)
            {
                RootSqliteSchemaObjects.Add(obj);
            }

            var walLabel = db.IsWalMode ? "WAL" : "Rollback";
            RootSqliteSummary = $"{db.FileName} • PageSize {db.PageSize} B • {db.Encoding} • {walLabel} • user_version={db.UserVersion} • {db.SchemaObjects.Count} object(s){(!string.IsNullOrWhiteSpace(db.Note) ? $" — {db.Note}" : string.Empty)}";
            OnPropertyChanged(nameof(HasRootSqliteSchemaObjects));
        }).ConfigureAwait(false);
    }

    [RelayCommand(CanExecute = nameof(CanUseRootPrivateAppActions))]
    public async Task BackupSelectedAppWithRootDataAsync()
    {
        if (_rootAccessService is null || string.IsNullOrWhiteSpace(_activeSerial) || SelectedPackage is null || IsOperationRunning)
        {
            return;
        }

        var destination = await _hostFilePicker.PickDestinationFolderAsync($"Select destination folder for '{SelectedPackage.PackageName}' root backup").ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(destination))
        {
            return;
        }

        IsOperationRunning = true;
        try
        {
            using var busy = _workspace.BeginBusyOperation(
                Localization.Strings.BusyRootAppBackupTitle,
                string.Format(Localization.Strings.BusyRootAppBackupDetailFormat, SelectedPackage.PackageName));
            var res = await _rootAccessService.BackupAppAndPrivateDataAsync(_activeSerial, SelectedPackage.PackageName, destination, IsAdvancedMode).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                if (res.IsSuccess)
                {
                    var msg = $"Backed up {res.Value.PackageName} (UID {res.Value.SourceUid}, {DisplayFormatters.FormatBytes(res.Value.TotalBytes)}) to {res.Value.OutputDirectory}.";
                    RootPrivateStatusBanner = msg;
                    SetFeedback(msg, success: true, warning: false, error: false);
                }
                else
                {
                    SetFeedback(res.Error.Message, success: false, warning: false, error: true);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            _dispatcher.Post(() => IsOperationRunning = false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanRestoreRootPrivateBackup))]
    public async Task RestoreAppWithRootDataAsync()
    {
        if (_rootAccessService is null || string.IsNullOrWhiteSpace(_activeSerial) || IsOperationRunning)
        {
            return;
        }

        var folder = await _hostFilePicker.PickDestinationFolderAsync("Select Root App Backup Directory (root-app-manifest.json)").ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(folder))
        {
            return;
        }

        IsOperationRunning = true;
        try
        {
            using var busy = _workspace.BeginBusyOperation(
                Localization.Strings.BusyRootAppRestoreTitle,
                string.Format(Localization.Strings.BusyRootAppRestoreDetailFormat, Path.GetFileName(folder)));
            var res = await _rootAccessService.RestoreAppAndPrivateDataAsync(_activeSerial, folder, restoreApk: true, IsAdvancedMode).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                if (res.IsSuccess)
                {
                    var msg = $"Restored {res.Value.PackageName}: {res.Value.OwnershipSummary}; {res.Value.SelinuxRestoreStatus}.";
                    RootPrivateStatusBanner = msg;
                    SetFeedback(msg, success: true, warning: false, error: false);
                }
                else
                {
                    SetFeedback(res.Error.Message, success: false, warning: false, error: true);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            _dispatcher.Post(() => IsOperationRunning = false);
        }
    }

    private void NotifyDetailsPropertiesChanged()
    {
        OnPropertyChanged(nameof(DetailsVersionDisplay));
        OnPropertyChanged(nameof(DetailsSdkDisplay));
        OnPropertyChanged(nameof(DetailsApkSizeDisplay));
        OnPropertyChanged(nameof(DetailsCpuAbiDisplay));
        OnPropertyChanged(nameof(DetailsSigningDisplay));
        OnPropertyChanged(nameof(DetailsInstallerDisplay));
        OnPropertyChanged(nameof(DetailsUidDisplay));
        OnPropertyChanged(nameof(DetailsSplitSummary));
        OnPropertyChanged(nameof(DetailsFirstInstallDisplay));
        OnPropertyChanged(nameof(DetailsLastUpdateDisplay));
        OnPropertyChanged(nameof(DetailsDataDirDisplay));
        OnPropertyChanged(nameof(DetailsCodePathDisplay));
        OnPropertyChanged(nameof(DetailsNativeLibDisplay));
        OnPropertyChanged(nameof(DetailsPermissionsSummary));
        OnPropertyChanged(nameof(DetailsAppOpsSummary));
        OnPropertyChanged(nameof(IsSelectedStopped));
        OnPropertyChanged(nameof(IsSelectedDebuggable));
        OnPropertyChanged(nameof(IsSelectedSuspended));
        OnPropertyChanged(nameof(HasSelectedApkPaths));
        OnPropertyChanged(nameof(HasSelectedPermissions));
        OnPropertyChanged(nameof(HasSelectedAppOps));
    }

    private static string FormatSdkLabel(int? api) => api switch
    {
        null => "?",
        36 => "API 36 (Android 16)",
        35 => "API 35 (Android 15)",
        34 => "API 34 (Android 14)",
        33 => "API 33 (Android 13)",
        32 => "API 32 (Android 12L)",
        31 => "API 31 (Android 12)",
        30 => "API 30 (Android 11)",
        29 => "API 29 (Android 10)",
        28 => "API 28 (Android 9)",
        27 => "API 27 (Android 8.1)",
        26 => "API 26 (Android 8.0)",
        _ => $"API {api}",
    };
}
