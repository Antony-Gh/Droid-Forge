using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Protocols;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using DroidForge.Desktop.Converters;
using DroidForge.Desktop.Localization;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;
using DroidForge.Modules;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DroidForge.Desktop.ViewModels;

public sealed partial class DeviceManagerViewModel : ViewModelBase, IDisposable
{
    private readonly IDeviceRegistry _deviceRegistry;
    private readonly IDeviceMaintenanceService _maintenanceService;
    private readonly IWorkspaceContext _workspace;
    private readonly IUiDispatcher _dispatcher;
    private readonly IClipboardService? _clipboard;
    private readonly IHostFilePicker? _filePicker;
    private readonly IHostFileOpener? _fileOpener;
    private readonly IScrcpyService? _scrcpyService;
    private readonly ICleanMirrorService? _cleanMirrorService;
    private readonly IFleetExecutionService? _fleetExecutionService;
    private readonly IOemCatalogService? _oemCatalogService;
    private readonly ISettingsService? _settingsService;
    private readonly IEmbeddedMirrorSetupService? _embeddedMirrorSetupService;
    private readonly IConfirmationService? _confirmationService;
    private readonly IAppManagerService? _appManagerService;
    private readonly ITransferQueueService? _transferQueueService;
    private readonly ILocalApkInspector? _localApkInspector;
    private readonly IRootAccessService? _rootAccessService;
    private readonly IBootPatchStagingService? _bootPatchStagingService;
    private readonly ILogger<DeviceManagerViewModel> _logger;

    private IReadOnlyList<DeviceProperty> _allProperties = [];
    private DeviceProfile? _loadedProfile;
    private FleetRunReport? _lastFleetReport;
    private CancellationTokenSource? _portForwardAutoCts;
    private readonly Lock _portForwardListLock = new();
    private string _lastAutoTunnelKey = string.Empty;
    private bool _disposed;

    [ObservableProperty]
    private bool _hasDevices;

    [ObservableProperty]
    private bool _hasSelectedDevice;

    [ObservableProperty]
    private bool _isSelectedFastboot;

    [ObservableProperty]
    private DeviceCardViewModel? _selectedCard;

    [ObservableProperty]
    private string _codename = "Unavailable";

    [ObservableProperty]
    private string _productName = "Unavailable";

    [ObservableProperty]
    private string _marketName = "Unavailable";

    [ObservableProperty]
    private string _userDeviceName = "Unavailable";

    [ObservableProperty]
    private string _buildId = "Unavailable";

    [ObservableProperty]
    private string _buildDisplayId = "Unavailable";

    [ObservableProperty]
    private string _securityPatch = "Unavailable";

    [ObservableProperty]
    private string _cpuAbi = "Unavailable";

    [ObservableProperty]
    private string _hardware = "Unavailable";

    [ObservableProperty]
    private string _bootloaderLockDisplay = "Unknown";

    [ObservableProperty]
    private string _slotDisplay = "Unavailable";

    [ObservableProperty]
    private string _basebandDisplay = "Unavailable";

    [ObservableProperty]
    private string _kernelOrBootloaderDisplay = "Unavailable";

    [ObservableProperty]
    private string _buildFingerprint = "Unavailable";

    [ObservableProperty]
    private string _batteryTemperature = "Unavailable";

    [ObservableProperty]
    private string _batteryVoltage = "Unavailable";

    [ObservableProperty]
    private string _batteryTechnology = "Unavailable";

    [ObservableProperty]
    private string _storageBreakdown = "Unavailable";

    [ObservableProperty]
    private string _sharedStorageBreakdown = "Unavailable";

    [ObservableProperty]
    private bool _canReboot;

    [ObservableProperty]
    private bool _canRebootRecoveryOrSideload;

    [ObservableProperty]
    private bool _canRunAdbDeviceActions;

    [ObservableProperty]
    private bool _isBusyQuickAction;

    [ObservableProperty]
    private bool _isScrcpyAvailable;

    [ObservableProperty]
    private string _scrcpyStatusText = "External scrcpy not checked (optional).";

    [ObservableProperty]
    private bool _isMirroringActive;

    [ObservableProperty]
    private bool _isEmbeddedMirrorActive;

    [ObservableProperty]
    private bool _isFfmpegAvailable;

    [ObservableProperty]
    private string _embeddedMirrorStatusText = "Clean-room mirroring idle (DroidForge Companion + LGPL FFmpeg).";

    [ObservableProperty]
    private bool _isEmbeddedAudioActive;

    [ObservableProperty]
    private bool _isEmbeddedAudioMuted;

    [ObservableProperty]
    private double _embeddedAudioVolume = 100.0;

    [ObservableProperty]
    private string _embeddedAudioStatusText = "Audio: Idle";

    private bool _syncingAudioStatusFromService;

    [ObservableProperty]
    private WriteableBitmap? _embeddedMirrorBitmap;

    [ObservableProperty]
    private string _embeddedMirrorInputText = string.Empty;

    [ObservableProperty]
    private string _embeddedMirrorCodec = "h264";

    [ObservableProperty]
    private decimal? _embeddedMirrorBitrateMbps = 8;

    [ObservableProperty]
    private string _embeddedMirrorTelemetryText = string.Empty;

    [ObservableProperty]
    private bool _hasEmbeddedMirrorTelemetry;

    [ObservableProperty]
    private bool _hasEmbeddedMirrorError;

    [ObservableProperty]
    private string _embeddedMirrorErrorBannerText = string.Empty;

    [ObservableProperty]
    private bool _isEmbeddedMirrorPoppedOut;

    [ObservableProperty]
    private bool _isEmbeddedMirrorFullScreen;

    [ObservableProperty]
    private bool _mirrorAudioOutputToPc = true;

    public bool IsMirrorAudioOutputPhone => !MirrorAudioOutputToPc;

    private bool _syncingAudioOutputToggle;
    private bool _switchingMirrorAudioOutput;

    private long _fpsWindowStartTicks;
    private int _fpsWindowFrames;
    private double _measuredMirrorFps;
    private PixelSize? _mirrorDeviceDisplaySize;

    public IReadOnlyList<string> EmbeddedMirrorCodecs { get; } = ["h264", "h265"];

    [ObservableProperty]
    private string _activeMirroringLabel = string.Empty;

    [ObservableProperty]
    private decimal? _scrcpyMaxSize = 1280;

    [ObservableProperty]
    private decimal? _scrcpyMaxFps = 60;

    [ObservableProperty]
    private bool _scrcpyStayAwake = true;

    [ObservableProperty]
    private bool _scrcpyTurnScreenOff;

    [ObservableProperty]
    private bool _scrcpyReadOnly;

    [ObservableProperty]
    private bool _scrcpyAlwaysOnTop;

    [ObservableProperty]
    private bool _scrcpyDisableAudio;

    [ObservableProperty]
    private bool _scrcpyVirtualDisplay;

    [ObservableProperty]
    private string _scrcpyVirtualDisplaySpec = string.Empty;

    [ObservableProperty]
    private bool _isScrcpyNoAudioSupported = true;

    [ObservableProperty]
    private bool _isScrcpyVirtualDisplaySupported = true;

    [ObservableProperty]
    private string _scrcpyCompatibilityHint = "Audio (--no-audio, v2.0+) and virtual display (--new-display, v3.0+) checked against detected scrcpy version.";

    [ObservableProperty]
    private string? _lastCapturedArtifactPath;

    public bool HasLastCapturedArtifact => !string.IsNullOrWhiteSpace(LastCapturedArtifactPath);

    [ObservableProperty]
    private string _rebootHint = string.Empty;

    [ObservableProperty]
    private bool _isAdvancedMode;

    [ObservableProperty]
    private string _propertyInspectorTitle = "Android System Properties (getprop)";

    [ObservableProperty]
    private string _propertySearchText = string.Empty;

    [ObservableProperty]
    private int _totalPropertyCount;

    // -------------------------------------------------------------------------
    // Root Access, Magisk / KernelSU Modules & Live Partition Extraction (v7.0.0)
    // -------------------------------------------------------------------------

    [ObservableProperty]
    private bool _isBusyRootAction;

    [ObservableProperty]
    private bool _isRootSuPresent;

    [ObservableProperty]
    private bool _isRootVerified;

    [ObservableProperty]
    private string _rootProviderBadge = "Unverified";

    [ObservableProperty]
    private string _rootSelinuxBadge = "Unknown";

    [ObservableProperty]
    private string _rootStatusSummary = "Click 'Probe Root' (non-intrusive) or 'Verify Root Access' (su -c id).";

    [ObservableProperty]
    private RootPartitionTarget _selectedRootPartition = RootPartitionTarget.InitBoot;

    [ObservableProperty]
    private string _lastRootDumpSummary = string.Empty;

    [ObservableProperty]
    private string _bootPatchGuidanceSummary = "Stage a stock boot/init_boot .img (or Samsung AP_*.tar.md5), push to /sdcard/Download, patch in Magisk/KernelSU, then pull & stage.";

    [ObservableProperty]
    private BootImageInspection? _stagedStockBootImage;

    [ObservableProperty]
    private BootImageInspection? _pulledPatchedBootImage;

    [ObservableProperty]
    private OdinTarPackagedImage? _packagedPatchedOdinTar;

    [ObservableProperty]
    private string _bootPatchStepSummary = string.Empty;

    public ObservableCollection<RootModuleInfo> RootModules { get; } = [];

    public IReadOnlyList<RootPartitionTarget> RootPartitionTargets { get; } = Enum.GetValues<RootPartitionTarget>();

    public bool HasRootModules => RootModules.Count > 0;

    public bool CanProbeRoot => CanRunAdbDeviceActions && _rootAccessService is not null && !IsBusyRootAction;

    public bool CanVerifyRoot => CanRunAdbDeviceActions && _rootAccessService is not null && !IsBusyRootAction;

    public bool CanManageRootModules => CanRunAdbDeviceActions && _rootAccessService is not null && IsRootVerified && IsAdvancedMode && !IsBusyRootAction;

    public bool CanRefreshRootModules => CanRunAdbDeviceActions && _rootAccessService is not null && IsRootVerified && !IsBusyRootAction;

    public bool CanExtractRootPartition => CanRunAdbDeviceActions && _rootAccessService is not null && IsRootVerified && IsAdvancedMode && !IsBusyRootAction;

    public bool HasBootPatchStaging => _bootPatchStagingService is not null && CanRunAdbDeviceActions;

    public bool CanPrepareStockBoot => HasBootPatchStaging && _filePicker is not null && !IsBusyRootAction;

    public bool CanPushStockBoot => HasBootPatchStaging && !IsBusyRootAction && StagedStockBootImage is not null;

    public bool CanPullPatchedBoot => HasBootPatchStaging && _filePicker is not null && !IsBusyRootAction;

    public bool CanPackagePatchedForOdin => HasBootPatchStaging && !IsBusyRootAction && PulledPatchedBootImage is not null;

    public bool CanStagePatchedInFirmware => HasBootPatchStaging && !IsBusyRootAction && PulledPatchedBootImage is not null;

    public string StagedStockBootDisplay => StagedStockBootImage is null
        ? "No stock boot/init_boot image staged yet."
        : $"{StagedStockBootImage.FileName} • {StagedStockBootImage.FormatKind} • SHA-256: {StagedStockBootImage.Sha256[..16]}...";

    public string PulledPatchedBootDisplay => PulledPatchedBootImage is null
        ? "No patched image pulled yet."
        : $"{PulledPatchedBootImage.FileName} • {PulledPatchedBootImage.FormatKind}{(PulledPatchedBootImage.LooksPatchedByRootManager ? $" • Marker: {PulledPatchedBootImage.PatchMarker}" : string.Empty)} • SHA-256: {PulledPatchedBootImage.Sha256[..16]}...";

    partial void OnIsBusyRootActionChanged(bool value) => NotifyRootCommandsChanged();
    partial void OnIsRootVerifiedChanged(bool value) => NotifyRootCommandsChanged();
    partial void OnStagedStockBootImageChanged(BootImageInspection? value) => NotifyRootCommandsChanged();
    partial void OnPulledPatchedBootImageChanged(BootImageInspection? value) => NotifyRootCommandsChanged();

    public DeviceManagerViewModel(
        IDeviceRegistry deviceRegistry,
        IDeviceMaintenanceService maintenanceService,
        IWorkspaceContext workspace,
        IUiDispatcher dispatcher,
        IClipboardService? clipboard = null,
        IHostFilePicker? filePicker = null,
        IHostFileOpener? fileOpener = null,
        IScrcpyService? scrcpyService = null,
        IFleetExecutionService? fleetExecutionService = null,
        IOemCatalogService? oemCatalogService = null,
        ILogger<DeviceManagerViewModel>? logger = null,
        ISettingsService? settingsService = null,
        ICleanMirrorService? cleanMirrorService = null,
        IEmbeddedMirrorSetupService? embeddedMirrorSetupService = null,
        IConfirmationService? confirmationService = null,
        IAppManagerService? appManagerService = null,
        ITransferQueueService? transferQueueService = null,
        ILocalApkInspector? localApkInspector = null,
        IRootAccessService? rootAccessService = null,
        IBootPatchStagingService? bootPatchStagingService = null)
    {
        _deviceRegistry = deviceRegistry ?? throw new ArgumentNullException(nameof(deviceRegistry));
        _maintenanceService = maintenanceService ?? throw new ArgumentNullException(nameof(maintenanceService));
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _clipboard = clipboard;
        _filePicker = filePicker;
        _fileOpener = fileOpener;
        _scrcpyService = scrcpyService;
        _cleanMirrorService = cleanMirrorService;
        _fleetExecutionService = fleetExecutionService;
        _oemCatalogService = oemCatalogService;
        _settingsService = settingsService;
        _embeddedMirrorSetupService = embeddedMirrorSetupService;
        _confirmationService = confirmationService;
        _appManagerService = appManagerService;
        _transferQueueService = transferQueueService;
        _localApkInspector = localApkInspector;
        _rootAccessService = rootAccessService;
        _bootPatchStagingService = bootPatchStagingService;
        _logger = logger ?? NullLogger<DeviceManagerViewModel>.Instance;

        _deviceRegistry.StateChanged += OnExternalChanged;
        _workspace.ModeChanged += OnExternalChanged;
        _workspace.PrivacyChanged += OnExternalChanged;
        if (_scrcpyService is not null)
        {
            _scrcpyService.SessionsChanged += OnExternalChanged;
        }
        if (_cleanMirrorService is not null)
        {
            _cleanMirrorService.FrameReceived += OnCleanMirrorFrameReceived;
            _cleanMirrorService.SessionEnded += OnCleanMirrorSessionEnded;
            _cleanMirrorService.AudioStatusChanged += OnCleanMirrorAudioStatusChanged;
        }
        if (_settingsService is not null)
        {
            _settingsService.SettingsChanged += OnSettingsChanged;
        }
        if (_rootAccessService is not null)
        {
            _rootAccessService.CapabilitiesChanged += OnRootCapabilitiesChanged;
        }

        ReloadPortForwardPresets();
        Synchronize();
        _ = RefreshUndoJournalAsync();
    }

    public ObservableCollection<DeviceCardViewModel> Devices { get; } = [];

    public ObservableCollection<DeviceProperty> FilteredProperties { get; } = [];

    public ObservableCollection<string> TelemetryWarnings { get; } = [];

    public ObservableCollection<UndoRecordItemViewModel> UndoRecords { get; } = [];

    public ObservableCollection<PortForwardItemViewModel> PortForwardRules { get; } = [];

    public ObservableCollection<PortForwardPresetItemViewModel> PortForwardPresets { get; } = [];

    public IReadOnlyList<AdbForwardDirection> ForwardDirections { get; } = Enum.GetValues<AdbForwardDirection>();

    [ObservableProperty]
    private bool _hasPortForwardRules;

    [ObservableProperty]
    private AdbForwardDirection _selectedForwardDirection = AdbForwardDirection.Forward;

    [ObservableProperty]
    private decimal? _forwardHostPort = 8080;

    [ObservableProperty]
    private decimal? _forwardDevicePort = 8080;

    [ObservableProperty]
    private string _forwardPresetLabelInput = string.Empty;

    public bool CanSavePortForwardPreset => IsAdvancedMode && _settingsService is not null;

    [ObservableProperty]
    private bool _hasUndoRecords;

    [ObservableProperty]
    private string _loadedProfileSummary = "No profile loaded. Export a conservative OEM template or import a .json profile.";

    [ObservableProperty]
    private string _fleetRunSummary = string.Empty;

    [ObservableProperty]
    private bool _hasLoadedProfile;

    [ObservableProperty]
    private bool _hasLastFleetReport;

    [ObservableProperty]
    private string _developerTopActivity = "Click 'Inspect Active Window' to query foreground activity";

    [ObservableProperty]
    private string _developerDisplayGeometry = "Not inspected yet";

    [ObservableProperty]
    private string _developerQuickStateSummary = "Stay awake: Unknown • Animations: Unknown • Layout bounds: Unknown";

    public bool HasWarnings => TelemetryWarnings.Count > 0;

    partial void OnPropertySearchTextChanged(string value) => ApplyPropertyFilter();

    partial void OnHasSelectedDeviceChanged(bool value) => CopyDeviceInfoCommand.NotifyCanExecuteChanged();

    partial void OnLastCapturedArtifactPathChanged(string? value) => OnPropertyChanged(nameof(HasLastCapturedArtifact));

    partial void OnCanRunAdbDeviceActionsChanged(bool value) => NotifyQuickActionCommands();

    partial void OnIsBusyQuickActionChanged(bool value) => NotifyQuickActionCommands();

    partial void OnIsMirroringActiveChanged(bool value) => NotifyQuickActionCommands();

    partial void OnIsEmbeddedMirrorActiveChanged(bool value) => NotifyQuickActionCommands();

    partial void OnIsEmbeddedAudioMutedChanged(bool value)
    {
        if (!_syncingAudioStatusFromService)
        {
            _cleanMirrorService?.SetAudioMuted(value);
        }
    }

    partial void OnEmbeddedAudioVolumeChanged(double value)
    {
        if (!_syncingAudioStatusFromService)
        {
            _cleanMirrorService?.SetAudioVolume((float)Math.Clamp(value / 100.0, 0.0, 1.0));
        }
    }

    partial void OnScrcpyDisableAudioChanged(bool value)
    {
        if (!_syncingAudioOutputToggle)
        {
            _syncingAudioOutputToggle = true;
            try
            {
                MirrorAudioOutputToPc = !value;
                OnPropertyChanged(nameof(IsMirrorAudioOutputPhone));
            }
            finally
            {
                _syncingAudioOutputToggle = false;
            }
        }

        if (!IsEmbeddedMirrorActive)
        {
            EmbeddedAudioStatusText = value
                ? "Audio: Disabled (--no-audio)"
                : "Audio: Ready (Android 10+ opt-in)";
        }
    }

    partial void OnMirrorAudioOutputToPcChanged(bool value)
    {
        OnPropertyChanged(nameof(IsMirrorAudioOutputPhone));
        if (!_syncingAudioOutputToggle)
        {
            _syncingAudioOutputToggle = true;
            try
            {
                ScrcpyDisableAudio = !value;
            }
            finally
            {
                _syncingAudioOutputToggle = false;
            }
        }
    }

    public event EventHandler? EmbeddedMirrorFrameRendered;

    public event EventHandler? EmbeddedMirrorPopoutRequested;

    public event EventHandler? EmbeddedMirrorFullScreenRequested;

    public bool CanExecuteQuickAction => CanRunAdbDeviceActions && !IsBusyQuickAction;

    public bool CanStartMirroring => CanExecuteQuickAction && !IsMirroringActive && _scrcpyService is not null;

    public bool CanStopMirroring => HasSelectedDevice && IsMirroringActive && _scrcpyService is not null;

    public bool CanStartEmbeddedMirror => CanExecuteQuickAction && !IsEmbeddedMirrorActive && _cleanMirrorService is not null;

    public bool CanSetupEmbeddedMirror => CanExecuteQuickAction && !IsEmbeddedMirrorActive && _embeddedMirrorSetupService is not null;

    public bool CanStopEmbeddedMirror => IsEmbeddedMirrorActive && _cleanMirrorService is not null;

    public bool CanManagePortForwards => CanExecuteQuickAction && IsAdvancedMode;

    [RelayCommand]
    public async Task ExportConservativeProfileAsync()
    {
        if (_filePicker is null)
        {
            return;
        }

        var manufacturer = _deviceRegistry.SelectedDevice?.Info?.Manufacturer;
        var profile = DeviceProfileSerializer.CreateConservativeCatalogProfile(manufacturer, _oemCatalogService);
        var path = await _filePicker.PickSaveFileAsync(
            "Save Reusable Device Profile",
            $"droidforge-profile-{SanitizeFileToken(manufacturer)}.json",
            "json",
            "DroidForge Device Profile (*.json)").ConfigureAwait(true);

        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            await AtomicFileWriter.WriteAllTextAsync(path, DeviceProfileSerializer.Serialize(profile)).ConfigureAwait(true);
            _loadedProfile = profile;
            HasLoadedProfile = true;
            LoadedProfileSummary = $"Loaded '{profile.Name}' ({profile.DisablePackages.Count} disable rule(s)) -> saved to {path}";
            _workspace.Notify($"Saved conservative device profile to '{path}'.", NotificationTone.Success);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            _logger.LogWarning(ex, "Failed to save conservative device profile to {Path}.", path);
            _workspace.Notify($"Failed to save device profile: {ex.Message}", NotificationTone.Error);
        }
    }

    [RelayCommand]
    public async Task ImportProfileAsync()
    {
        if (_filePicker is null)
        {
            return;
        }

        var file = await _filePicker.PickFileForUploadAsync("Import Device Profile (.json)").ConfigureAwait(true);

        if (string.IsNullOrWhiteSpace(file))
        {
            return;
        }

        string json;
        try
        {
            json = await File.ReadAllTextAsync(file).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            _logger.LogWarning(ex, "Failed to read device profile from {Path}.", file);
            _workspace.Notify($"Failed to read device profile: {ex.Message}", NotificationTone.Error);
            return;
        }

        var parsed = DeviceProfileSerializer.ParseAndValidate(json, _oemCatalogService);
        if (!parsed.IsSuccess)
        {
            _workspace.Notify(parsed.Error.Message, NotificationTone.Error);
            return;
        }

        _loadedProfile = parsed.Value;
        HasLoadedProfile = true;
        LoadedProfileSummary = $"Loaded '{_loadedProfile.Name}': {_loadedProfile.DisablePackages.Count} disable, {_loadedProfile.EnablePackages.Count} enable, {_loadedProfile.GrantPermissions.Count + _loadedProfile.RevokePermissions.Count} permission rule(s).";
        _workspace.Notify($"Validated profile '{_loadedProfile.Name}'.", NotificationTone.Success);
    }

    [RelayCommand]
    public async Task RunProfileOnFleetAsync()
    {
        if (_fleetExecutionService is null || _loadedProfile is null || IsBusyQuickAction)
        {
            return;
        }

        var onlineTargets = _deviceRegistry.Devices
            .Where(d => d.Engine == DeviceEngine.Adb && d.Status == DeviceStatus.Online && d.Mode == DeviceMode.System)
            .ToArray();

        if (onlineTargets.Length == 0)
        {
            _workspace.Notify("Connect at least one online ADB (System mode) device to run a fleet profile.", NotificationTone.Warning);
            return;
        }

        IsBusyQuickAction = true;
        try
        {
            var res = await _fleetExecutionService.ExecuteProfileAsync(
                _loadedProfile,
                onlineTargets,
                _workspace.MaskSerialNumbers).ConfigureAwait(true);

            if (!res.IsSuccess)
            {
                _workspace.Notify(res.Error.Message, NotificationTone.Error);
                return;
            }

            _lastFleetReport = res.Value;
            HasLastFleetReport = true;
            FleetRunSummary = $"Batch {res.Value.BatchId.ToString("N")[..8]} • {res.Value.SucceededDevices}/{res.Value.Devices.Count} device(s) clean: " +
                              string.Join("; ", res.Value.Devices.Select(d => $"{d.DisplayName}: {d.Summary}"));
            await RefreshUndoJournalAsync().ConfigureAwait(true);
            _workspace.Notify($"Fleet profile '{_loadedProfile.Name}' completed on {res.Value.Devices.Count} device(s).", NotificationTone.Success);
        }
        finally
        {
            IsBusyQuickAction = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanExecuteQuickAction))]
    public async Task RefreshDeveloperQuickStateAsync()
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (!CanExecuteQuickAction || selected is null)
        {
            return;
        }

        IsBusyQuickAction = true;
        try
        {
            var res = await _maintenanceService.GetDeveloperQuickStateAsync(selected.Serial).ConfigureAwait(true);
            if (!res.IsSuccess)
            {
                _workspace.Notify(res.Error.Message, NotificationTone.Warning);
                return;
            }

            var st = res.Value;
            DeveloperTopActivity = st.TopActivitySummary ?? "No resumed activity reported";
            DeveloperDisplayGeometry = st.DisplayGeometrySummary ?? "Unknown display size / density";
            var stayText = st.StayAwakeOnUsb is true ? "On" : (st.StayAwakeOnUsb is false ? "Off" : "Unknown");
            var boundsText = st.ShowLayoutBounds is true ? "On" : (st.ShowLayoutBounds is false ? "Off" : "Unknown");
            DeveloperQuickStateSummary = $"Stay awake: {stayText} • Animations: {st.AnimationScaleDisplay ?? "Unknown"} • Layout bounds: {boundsText}";
        }
        finally
        {
            IsBusyQuickAction = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanExecuteQuickAction))]
    public async Task SetStayAwakeAsync(bool enable)
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (!CanExecuteQuickAction || selected is null)
        {
            return;
        }

        IsBusyQuickAction = true;
        try
        {
            var (_, outcome) = await _maintenanceService.SetStayAwakeAsync(selected.Serial, enable).ConfigureAwait(true);
            if (outcome.IsSuccess)
            {
                _workspace.Notify($"Stay awake {(enable ? "enabled" : "disabled")} on {selected.DisplayName}.", NotificationTone.Success);
                await RefreshDeveloperQuickStateAsync().ConfigureAwait(true);
            }
            else
            {
                _workspace.Notify(outcome.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsBusyQuickAction = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanExecuteQuickAction))]
    public async Task SetAnimationScaleAsync(string? scaleName)
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (!CanExecuteQuickAction || selected is null || !Enum.TryParse<DeveloperAnimationScale>(scaleName, ignoreCase: true, out var scale))
        {
            return;
        }

        IsBusyQuickAction = true;
        try
        {
            var (_, outcome) = await _maintenanceService.SetAnimationScaleAsync(selected.Serial, scale).ConfigureAwait(true);
            if (outcome.IsSuccess)
            {
                _workspace.Notify($"Updated animation scales to {scale}.", NotificationTone.Success);
                await RefreshDeveloperQuickStateAsync().ConfigureAwait(true);
            }
            else
            {
                _workspace.Notify(outcome.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsBusyQuickAction = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanExecuteQuickAction))]
    public async Task SetLayoutBoundsAsync(bool enable)
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (!CanExecuteQuickAction || selected is null)
        {
            return;
        }

        IsBusyQuickAction = true;
        try
        {
            var (_, outcome) = await _maintenanceService.SetLayoutBoundsAsync(selected.Serial, enable).ConfigureAwait(true);
            if (outcome.IsSuccess)
            {
                _workspace.Notify($"Layout bounds {(enable ? "enabled" : "disabled")}.", NotificationTone.Success);
                await RefreshDeveloperQuickStateAsync().ConfigureAwait(true);
            }
            else
            {
                _workspace.Notify(outcome.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsBusyQuickAction = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanExecuteQuickAction))]
    public async Task ResetDisplayOverridesAsync()
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (!CanExecuteQuickAction || selected is null)
        {
            return;
        }

        IsBusyQuickAction = true;
        try
        {
            var (_, outcome) = await _maintenanceService.ResetDisplayOverridesAsync(selected.Serial).ConfigureAwait(true);
            if (outcome.IsSuccess)
            {
                _workspace.Notify($"Reset display resolution and density overrides on {selected.DisplayName}.", NotificationTone.Success);
                await RefreshDeveloperQuickStateAsync().ConfigureAwait(true);
            }
            else
            {
                _workspace.Notify(outcome.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsBusyQuickAction = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanManagePortForwards))]
    public async Task RefreshPortForwardsAsync()
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (!CanManagePortForwards || selected is null)
        {
            return;
        }

        CancelAutoPortForwardRefresh();
        IsBusyQuickAction = true;
        try
        {
            var res = await _maintenanceService.ListPortForwardsAsync(selected.Serial).ConfigureAwait(true);
            if (!res.IsSuccess)
            {
                _workspace.Notify(res.Error.Message, NotificationTone.Error);
                return;
            }

            ApplyPortForwardRules(res.Value);
        }
        finally
        {
            IsBusyQuickAction = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanManagePortForwards))]
    public async Task AddPortForwardAsync()
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (!CanManagePortForwards || selected is null)
        {
            return;
        }

        var hostPort = (int)Math.Round(ForwardHostPort ?? 0);
        var devicePort = (int)Math.Round(ForwardDevicePort ?? 0);
        IsBusyQuickAction = true;
        try
        {
            var (_, outcome) = await _maintenanceService.AddPortForwardAsync(
                selected.Serial,
                SelectedForwardDirection,
                hostPort,
                devicePort,
                allowAdvancedOperations: IsAdvancedMode).ConfigureAwait(true);

            if (!outcome.IsSuccess)
            {
                _workspace.Notify(outcome.Error.Message, NotificationTone.Error);
                return;
            }

            _workspace.Notify(
                $"Added {SelectedForwardDirection} tunnel (host:{hostPort} <-> device:{devicePort}) on {selected.DisplayName}.",
                NotificationTone.Success);
            IsBusyQuickAction = false;
            await RefreshPortForwardsAsync().ConfigureAwait(true);
        }
        finally
        {
            IsBusyQuickAction = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanManagePortForwards))]
    public async Task RemovePortForwardAsync(PortForwardItemViewModel? item)
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (!CanManagePortForwards || selected is null || item is null)
        {
            return;
        }

        IsBusyQuickAction = true;
        try
        {
            var (_, outcome) = await _maintenanceService.RemovePortForwardAsync(
                selected.Serial,
                item.Rule,
                allowAdvancedOperations: IsAdvancedMode).ConfigureAwait(true);

            if (!outcome.IsSuccess)
            {
                _workspace.Notify(outcome.Error.Message, NotificationTone.Error);
                return;
            }

            _workspace.Notify($"Removed tunnel {item.MappingSummary}.", NotificationTone.Info);
            IsBusyQuickAction = false;
            await RefreshPortForwardsAsync().ConfigureAwait(true);
        }
        finally
        {
            IsBusyQuickAction = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanManagePortForwards))]
    public async Task ApplyPortForwardPresetAsync(PortForwardPresetItemViewModel? presetItem)
    {
        if (presetItem is null)
        {
            return;
        }

        SelectedForwardDirection = presetItem.Preset.Direction;
        ForwardHostPort = presetItem.Preset.HostPort;
        ForwardDevicePort = presetItem.Preset.DevicePort;
        await AddPortForwardAsync().ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(CanSavePortForwardPreset))]
    public async Task SavePortForwardPresetAsync()
    {
        if (_settingsService is null || !IsAdvancedMode)
        {
            return;
        }

        var hostPort = (int)Math.Round(ForwardHostPort ?? 0);
        var devicePort = (int)Math.Round(ForwardDevicePort ?? 0);
        if (hostPort is < 1 or > 65535 || devicePort is < 1 or > 65535)
        {
            _workspace.Notify("Enter valid TCP ports (1–65535) before saving a preset.", NotificationTone.Warning);
            return;
        }

        var rawLabel = ForwardPresetLabelInput?.Trim();
        var label = string.IsNullOrWhiteSpace(rawLabel)
            ? $"{SelectedForwardDirection} {hostPort}↔{devicePort}"
            : rawLabel;

        var current = _settingsService.Current;
        var updatedList = current.PortForwardPresets
            .Where(p => !(p.Direction == SelectedForwardDirection
                && p.HostPort == hostPort
                && p.DevicePort == devicePort
                && string.Equals(p.Label, label, StringComparison.OrdinalIgnoreCase)))
            .Append(new SavedPortForwardPreset(label, SelectedForwardDirection, hostPort, devicePort))
            .ToArray();

        var res = await _settingsService.UpdateAsync(current with { PortForwardPresets = updatedList }).ConfigureAwait(true);
        if (!res.IsSuccess)
        {
            _workspace.Notify(res.Error.Message, NotificationTone.Error);
            return;
        }

        ForwardPresetLabelInput = string.Empty;
        ReloadPortForwardPresets();
        _workspace.Notify($"Saved port forwarding preset '{label}'.", NotificationTone.Success);
    }

    [RelayCommand(CanExecute = nameof(CanSavePortForwardPreset))]
    public async Task DeletePortForwardPresetAsync(PortForwardPresetItemViewModel? presetItem)
    {
        if (_settingsService is null || presetItem is null || presetItem.IsBuiltIn)
        {
            return;
        }

        var current = _settingsService.Current;
        var remaining = current.PortForwardPresets
            .Where(p => !Equals(p, presetItem.Preset))
            .ToArray();

        var res = await _settingsService.UpdateAsync(current with { PortForwardPresets = remaining }).ConfigureAwait(true);
        if (!res.IsSuccess)
        {
            _workspace.Notify(res.Error.Message, NotificationTone.Error);
            return;
        }

        ReloadPortForwardPresets();
        _workspace.Notify($"Removed preset '{presetItem.Preset.Label}'.", NotificationTone.Info);
    }

    [RelayCommand]
    public async Task ExportLastFleetReportAsync()
    {
        if (_fleetExecutionService is null || _lastFleetReport is null || _filePicker is null)
        {
            return;
        }

        var path = await _filePicker.PickSaveFileAsync(
            "Export Fleet Run Report",
            $"droidforge-fleet-report-{DateTime.Now:yyyyMMdd_HHmmss}.json",
            "json",
            "JSON Report (*.json)").ConfigureAwait(true);

        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            await AtomicFileWriter.WriteAllTextAsync(path, _fleetExecutionService.ExportReportJson(_lastFleetReport)).ConfigureAwait(true);
            _workspace.Notify($"Exported fleet report to '{path}'.", NotificationTone.Success);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            _logger.LogWarning(ex, "Failed to export fleet JSON report to {Path}.", path);
            _workspace.Notify($"Failed to export fleet report: {ex.Message}", NotificationTone.Error);
        }
    }

    [RelayCommand]
    public async Task ExportLastFleetReportCsvAsync()
    {
        if (_fleetExecutionService is null || _lastFleetReport is null || _filePicker is null)
        {
            return;
        }

        var path = await _filePicker.PickSaveFileAsync(
            "Export Fleet Run Report CSV",
            $"droidforge-fleet-report-{DateTime.Now:yyyyMMdd_HHmmss}.csv",
            "csv",
            "CSV Spreadsheet (*.csv)").ConfigureAwait(true);

        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            await AtomicFileWriter.WriteAllTextAsync(path, _fleetExecutionService.ExportReportCsv(_lastFleetReport)).ConfigureAwait(true);
            _workspace.Notify($"Exported fleet CSV report to '{path}'.", NotificationTone.Success);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            _logger.LogWarning(ex, "Failed to export fleet CSV report to {Path}.", path);
            _workspace.Notify($"Failed to export fleet CSV report: {ex.Message}", NotificationTone.Error);
        }
    }

    [RelayCommand]
    public async Task RefreshUndoJournalAsync()
    {
        if (_fleetExecutionService is null)
        {
            return;
        }

        try
        {
            var entries = await _fleetExecutionService.GetRecentUndoRecordsAsync(limit: 40).ConfigureAwait(true);
            var mask = _workspace.MaskSerialNumbers;
            _dispatcher.Post(() =>
            {
                UndoRecords.Clear();
                foreach (var entry in entries)
                {
                    UndoRecords.Add(new UndoRecordItemViewModel(entry, mask, RollbackUndoItemCommand));
                }

                HasUndoRecords = UndoRecords.Count > 0;
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to refresh undo journal records.");
            _dispatcher.Post(() =>
                _workspace.Notify($"Could not refresh undo journal: {ex.Message}", NotificationTone.Warning));
        }
    }

    [RelayCommand]
    public async Task RollbackUndoItemAsync(UndoRecordItemViewModel? item)
    {
        if (_fleetExecutionService is null || item is null || item.IsRolledBack)
        {
            return;
        }

        IsBusyQuickAction = true;
        try
        {
            var res = await _fleetExecutionService.RollbackUndoRecordAsync(item.Id).ConfigureAwait(true);
            if (res.IsSuccess)
            {
                await RefreshUndoJournalAsync().ConfigureAwait(true);
                _workspace.Notify($"Rolled back '{item.Target}' to '{item.PreviousState}'.", NotificationTone.Success);
            }
            else
            {
                _workspace.Notify(res.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsBusyQuickAction = false;
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelectedDevice))]
    private async Task CopyDeviceInfoAsync()
    {
        var summary = FormatSelectedDeviceSummary();
        if (string.IsNullOrWhiteSpace(summary))
        {
            return;
        }

        if (_clipboard is null)
        {
            _workspace.Notify("Clipboard service is unavailable.", NotificationTone.Warning);
            return;
        }

        var copied = await _clipboard.SetTextAsync(summary).ConfigureAwait(true);
        if (copied)
        {
            _workspace.Notify($"Copied device info for {SelectedCard?.DisplayName ?? "selected device"} to clipboard.", NotificationTone.Success);
        }
        else
        {
            _workspace.Notify("Could not copy device info to clipboard.", NotificationTone.Error);
        }
    }

    /// <summary>Formats a clean, copyable plain-text engineering summary of the currently selected device.</summary>
    public string FormatSelectedDeviceSummary()
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (selected is null)
        {
            return string.Empty;
        }

        var serialDisplay = _workspace.MaskSerialNumbers
            ? DroidForge.Core.ValueObjects.SerialMasker.Mask(selected.Serial)
            : selected.Serial;

        var lines = new List<string>
        {
            $"Device: {selected.DisplayName}",
            $"Serial: {serialDisplay}",
            $"Engine / Status / Mode: {selected.Engine} | {selected.Status} | {selected.Mode} ({selected.ConnectionType})",
            $"Market Name: {MarketName}",
            $"User Device Name: {UserDeviceName}",
            $"Codename: {Codename}",
            $"Variant / Product: {ProductName}",
            $"Android Version: {selected.Info?.AndroidVersion ?? "Unavailable"} (API {selected.Info?.SdkLevel?.ToString() ?? "Unavailable"})",
            $"Build ID: {BuildId} ({BuildDisplayId})",
            $"Security Patch: {SecurityPatch}",
            $"CPU ABI: {CpuAbi}",
            $"Hardware Platform: {Hardware}",
            $"Baseband / Radio: {BasebandDisplay}",
            $"Bootloader Lock: {BootloaderLockDisplay}",
            $"Active A/B Slot: {SlotDisplay}",
            $"Kernel / Bootloader: {KernelOrBootloaderDisplay}",
            $"Battery: {(selected.Info?.Battery?.Percent is { } pct ? $"{pct}%" : "Unavailable")} | Temp: {BatteryTemperature} | Voltage: {BatteryVoltage} | Chemistry: {BatteryTechnology}",
            $"Internal Storage: {(selected.Info?.Storage is { TotalBytes: > 0 } st ? $"{DisplayFormatters.FormatBytes(st.AvailableBytes)} free / {DisplayFormatters.FormatBytes(st.TotalBytes)}" : "Unavailable")}",
            $"Shared Storage: {(selected.Info?.SharedStorage is { TotalBytes: > 0 } sh ? $"{DisplayFormatters.FormatBytes(sh.AvailableBytes)} free / {DisplayFormatters.FormatBytes(sh.TotalBytes)}" : "Unavailable")}",
            $"Build Fingerprint: {BuildFingerprint}",
        };

        return string.Join(Environment.NewLine, lines);
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        var (_, outcome) = await _maintenanceService.ScanDevicesAsync().ConfigureAwait(true);
        if (!outcome.IsSuccess)
        {
            _workspace.Notify(outcome.Error.Message, NotificationTone.Error);
        }
    }

    [RelayCommand]
    private Task RebootSystemAsync() => ExecuteRebootAsync(RebootMode.System);

    [RelayCommand]
    private Task RebootRecoveryAsync() => ExecuteRebootAsync(RebootMode.Recovery);

    [RelayCommand]
    private Task RebootBootloaderAsync() => ExecuteRebootAsync(RebootMode.Bootloader);

    [RelayCommand]
    private Task RebootSideloadAsync() => ExecuteRebootAsync(RebootMode.Sideload);

    [RelayCommand(CanExecute = nameof(CanExecuteQuickAction))]
    public async Task CaptureScreenshotAsync()
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (!CanExecuteQuickAction || selected is null || _filePicker is null)
        {
            return;
        }

        var suggested = $"droidforge_{SanitizeFileToken(selected.DisplayName)}_{DateTime.Now:yyyyMMdd_HHmmss}.png";
        var destPath = await _filePicker.PickSaveFileAsync(
            $"Save Screenshot ({selected.DisplayName})",
            suggested,
            "png",
            "PNG Image (*.png)").ConfigureAwait(true);

        if (string.IsNullOrWhiteSpace(destPath))
        {
            return;
        }

        IsBusyQuickAction = true;
        try
        {
            var (_, outcome) = await _maintenanceService.CaptureScreenshotAsync(selected.Serial, destPath).ConfigureAwait(true);
            if (outcome.IsSuccess)
            {
                LastCapturedArtifactPath = outcome.Value;
                _workspace.Notify($"Screenshot saved to '{outcome.Value}'.", NotificationTone.Success);
            }
            else
            {
                _workspace.Notify(outcome.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsBusyQuickAction = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanExecuteQuickAction))]
    public async Task CollectBugreportAsync()
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (!CanExecuteQuickAction || selected is null || _filePicker is null)
        {
            return;
        }

        var suggested = $"droidforge-bugreport_{SanitizeFileToken(selected.DisplayName)}_{DateTime.Now:yyyyMMdd_HHmmss}.zip";
        var destPath = await _filePicker.PickSaveFileAsync(
            $"Save ADB Bugreport ({selected.DisplayName})",
            suggested,
            "zip",
            "ZIP Archive (*.zip)").ConfigureAwait(true);

        if (string.IsNullOrWhiteSpace(destPath))
        {
            return;
        }

        IsBusyQuickAction = true;
        try
        {
            using var busy = _workspace.BeginBusyOperation(
                Strings.BusyCollectingBugreportTitle,
                string.Format(Strings.BusyCollectingBugreportDeviceDetailFormat, selected.DisplayName));
            _workspace.Notify($"Collecting adb bugreport from {selected.DisplayName} (this may take a few minutes)...", NotificationTone.Info);
            var (_, outcome) = await _maintenanceService.CaptureBugreportAsync(selected.Serial, destPath).ConfigureAwait(true);
            if (outcome.IsSuccess)
            {
                LastCapturedArtifactPath = outcome.Value;
                _workspace.Notify($"Bugreport saved to '{outcome.Value}'.", NotificationTone.Success);
            }
            else if (outcome.Error.Code != ErrorCode.ConfirmationDeclined)
            {
                _workspace.Notify(outcome.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsBusyQuickAction = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanStartMirroring))]
    public async Task StartMirroringAsync()
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (!CanStartMirroring || selected is null || _scrcpyService is null)
        {
            return;
        }

        IsBusyQuickAction = true;
        try
        {
            var options = BuildScrcpyOptions(recordFilePath: null);
            var (_, outcome) = await _scrcpyService.StartMirroringAsync(selected.Serial, options).ConfigureAwait(true);
            if (outcome.IsSuccess)
            {
                Synchronize();
                _workspace.Notify($"Started external scrcpy screen mirroring (PID {outcome.Value.ProcessId}).", NotificationTone.Success);
            }
            else
            {
                _workspace.Notify(outcome.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsBusyQuickAction = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanStartMirroring))]
    public async Task RecordMirroringAsync()
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (!CanStartMirroring || selected is null || _scrcpyService is null || _filePicker is null)
        {
            return;
        }

        var suggested = $"droidforge_screen_{SanitizeFileToken(selected.DisplayName)}_{DateTime.Now:yyyyMMdd_HHmmss}.mp4";
        var destPath = await _filePicker.PickSaveFileAsync(
            $"Record Screen via scrcpy ({selected.DisplayName})",
            suggested,
            "mp4",
            "MP4 Video (*.mp4)").ConfigureAwait(true);

        if (string.IsNullOrWhiteSpace(destPath))
        {
            return;
        }

        IsBusyQuickAction = true;
        try
        {
            var options = BuildScrcpyOptions(destPath);
            var (_, outcome) = await _scrcpyService.StartMirroringAsync(selected.Serial, options).ConfigureAwait(true);
            if (outcome.IsSuccess)
            {
                Synchronize();
                _workspace.Notify($"Mirroring & recording screen to '{destPath}'.", NotificationTone.Success);
            }
            else
            {
                _workspace.Notify(outcome.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsBusyQuickAction = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanStopMirroring))]
    public void StopMirroring()
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (selected is null || _scrcpyService is null)
        {
            return;
        }

        if (_scrcpyService.StopMirroring(selected.Serial))
        {
            Synchronize();
            _workspace.Notify($"Stopped scrcpy session for {selected.DisplayName}.", NotificationTone.Info);
        }
    }

    [RelayCommand(CanExecute = nameof(CanSetupEmbeddedMirror))]
    public async Task SetupEmbeddedMirrorAsync()
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (!CanSetupEmbeddedMirror || selected is null)
        {
            return;
        }

        IsBusyQuickAction = true;
        try
        {
            var ready = await EnsureEmbeddedMirrorReadyAsync(selected.Serial, selected.DisplayName).ConfigureAwait(true);
            if (ready)
            {
                _workspace.Notify(
                    $"Embedded mirroring prerequisites verified and ready for {selected.DisplayName}.",
                    NotificationTone.Success);
            }

            Synchronize();
        }
        finally
        {
            IsBusyQuickAction = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanStartEmbeddedMirror))]
    public async Task StartEmbeddedMirrorAsync()
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (!CanStartEmbeddedMirror || selected is null || _cleanMirrorService is null)
        {
            return;
        }

        IsBusyQuickAction = true;
        try
        {
            await StartEmbeddedMirrorCoreAsync(selected).ConfigureAwait(true);
            Synchronize();
        }
        finally
        {
            IsBusyQuickAction = false;
        }
    }

    private async Task<bool> StartEmbeddedMirrorCoreAsync(AndroidDevice selected)
    {
        if (_cleanMirrorService is null)
        {
            return false;
        }

        using var busy = _workspace.BeginBusyOperation(
            Strings.BusyStartingMirrorTitle,
            string.Format(Strings.BusyCheckingCompanionDetailFormat, selected.DisplayName));

        var bitrateMbps = Math.Clamp(EmbeddedMirrorBitrateMbps ?? 8m, 1m, 50m);
        var opts = new CleanMirrorStartOptions(
            MaxSize: ScrcpyMaxSize is > 0 ? (int)ScrcpyMaxSize.Value : 1280,
            MaxFps: ScrcpyMaxFps is > 0 ? (int)ScrcpyMaxFps.Value : 60,
            VideoBitrateBps: (int)(bitrateMbps * 1_000_000m),
            VideoCodec: string.Equals(EmbeddedMirrorCodec, "h265", StringComparison.OrdinalIgnoreCase) ? "h265" : "h264",
            IncludeAudio: MirrorAudioOutputToPc);

        _cleanMirrorService.SetAudioMuted(IsEmbeddedAudioMuted);
        _cleanMirrorService.SetAudioVolume((float)Math.Clamp(EmbeddedAudioVolume / 100.0, 0.0, 1.0));
        _mirrorDeviceDisplaySize = null;

        if (_embeddedMirrorSetupService is not null)
        {
            var upgradeCheck = await _embeddedMirrorSetupService.InspectPrerequisitesAsync(selected.Serial).ConfigureAwait(true);
            if (upgradeCheck.IsSuccess && upgradeCheck.Value.Action == EmbeddedMirrorSetupAction.UpgradeAndPinLocalApk)
            {
                var preflight = upgradeCheck.Value;
                var observedSha = preflight.CompanionStatus?.ObservedSignerSha256;
                var localSha = preflight.LocalApkDetails?.Signing?.Sha256Fingerprint;
                var sameVerifiedSigner = !string.IsNullOrWhiteSpace(observedSha)
                    && !string.IsNullOrWhiteSpace(localSha)
                    && string.Equals(observedSha, localSha, StringComparison.OrdinalIgnoreCase);

                bool upgraded;
                if (sameVerifiedSigner && preflight.LocalApkCandidate is not null)
                {
                    var targetVersion = preflight.LocalApkDetails?.VersionName
                        ?? preflight.LocalApkDetails?.VersionCode?.ToString()
                        ?? "latest";
                    EmbeddedMirrorStatusText = $"Updating DroidForge Companion to v{targetVersion} on {selected.DisplayName}...";
                    busy.ReportProgress(string.Format(Strings.BusyUpdatingCompanionDetailFormat, targetVersion, selected.DisplayName));
                    var installRes = await _embeddedMirrorSetupService
                        .InstallAndPinCompanionAsync(selected.Serial, preflight.LocalApkCandidate.FilePath)
                        .ConfigureAwait(true);
                    if (!installRes.IsSuccess || installRes.Value.State != CompanionVerificationState.Verified)
                    {
                        var reason = installRes.IsSuccess ? installRes.Value.Summary : installRes.Error.Message;
                        HasEmbeddedMirrorError = true;
                        EmbeddedMirrorErrorBannerText = reason;
                        _workspace.Notify(reason, NotificationTone.Error);
                        Synchronize();
                        return false;
                    }

                    _workspace.Notify($"Updated DroidForge Companion to v{targetVersion} on {selected.DisplayName}.", NotificationTone.Success);
                    upgraded = true;
                }
                else
                {
                    upgraded = await EnsureEmbeddedMirrorReadyAsync(selected.Serial, selected.DisplayName).ConfigureAwait(true);
                }

                if (!upgraded)
                {
                    Synchronize();
                    return false;
                }
            }
        }

        busy.ReportProgress(string.Format(Strings.BusyConnectingMirrorDetailFormat, selected.DisplayName));
        var res = await _cleanMirrorService.StartAsync(selected.Serial, opts).ConfigureAwait(true);
        if (!res.IsSuccess
            && _embeddedMirrorSetupService is not null
            && IsRecoverableEmbeddedPrerequisiteError(res.Error))
        {
            var ready = await EnsureEmbeddedMirrorReadyAsync(selected.Serial, selected.DisplayName).ConfigureAwait(true);
            if (!ready)
            {
                Synchronize();
                return false;
            }

            busy.ReportProgress(string.Format(Strings.BusyConnectingMirrorDetailFormat, selected.DisplayName));
            res = await _cleanMirrorService.StartAsync(selected.Serial, opts).ConfigureAwait(true);
        }

        if (res.IsSuccess)
        {
            _ = RefreshMirrorDeviceDisplaySizeAsync(selected.Serial);
            IsEmbeddedMirrorActive = true;
            HasEmbeddedMirrorError = false;
            EmbeddedMirrorErrorBannerText = string.Empty;
            HasEmbeddedMirrorTelemetry = false;
            EmbeddedMirrorTelemetryText = string.Empty;
            _fpsWindowStartTicks = 0;
            _fpsWindowFrames = 0;
            _measuredMirrorFps = 0;
            EmbeddedMirrorStatusText = $"Clean-room mirroring active for {selected.DisplayName} (awaiting first keyframe...)";
            _workspace.Notify(
                $"Started clean-room mirroring ({(MirrorAudioOutputToPc ? "PC audio" : "Phone speaker")}) for {selected.DisplayName}.",
                NotificationTone.Success);
            return true;
        }

        HasEmbeddedMirrorError = true;
        EmbeddedMirrorErrorBannerText = res.Error.Message;
        _workspace.Notify(res.Error.Message, NotificationTone.Error);
        return false;
    }

    [RelayCommand]
    public async Task SetMirrorAudioOutputAsync(string? target)
    {
        var routeToPc = string.Equals(target, "pc", StringComparison.OrdinalIgnoreCase);
        var changed = MirrorAudioOutputToPc != routeToPc;
        MirrorAudioOutputToPc = routeToPc;

        if (!changed || !IsEmbeddedMirrorActive || _cleanMirrorService is null || IsBusyQuickAction)
        {
            return;
        }

        var selected = _deviceRegistry.SelectedDevice;
        if (selected is null)
        {
            return;
        }

        IsBusyQuickAction = true;
        _switchingMirrorAudioOutput = true;
        try
        {
            using var busy = _workspace.BeginBusyOperation(
                Strings.BusySwitchingAudioTitle,
                routeToPc ? Strings.BusyAudioPcDetail : Strings.BusyAudioPhoneDetail);
            EmbeddedMirrorStatusText = routeToPc
                ? "Switching audio output to PC speakers..."
                : "Restoring audio output to phone speaker...";
            await _cleanMirrorService.StopAsync().ConfigureAwait(true);
            var restarted = await StartEmbeddedMirrorCoreAsync(selected).ConfigureAwait(true);
            if (!restarted)
            {
                IsEmbeddedMirrorActive = false;
                IsEmbeddedMirrorPoppedOut = false;
                IsEmbeddedMirrorFullScreen = false;
            }
            else if (!routeToPc)
            {
                EmbeddedAudioStatusText = "Audio: Disabled (--no-audio)";
            }

            Synchronize();
        }
        finally
        {
            _switchingMirrorAudioOutput = false;
            IsBusyQuickAction = false;
        }
    }

    private static bool IsRecoverableEmbeddedPrerequisiteError(DroidForge.Core.Results.ErrorInfo error) =>
        error.Code is ErrorCode.ToolNotFound or ErrorCode.VerificationFailed
        || (error.Code == ErrorCode.ValidationFailed
            && error.Message.Contains("Companion", StringComparison.OrdinalIgnoreCase));

    private async Task<bool> EnsureEmbeddedMirrorReadyAsync(string serial, string displayName)
    {
        if (_embeddedMirrorSetupService is null)
        {
            return true;
        }

        Result<EmbeddedMirrorPreflightResult> preflightRes;
        using (_workspace.BeginBusyOperation(
            Strings.BusyCheckingMirrorPrereqTitle,
            string.Format(Strings.BusyCheckingCompanionDetailFormat, displayName)))
        {
            preflightRes = await _embeddedMirrorSetupService.InspectPrerequisitesAsync(serial).ConfigureAwait(true);
        }

        if (!preflightRes.IsSuccess)
        {
            _workspace.Notify(preflightRes.Error.Message, NotificationTone.Error);
            return false;
        }

        var preflight = preflightRes.Value;
        switch (preflight.Action)
        {
            case EmbeddedMirrorSetupAction.Ready:
                return true;

            case EmbeddedMirrorSetupAction.DeviceNotReady:
                _workspace.Notify(preflight.Summary, NotificationTone.Warning);
                return false;

            case EmbeddedMirrorSetupAction.InstallAndPinLocalApk:
            case EmbeddedMirrorSetupAction.UpgradeAndPinLocalApk:
            {
                var apk = preflight.LocalApkCandidate!;
                var details = preflight.LocalApkDetails!;
                var confirmed = _confirmationService is null || await _confirmationService.ConfirmAsync(new ConfirmationRequest
                {
                    Title = preflight.Action == EmbeddedMirrorSetupAction.UpgradeAndPinLocalApk
                        ? "Update & Pin DroidForge Companion?"
                        : "Install & Pin DroidForge Companion?",
                    Message = $"{preflight.Summary} Confirm to install '{Path.GetFileName(apk.FilePath)}' via ADB and pin its X.509 SHA-256 signer automatically.",
                    Risk = RiskLevel.Low,
                    DataLossPossible = false,
                    ConfirmButtonText = "Install & Pin",
                    Details =
                    [
                        $"Device: {displayName}",
                        $"Package: {details.PackageName} (v{details.VersionName ?? "?"} / code {details.VersionCode?.ToString() ?? "?"})",
                        $"APK: {apk.FilePath}",
                        $"Signer SHA-256: {details.Signing?.Sha256Fingerprint ?? "Unavailable"}",
                    ],
                }).ConfigureAwait(true);

                if (!confirmed)
                {
                    return false;
                }

                Result<CompanionVerificationResult> installRes;
                using (_workspace.BeginBusyOperation(
                    Strings.BusyInstallingCompanionTitle,
                    string.Format(Strings.BusyInstallingCompanionDetailFormat, Path.GetFileName(apk.FilePath), displayName)))
                {
                    installRes = await _embeddedMirrorSetupService.InstallAndPinCompanionAsync(serial, apk.FilePath).ConfigureAwait(true);
                }

                if (!installRes.IsSuccess)
                {
                    _workspace.Notify(installRes.Error.Message, NotificationTone.Error);
                    return false;
                }

                if (installRes.Value.State != CompanionVerificationState.Verified)
                {
                    _workspace.Notify(installRes.Value.Summary, NotificationTone.Warning);
                    return false;
                }

                _workspace.Notify("Installed and pinned DroidForge Companion APK.", NotificationTone.Success);
                break;
            }

            case EmbeddedMirrorSetupAction.PinAlreadyInstalled:
            {
                var profile = preflight.ProposedProfile;
                var confirmed = _confirmationService is null || await _confirmationService.ConfirmAsync(new ConfirmationRequest
                {
                    Title = "Pin Installed Companion Signer?",
                    Message = $"{preflight.Summary} Confirm to trust and pin this X.509 SHA-256 signer fingerprint for '{displayName}'.",
                    Risk = RiskLevel.Low,
                    DataLossPossible = false,
                    ConfirmButtonText = "Pin Signer",
                    Details =
                    [
                        $"Package: {profile?.PackageName ?? "com.droidforge.companion"}",
                        $"Installed versionCode: {profile?.MinVersionCode?.ToString() ?? "unknown"}",
                        $"Signer SHA-256: {profile?.ExpectedSignerSha256 ?? "Unavailable"}",
                    ],
                }).ConfigureAwait(true);

                if (!confirmed)
                {
                    return false;
                }

                Result<CompanionVerificationResult> pinRes;
                using (_workspace.BeginBusyOperation(
                    Strings.BusyPinningCompanionTitle,
                    string.Format(Strings.BusyPinningCompanionDetailFormat, displayName)))
                {
                    pinRes = await _embeddedMirrorSetupService.PinInstalledCompanionAsync(serial).ConfigureAwait(true);
                }

                if (!pinRes.IsSuccess || pinRes.Value.State != CompanionVerificationState.Verified)
                {
                    _workspace.Notify(pinRes.IsSuccess ? pinRes.Value.Summary : pinRes.Error.Message, NotificationTone.Warning);
                    return false;
                }

                _workspace.Notify("Pinned installed DroidForge Companion signer identity.", NotificationTone.Success);
                break;
            }

            case EmbeddedMirrorSetupAction.PickCompanionApk:
            {
                if (_filePicker is null)
                {
                    _workspace.Notify(preflight.Summary, NotificationTone.Warning);
                    return false;
                }

                var picked = await _filePicker.PickFileForUploadAsync("Select DroidForge Companion APK to Install & Pin").ConfigureAwait(true);
                if (string.IsNullOrWhiteSpace(picked))
                {
                    return false;
                }

                Result<CompanionVerificationResult> installRes;
                using (_workspace.BeginBusyOperation(
                    Strings.BusyInstallingCompanionTitle,
                    string.Format(Strings.BusyInstallingCompanionDetailFormat, Path.GetFileName(picked), displayName)))
                {
                    installRes = await _embeddedMirrorSetupService.InstallAndPinCompanionAsync(serial, picked).ConfigureAwait(true);
                }
                if (!installRes.IsSuccess || installRes.Value.State != CompanionVerificationState.Verified)
                {
                    _workspace.Notify(installRes.IsSuccess ? installRes.Value.Summary : installRes.Error.Message, NotificationTone.Warning);
                    return false;
                }

                _workspace.Notify("Installed and pinned selected DroidForge Companion APK.", NotificationTone.Success);
                break;
            }
        }

        // Re-check FFmpeg readiness after companion setup.
        var postCheck = await _embeddedMirrorSetupService.InspectPrerequisitesAsync(serial).ConfigureAwait(true);
        if (postCheck.IsSuccess && !postCheck.Value.IsFfmpegReady)
        {
            var openSettings = _confirmationService is not null && await _confirmationService.ConfirmAsync(new ConfirmationRequest
            {
                Title = "LGPL-2.1 FFmpeg Required",
                Message = "DroidForge Companion is ready, but LGPL-2.1 FFmpeg is not installed on this computer yet. Open Settings to download and verify LGPL FFmpeg?",
                Risk = RiskLevel.Low,
                DataLossPossible = false,
                ConfirmButtonText = "Open Settings",
                Details =
                [
                    "Per ADR-003, FFmpeg is downloaded only with explicit LGPL-2.1 acceptance and SHA-256 checksum verification.",
                    $"Or place ffmpeg on your system PATH / {postCheck.Value.FfmpegStatus.SourceDescription}.",
                ],
            }).ConfigureAwait(true);

            if (openSettings)
            {
                _workspace.NavigateTo(Modules.NavigationSectionId.Settings);
            }
            else
            {
                _workspace.Notify("Install LGPL-2.1 FFmpeg in Settings (or on system PATH) before starting embedded mirroring.", NotificationTone.Warning);
            }

            return false;
        }

        return postCheck.IsSuccess && postCheck.Value.Action == EmbeddedMirrorSetupAction.Ready;
    }

    [RelayCommand(CanExecute = nameof(CanStopEmbeddedMirror))]
    public async Task StopEmbeddedMirrorAsync()
    {
        if (_cleanMirrorService is null)
        {
            return;
        }

        await _cleanMirrorService.StopAsync().ConfigureAwait(true);
        _mirrorDeviceDisplaySize = null;
        IsEmbeddedMirrorActive = false;
        IsEmbeddedMirrorPoppedOut = false;
        IsEmbeddedMirrorFullScreen = false;
        HasEmbeddedMirrorTelemetry = false;
        EmbeddedMirrorTelemetryText = string.Empty;
        Synchronize();
    }

    [RelayCommand(CanExecute = nameof(CanStopEmbeddedMirror))]
    private void RequestEmbeddedMirrorPopout() => EmbeddedMirrorPopoutRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand(CanExecute = nameof(CanStopEmbeddedMirror))]
    private void RequestEmbeddedMirrorFullScreen() => EmbeddedMirrorFullScreenRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void OpenLogsAndHistory() => _workspace.NavigateTo(NavigationSectionId.LogsAndHistory);

    [RelayCommand]
    private void DismissEmbeddedMirrorError()
    {
        HasEmbeddedMirrorError = false;
        EmbeddedMirrorErrorBannerText = string.Empty;
    }

    [RelayCommand(CanExecute = nameof(CanStopEmbeddedMirror))]
    public void ToggleEmbeddedAudioMute() => IsEmbeddedAudioMuted = !IsEmbeddedAudioMuted;

    [RelayCommand(CanExecute = nameof(CanStopEmbeddedMirror))]
    public async Task SendEmbeddedHardwareKeyAsync(string? keyCodeText)
    {
        if (_cleanMirrorService is null || !int.TryParse(keyCodeText, out var keyCode) || keyCode < 0)
        {
            return;
        }

        await _cleanMirrorService.SendControlAsync(new MirrorKeyControlMessage(MirrorKeyAction.Down, keyCode, 0, 0, 0)).ConfigureAwait(false);
        await _cleanMirrorService.SendControlAsync(new MirrorKeyControlMessage(MirrorKeyAction.Up, keyCode, 0, 0, 0)).ConfigureAwait(false);
    }

    [RelayCommand(CanExecute = nameof(CanStopEmbeddedMirror))]
    public async Task SetEmbeddedDisplayPowerAsync(string? stateText)
    {
        if (_cleanMirrorService is null)
        {
            return;
        }

        var powerOn = string.Equals(stateText, "on", StringComparison.OrdinalIgnoreCase);
        var res = await _cleanMirrorService.SendControlAsync(new MirrorDisplayPowerControlMessage(powerOn)).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            _workspace.Notify(res.Error.Message, NotificationTone.Warning);
        }
    }

    [RelayCommand(CanExecute = nameof(CanStopEmbeddedMirror))]
    public async Task SendEmbeddedTextAsync()
    {
        if (_cleanMirrorService is null || string.IsNullOrEmpty(EmbeddedMirrorInputText))
        {
            return;
        }

        var text = EmbeddedMirrorInputText;
        var res = await _cleanMirrorService.SendControlAsync(new MirrorTextControlMessage(text)).ConfigureAwait(true);
        if (res.IsSuccess)
        {
            EmbeddedMirrorInputText = string.Empty;
        }
        else
        {
            _workspace.Notify(res.Error.Message, NotificationTone.Warning);
        }
    }

    [RelayCommand(CanExecute = nameof(CanStopEmbeddedMirror))]
    public async Task SendEmbeddedClipboardAsync()
    {
        if (_cleanMirrorService is null || string.IsNullOrEmpty(EmbeddedMirrorInputText))
        {
            return;
        }

        var text = EmbeddedMirrorInputText;
        var res = await _cleanMirrorService.SendControlAsync(new MirrorSetClipboardControlMessage(PasteAfterSet: true, text)).ConfigureAwait(true);
        if (res.IsSuccess)
        {
            EmbeddedMirrorInputText = string.Empty;
        }
        else
        {
            _workspace.Notify(res.Error.Message, NotificationTone.Warning);
        }
    }

    public Task SendEmbeddedDirectTextAsync(string? text)
    {
        if (_cleanMirrorService is null || !IsEmbeddedMirrorActive || string.IsNullOrEmpty(text))
        {
            return Task.CompletedTask;
        }

        return _cleanMirrorService.SendControlAsync(new MirrorTextControlMessage(text));
    }

    public Task SendEmbeddedRawKeyAsync(MirrorKeyAction action, int androidKeyCode, int metaState = 0)
    {
        if (_cleanMirrorService is null || !IsEmbeddedMirrorActive || androidKeyCode < 0)
        {
            return Task.CompletedTask;
        }

        return _cleanMirrorService.SendControlAsync(new MirrorKeyControlMessage(action, androidKeyCode, 0, metaState, 0));
    }

    public async Task SendEmbeddedScrollGestureAsync(double normalizedX, double normalizedY, double wheelDeltaY)
    {
        if (_cleanMirrorService is null || !IsEmbeddedMirrorActive || Math.Abs(wheelDeltaY) < 0.01)
        {
            return;
        }

        var (w, h) = ResolveMirrorTouchTargetResolution();
        var nx = (ushort)Math.Clamp(Math.Round(normalizedX * 65535.0), 0, 65535);
        var clampedStart = Math.Clamp(normalizedY, 0.0, 1.0);
        var deltaNorm = Math.Clamp(wheelDeltaY * 0.10, -0.30, 0.30);
        var clampedEnd = Math.Clamp(clampedStart + deltaNorm, 0.0, 1.0);

        var startNy = (ushort)Math.Clamp(Math.Round(clampedStart * 65535.0), 0, 65535);
        await _cleanMirrorService.SendControlAsync(new MirrorTouchControlMessage(MirrorTouchAction.Down, 0L, nx, startNy, w, h, 65535, 1)).ConfigureAwait(false);

        const int steps = 4;
        ushort lastNy = startNy;
        for (var step = 1; step <= steps; step++)
        {
            await Task.Delay(12).ConfigureAwait(false);
            if (_disposed || !IsEmbeddedMirrorActive)
            {
                return;
            }

            var t = (double)step / steps;
            var interpolated = clampedStart + ((clampedEnd - clampedStart) * t);
            lastNy = (ushort)Math.Clamp(Math.Round(interpolated * 65535.0), 0, 65535);
            await _cleanMirrorService.SendControlAsync(new MirrorTouchControlMessage(MirrorTouchAction.Move, 0L, nx, lastNy, w, h, 65535, 1)).ConfigureAwait(false);
        }

        await Task.Delay(8).ConfigureAwait(false);
        await _cleanMirrorService.SendControlAsync(new MirrorTouchControlMessage(MirrorTouchAction.Up, 0L, nx, lastNy, w, h, 0, 0)).ConfigureAwait(false);
    }

    public async Task HandleMirrorFileDropAsync(IReadOnlyList<string> localPaths)
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (selected is null
            || selected.Engine != DeviceEngine.Adb
            || selected.Status != DeviceStatus.Online
            || selected.Mode != DeviceMode.System
            || localPaths is null
            || localPaths.Count == 0)
        {
            return;
        }

        var existingFiles = localPaths
            .Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (existingFiles.Count == 0)
        {
            _workspace.Notify("Drop one or more valid host files or APKs onto the mirrored screen.", NotificationTone.Warning);
            return;
        }

        var apkFiles = existingFiles.Where(LocalApkInspector.IsSupportedPackagePath).ToList();
        var regularFiles = existingFiles.Where(p => !LocalApkInspector.IsSupportedPackagePath(p)).ToList();

        if (apkFiles.Count > 0)
        {
            if (_appManagerService is null)
            {
                _workspace.Notify("Application installation service is unavailable.", NotificationTone.Error);
            }
            else
            {
                LocalApkInspection? inspection = null;
                if (_localApkInspector is not null)
                {
                    var inspectRes = await _localApkInspector.InspectAsync(apkFiles, selected.Info?.CpuAbi).ConfigureAwait(true);
                    if (inspectRes.IsSuccess)
                    {
                        inspection = inspectRes.Value;
                    }
                }

                var primaryName = inspection?.DisplayTitle ?? Path.GetFileName(apkFiles[0]);
                var confirmed = _confirmationService is null || await _confirmationService.ConfirmAsync(new ConfirmationRequest
                {
                    Title = apkFiles.Count == 1
                        ? "Install Dropped APK onto Device?"
                        : $"Install {apkFiles.Count} Dropped APKs?",
                    Message = $"Install '{primaryName}' onto {selected.DisplayName}?",
                    Risk = RiskLevel.Low,
                    DataLossPossible = false,
                    ConfirmButtonText = "Install APK",
                    DeviceSerial = selected.Serial,
                    DeviceName = selected.DisplayName,
                    Details = inspection is null
                        ? apkFiles.Select(Path.GetFileName).Cast<string>().ToArray()
                        :
                        [
                            $"Package: {inspection.PackageName ?? Path.GetFileName(apkFiles[0])}",
                            $"Version: {inspection.VersionName ?? "?"} (code {inspection.VersionCode?.ToString() ?? "?"})",
                            $"Source: {Path.GetFileName(apkFiles[0])}",
                        ],
                }).ConfigureAwait(true);

                if (confirmed)
                {
                    using var busy = _workspace.BeginBusyOperation(
                        Strings.BusyInstallingDroppedApkTitle,
                        string.Format(Strings.BusyInstallingDroppedApkDetailFormat, Path.GetFileName(apkFiles[0]), selected.DisplayName));
                    var (_, outcome) = await _appManagerService.InstallApksAsync(selected.Serial, apkFiles).ConfigureAwait(true);
                    _workspace.Notify(
                        outcome.IsSuccess
                            ? $"Installed '{Path.GetFileName(apkFiles[0])}' onto {selected.DisplayName}."
                            : outcome.Error.Message,
                        outcome.IsSuccess ? NotificationTone.Success : NotificationTone.Error);
                }
            }
        }

        if (regularFiles.Count > 0)
        {
            if (_transferQueueService is null)
            {
                _workspace.Notify("File transfer queue service is unavailable.", NotificationTone.Error);
                return;
            }

            if (!RemotePath.TryCreate("/sdcard/Download", out var remoteDownloadDir))
            {
                return;
            }

            using var busy = _workspace.BeginBusyOperation(
                Strings.BusyUploadingMirrorDropTitle,
                string.Format(Strings.BusyUploadingMirrorDropDetailFormat, regularFiles.Count, selected.DisplayName),
                0);

            var queuedCount = 0;
            for (var i = 0; i < regularFiles.Count; i++)
            {
                var file = regularFiles[i];
                busy.ReportProgress(
                    string.Format(Strings.BusyUploadingSingleFileFormat, Path.GetFileName(file), i + 1, regularFiles.Count),
                    ((i + 1) * 100.0) / regularFiles.Count);

                var enqueueRes = await _transferQueueService.EnqueueUploadAsync(
                    selected.Serial,
                    file,
                    remoteDownloadDir.Value,
                    conflictPolicy: TransferConflictPolicy.Rename).ConfigureAwait(true);
                if (enqueueRes.IsSuccess)
                {
                    queuedCount++;
                }
            }

            if (queuedCount > 0)
            {
                _transferQueueService.StartQueuedJobs();
                _workspace.Notify(
                    $"Queued {queuedCount} file(s) to upload to /sdcard/Download on {selected.DisplayName}.",
                    NotificationTone.Success);
            }
            else
            {
                _workspace.Notify("Could not queue dropped file(s) for upload.", NotificationTone.Warning);
            }
        }
    }

    public async Task SendEmbeddedPointerAsync(MirrorTouchAction action, double normalizedX, double normalizedY, ushort buttons)
    {
        if (_cleanMirrorService is null || !IsEmbeddedMirrorActive)
        {
            return;
        }

        var (w, h) = ResolveMirrorTouchTargetResolution();
        var nx = (ushort)Math.Clamp(Math.Round(normalizedX * 65535.0), 0, 65535);
        var ny = (ushort)Math.Clamp(Math.Round(normalizedY * 65535.0), 0, 65535);
        var pressure = action == MirrorTouchAction.Up ? (ushort)0 : (ushort)65535;

        await _cleanMirrorService.SendControlAsync(
            new MirrorTouchControlMessage(action, PointerId: 0L, nx, ny, w, h, pressure, buttons)).ConfigureAwait(false);
    }

    private (ushort Width, ushort Height) ResolveMirrorTouchTargetResolution()
    {
        var bmpSize = EmbeddedMirrorBitmap?.PixelSize;
        var target = _mirrorDeviceDisplaySize ?? bmpSize ?? new PixelSize(1080, 2400);
        if (bmpSize is { Width: > 0, Height: > 0 } streamSize)
        {
            var streamLandscape = streamSize.Width > streamSize.Height;
            var targetLandscape = target.Width > target.Height;
            if (streamLandscape != targetLandscape)
            {
                target = new PixelSize(target.Height, target.Width);
            }
        }

        return (
            (ushort)Math.Clamp(target.Width, 1, ushort.MaxValue),
            (ushort)Math.Clamp(target.Height, 1, ushort.MaxValue));
    }

    private async Task RefreshMirrorDeviceDisplaySizeAsync(string serial)
    {
        try
        {
            var outcome = await _maintenanceService.GetDeveloperQuickStateAsync(serial).ConfigureAwait(false);
            if (!outcome.IsSuccess || string.IsNullOrWhiteSpace(outcome.Value.DisplayGeometrySummary))
            {
                return;
            }

            if (TryParseDisplayDimensions(outcome.Value.DisplayGeometrySummary, out var width, out var height))
            {
                _dispatcher.Post(() =>
                {
                    if (!_disposed
                        && string.Equals(_deviceRegistry.SelectedDevice?.Serial, serial, StringComparison.Ordinal))
                    {
                        _mirrorDeviceDisplaySize = new PixelSize(width, height);
                    }
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Best-effort display geometry query failed while starting embedded mirror.");
        }
    }

    private static bool TryParseDisplayDimensions(string summary, out int width, out int height)
    {
        width = 0;
        height = 0;

        foreach (var token in summary.Split([' ', '@', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var sep = token.IndexOfAny(['x', 'X', '×']);
            if (sep <= 0 || sep + 1 >= token.Length)
            {
                continue;
            }

            if (int.TryParse(token[..sep], out var w)
                && int.TryParse(token[(sep + 1)..], out var h)
                && w is >= 100 and <= 16384
                && h is >= 100 and <= 16384)
            {
                width = w;
                height = h;
                return true;
            }
        }

        return false;
    }

    private void OnCleanMirrorFrameReceived(object? sender, CleanMirrorFrameEventArgs e)
    {
        _dispatcher.Post(() =>
        {
            if (_disposed)
            {
                return;
            }

            var frame = e.Frame;
            if (frame.Width <= 0 || frame.Height <= 0)
            {
                return;
            }

            var existingBitmap = EmbeddedMirrorBitmap;
            var requiresNewBitmap = existingBitmap is null
                || existingBitmap.PixelSize.Width != frame.Width
                || existingBitmap.PixelSize.Height != frame.Height;

            var targetBitmap = requiresNewBitmap
                ? new WriteableBitmap(
                    new PixelSize(frame.Width, frame.Height),
                    new Vector(96, 96),
                    PixelFormat.Bgra8888,
                    AlphaFormat.Premul)
                : existingBitmap!;

            using (var fb = targetBitmap.Lock())
            {
                var src = frame.BgraPixels.ToArray();
                if (fb.RowBytes == frame.StrideBytes)
                {
                    Marshal.Copy(src, 0, fb.Address, Math.Min(src.Length, fb.RowBytes * frame.Height));
                }
                else
                {
                    var rowCopy = Math.Min(fb.RowBytes, frame.StrideBytes);
                    for (var y = 0; y < frame.Height; y++)
                    {
                        Marshal.Copy(src, y * frame.StrideBytes, IntPtr.Add(fb.Address, y * fb.RowBytes), rowCopy);
                    }
                }
            }

            if (requiresNewBitmap)
            {
                EmbeddedMirrorBitmap = targetBitmap;
                existingBitmap?.Dispose();
            }

            var nowTicks = Environment.TickCount64;
            if (_fpsWindowStartTicks == 0)
            {
                _fpsWindowStartTicks = nowTicks;
                _fpsWindowFrames = 1;
            }
            else
            {
                _fpsWindowFrames++;
                var elapsedMs = nowTicks - _fpsWindowStartTicks;
                if (elapsedMs >= 500)
                {
                    _measuredMirrorFps = (_fpsWindowFrames * 1000.0) / elapsedMs;
                    _fpsWindowStartTicks = nowTicks;
                    _fpsWindowFrames = 0;
                }
            }

            var codecUpper = string.Equals(EmbeddedMirrorCodec, "h265", StringComparison.OrdinalIgnoreCase) ? "H265" : "H264";
            var fpsSegment = _measuredMirrorFps > 0.1
                ? $"{_measuredMirrorFps:F1} fps • "
                : string.Empty;
            EmbeddedMirrorTelemetryText = $"{frame.Width}×{frame.Height} • {fpsSegment}{codecUpper} • Frame #{e.FrameSequence}";
            HasEmbeddedMirrorTelemetry = true;
            EmbeddedMirrorStatusText = $"Clean-room stream: {frame.Width}×{frame.Height} (frame #{e.FrameSequence})";
            EmbeddedMirrorFrameRendered?.Invoke(this, EventArgs.Empty);
        });
    }

    private void OnCleanMirrorSessionEnded(object? sender, string reason)
    {
        _dispatcher.Post(() =>
        {
            if (_disposed || _switchingMirrorAudioOutput)
            {
                return;
            }

            IsEmbeddedMirrorActive = false;
            IsEmbeddedMirrorPoppedOut = false;
            IsEmbeddedMirrorFullScreen = false;
            IsEmbeddedAudioActive = false;
            HasEmbeddedMirrorTelemetry = false;
            EmbeddedMirrorTelemetryText = string.Empty;
            _fpsWindowStartTicks = 0;
            _fpsWindowFrames = 0;
            _measuredMirrorFps = 0;
            _mirrorDeviceDisplaySize = null;
            EmbeddedMirrorStatusText = reason;
            if (!reason.StartsWith("Ended clean-room mirroring", StringComparison.Ordinal)
                && !string.Equals(reason, "Mirroring stopped.", StringComparison.Ordinal))
            {
                HasEmbeddedMirrorError = true;
                EmbeddedMirrorErrorBannerText = reason;
            }

            EmbeddedAudioStatusText = !MirrorAudioOutputToPc
                ? "Audio: Disabled (--no-audio)"
                : "Audio: Ready (Android 10+ opt-in)";
            Synchronize();
        });
    }

    private void OnCleanMirrorAudioStatusChanged(object? sender, MirrorAudioStatus status)
    {
        _dispatcher.Post(() =>
        {
            if (_disposed)
            {
                return;
            }

            _syncingAudioStatusFromService = true;
            try
            {
                IsEmbeddedAudioActive = status.IsAudioActive;
                if (IsEmbeddedAudioMuted != status.IsMuted)
                {
                    IsEmbeddedAudioMuted = status.IsMuted;
                }

                EmbeddedAudioStatusText = status.Description;
            }
            finally
            {
                _syncingAudioStatusFromService = false;
            }
        });
    }

    [RelayCommand]
    private async Task OpenLastCapturedArtifactAsync()
    {
        if (!string.IsNullOrWhiteSpace(LastCapturedArtifactPath) && _fileOpener is not null)
        {
            var res = await _fileOpener.OpenFileAsync(LastCapturedArtifactPath).ConfigureAwait(true);
            if (!res.IsSuccess)
            {
                _workspace.Notify(res.Error.Message, NotificationTone.Error);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelAutoPortForwardRefresh();
        _deviceRegistry.StateChanged -= OnExternalChanged;
        _workspace.ModeChanged -= OnExternalChanged;
        _workspace.PrivacyChanged -= OnExternalChanged;
        if (_scrcpyService is not null)
        {
            _scrcpyService.SessionsChanged -= OnExternalChanged;
        }
        if (_cleanMirrorService is not null)
        {
            _cleanMirrorService.FrameReceived -= OnCleanMirrorFrameReceived;
            _cleanMirrorService.SessionEnded -= OnCleanMirrorSessionEnded;
            _cleanMirrorService.AudioStatusChanged -= OnCleanMirrorAudioStatusChanged;
        }
        EmbeddedMirrorBitmap?.Dispose();
        EmbeddedMirrorBitmap = null;
        if (_settingsService is not null)
        {
            _settingsService.SettingsChanged -= OnSettingsChanged;
        }
        if (_rootAccessService is not null)
        {
            _rootAccessService.CapabilitiesChanged -= OnRootCapabilitiesChanged;
        }
    }

    private void OnSettingsChanged(object? sender, AppSettings e) => _dispatcher.Post(ReloadPortForwardPresets);

    private void ReloadPortForwardPresets()
    {
        PortForwardPresets.Clear();
        SavedPortForwardPreset[] builtIns =
        [
            new("Metro", AdbForwardDirection.Reverse, 8081, 8081),
            new("Vite", AdbForwardDirection.Reverse, 5173, 5173),
            new("Localhost", AdbForwardDirection.Forward, 8080, 8080),
            new("API Dev", AdbForwardDirection.Reverse, 3000, 3000),
        ];

        foreach (var preset in builtIns)
        {
            PortForwardPresets.Add(new PortForwardPresetItemViewModel(
                preset,
                isBuiltIn: true,
                ApplyPortForwardPresetCommand,
                DeletePortForwardPresetCommand));
        }

        if (_settingsService is not null)
        {
            foreach (var saved in _settingsService.Current.PortForwardPresets)
            {
                PortForwardPresets.Add(new PortForwardPresetItemViewModel(
                    saved,
                    isBuiltIn: false,
                    ApplyPortForwardPresetCommand,
                    DeletePortForwardPresetCommand));
            }
        }
    }

    private void CancelAutoPortForwardRefresh()
    {
        var prev = Interlocked.Exchange(ref _portForwardAutoCts, null);
        if (prev is not null)
        {
            try { prev.Cancel(); } catch (ObjectDisposedException) { } finally { prev.Dispose(); }
        }
    }

    private void TriggerAutoPortForwardRefresh(string serial)
    {
        CancelAutoPortForwardRefresh();
        var cts = new CancellationTokenSource();
        _portForwardAutoCts = cts;
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                var res = await _maintenanceService.ListPortForwardsAsync(serial, token).ConfigureAwait(false);
                if (token.IsCancellationRequested || _disposed || !res.IsSuccess)
                {
                    return;
                }

                _dispatcher.Post(() =>
                {
                    if (_disposed || token.IsCancellationRequested
                        || !string.Equals(_deviceRegistry.SelectedDevice?.Serial, serial, StringComparison.Ordinal))
                    {
                        return;
                    }

                    ApplyPortForwardRules(res.Value);
                });
            }
            catch (OperationCanceledException)
            {
            }
        }, CancellationToken.None);
    }

    private void ApplyPortForwardRules(IReadOnlyList<AdbPortForwardRule> rules)
    {
        lock (_portForwardListLock)
        {
            PortForwardRules.Clear();
            foreach (var rule in rules)
            {
                PortForwardRules.Add(new PortForwardItemViewModel(rule, RemovePortForwardCommand));
            }

            HasPortForwardRules = PortForwardRules.Count > 0;
        }
    }

    private async Task ExecuteRebootAsync(RebootMode mode)
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (selected is null)
        {
            return;
        }

        var (_, outcome) = await _maintenanceService.RebootDeviceAsync(selected.Serial, mode).ConfigureAwait(true);
        if (outcome.IsSuccess)
        {
            _workspace.Notify($"Reboot ({mode}) initiated for {selected.DisplayName}.", NotificationTone.Success);
        }
        else if (outcome.Error.Code != ErrorCode.ConfirmationDeclined)
        {
            _workspace.Notify(outcome.Error.Message, NotificationTone.Error);
        }
    }

    private void OnExternalChanged(object? sender, EventArgs e) => _dispatcher.Post(Synchronize);

    private string _lastDevicesSignature = string.Empty;

    private void Synchronize()
    {
        var all = _deviceRegistry.Devices;
        var selected = _deviceRegistry.SelectedDevice;
        var mask = _workspace.MaskSerialNumbers;
        var adv = _workspace.IsAdvancedMode;

        IsAdvancedMode = adv;
        OnPropertyChanged(nameof(CanManagePortForwards));

        var sig = string.Join(';', all.Select(d => $"{d.Serial}:{(int)d.Status}:{(int)d.Mode}:{(int)d.Engine}:{d.DisplayName}:{d.Info?.Battery?.Percent}:{d.Info?.Storage?.AvailableBytes}"))
            + $"|{selected?.Serial}|{mask}|{adv}";
        if (!string.Equals(sig, _lastDevicesSignature, StringComparison.Ordinal))
        {
            _lastDevicesSignature = sig;
            Devices.Clear();
            foreach (var d in all)
            {
                var isSel = selected is not null && string.Equals(selected.Serial, d.Serial, StringComparison.Ordinal);
                Devices.Add(new DeviceCardViewModel(d, isSel, mask, adv, _deviceRegistry.SelectDevice));
            }

            SelectedCard = selected is not null
                ? new DeviceCardViewModel(selected, true, mask, adv, _deviceRegistry.SelectDevice)
                : null;
        }

        HasDevices = Devices.Count > 0;

        if (selected is null)
        {
            CancelAutoPortForwardRefresh();
            _lastAutoTunnelKey = string.Empty;
            HasSelectedDevice = false;
            IsSelectedFastboot = false;
            SelectedCard = null;
            _allProperties = [];
            TotalPropertyCount = 0;
            FilteredProperties.Clear();
            TelemetryWarnings.Clear();
            PortForwardRules.Clear();
            HasPortForwardRules = false;
            CanReboot = false;
            CanRebootRecoveryOrSideload = false;
            CanRunAdbDeviceActions = false;
            IsMirroringActive = false;
            ActiveMirroringLabel = string.Empty;
            if (_cleanMirrorService is not null && !_cleanMirrorService.IsActive)
            {
                IsEmbeddedAudioActive = false;
                EmbeddedAudioStatusText = !MirrorAudioOutputToPc
                    ? "Audio: Disabled (--no-audio)"
                    : "Audio: Ready (Android 10+ opt-in)";
            }

            RebootHint = "Select an online ADB or Fastboot device to inspect hardware details or execute maintenance reboots.";
            OnPropertyChanged(nameof(HasWarnings));
            return;
        }

        HasSelectedDevice = true;
        IsSelectedFastboot = selected.Engine == DeviceEngine.Fastboot;

        if (selected.Engine == DeviceEngine.Fastboot)
        {
            var fb = selected.FastbootInfo;
            Codename = DisplayFormatters.OrUnavailable(fb?.Product);
            ProductName = DisplayFormatters.OrUnavailable(fb?.Variant ?? fb?.Product);
            MarketName = "Unavailable (Fastboot)";
            UserDeviceName = "Unavailable (Fastboot)";
            BuildId = "Unavailable (Fastboot)";
            BuildDisplayId = "Unavailable (Fastboot)";
            SecurityPatch = "Unavailable (Fastboot)";
            CpuAbi = "Unavailable (Fastboot)";
            Hardware = DisplayFormatters.OrUnavailable(fb?.HardwareRevision);
            BootloaderLockDisplay = fb is null
                ? "Unknown"
                : fb.SecureBoot is { } sb
                    ? $"{fb.LockState} (Secure Boot: {(sb ? "Yes" : "No")})"
                    : fb.LockState.ToString();
            SlotDisplay = fb?.CurrentSlot is { } slot
                ? fb.SlotCount is { } sc ? $"Slot {slot.ToUpperInvariant()} ({sc} slots)" : $"Slot {slot.ToUpperInvariant()}"
                : "Unavailable";
            BasebandDisplay = DisplayFormatters.OrUnavailable(fb?.BasebandVersion);
            KernelOrBootloaderDisplay = DisplayFormatters.OrUnavailable(fb?.BootloaderVersion);
            BuildFingerprint = "Unavailable in Bootloader mode";
            BatteryTemperature = "Unavailable";
            BatteryVoltage = "Unavailable";
            BatteryTechnology = "Unavailable";
            StorageBreakdown = "Unavailable in Bootloader mode";
            SharedStorageBreakdown = "Unavailable in Bootloader mode";
            PropertyInspectorTitle = "Bootloader Variables (fastboot getvar)";
            _allProperties = fb?.Variables ?? [];
        }
        else
        {
            var info = selected.Info;
            Codename = DisplayFormatters.OrUnavailable(info?.DeviceCodename ?? selected.ListingDevice);
            ProductName = DisplayFormatters.OrUnavailable(info?.ProductName ?? selected.ListingProduct);
            MarketName = DisplayFormatters.OrUnavailable(info?.MarketName);
            UserDeviceName = DisplayFormatters.OrUnavailable(info?.UserDeviceName);
            BuildId = DisplayFormatters.OrUnavailable(info?.BuildId);
            BuildDisplayId = DisplayFormatters.OrUnavailable(info?.BuildDisplayId);
            SecurityPatch = DisplayFormatters.OrUnavailable(info?.SecurityPatch);
            CpuAbi = DisplayFormatters.OrUnavailable(info?.CpuAbi);
            Hardware = DisplayFormatters.OrUnavailable(info?.Hardware);
            BootloaderLockDisplay = info is null
                ? "Unknown"
                : info.VerifiedBootState is { } vbs
                    ? $"{info.LockState} (Verified Boot: {vbs})"
                    : info.LockState.ToString();
            SlotDisplay = info?.ActiveSlot is { } slot ? $"Slot {slot.ToUpperInvariant()}" : "Unavailable";
            BasebandDisplay = DisplayFormatters.OrUnavailable(info?.BasebandVersion);
            KernelOrBootloaderDisplay = DisplayFormatters.OrUnavailable(info?.KernelVersion);
            BuildFingerprint = DisplayFormatters.OrUnavailable(info?.BuildFingerprint);

            BatteryTemperature = info?.Battery?.TemperatureCelsius is { } temp ? $"{temp:0.0} °C" : "Unavailable";
            BatteryVoltage = info?.Battery?.VoltageMillivolts is { } mv ? $"{mv} mV" : "Unavailable";
            BatteryTechnology = DisplayFormatters.OrUnavailable(info?.Battery?.Technology);

            StorageBreakdown = info?.Storage is { } st
                ? $"{st.MountPoint}: {DisplayFormatters.FormatBytes(st.UsedBytes)} used / {DisplayFormatters.FormatBytes(st.AvailableBytes)} free ({DisplayFormatters.FormatBytes(st.TotalBytes)} total)"
                : "Unavailable";

            SharedStorageBreakdown = info?.SharedStorage is { } sst
                ? $"{sst.MountPoint}: {DisplayFormatters.FormatBytes(sst.UsedBytes)} used / {DisplayFormatters.FormatBytes(sst.AvailableBytes)} free ({DisplayFormatters.FormatBytes(sst.TotalBytes)} total)"
                : "Unavailable";

            PropertyInspectorTitle = "Android System Properties (getprop)";
            _allProperties = info?.Properties ?? [];
        }

        CanReboot = selected.Capabilities.CanReboot;
        CanRebootRecoveryOrSideload = selected.Capabilities.CanRebootToRecoveryOrSideload;
        CanRunAdbDeviceActions = selected.Engine == DeviceEngine.Adb
            && selected.Status == DeviceStatus.Online
            && selected.Mode == DeviceMode.System;

        var autoTunnelKey = adv && CanRunAdbDeviceActions ? $"{selected.Serial}|1" : string.Empty;
        if (!string.Equals(_lastAutoTunnelKey, autoTunnelKey, StringComparison.Ordinal))
        {
            _lastAutoTunnelKey = autoTunnelKey;
            if (autoTunnelKey.Length > 0)
            {
                TriggerAutoPortForwardRefresh(selected.Serial);
            }
            else
            {
                CancelAutoPortForwardRefresh();
                PortForwardRules.Clear();
                HasPortForwardRules = false;
            }
        }

        var scrcpyTool = _deviceRegistry.ConnectionState.ScrcpyTool;
        IsScrcpyAvailable = scrcpyTool.IsAvailable;
        ScrcpyStatusText = scrcpyTool.IsAvailable
            ? $"External scrcpy {scrcpyTool.Version ?? "detected"} ({scrcpyTool.Source})"
            : "External scrcpy not found in PATH or Settings (optional, never bundled).";

        IsScrcpyNoAudioSupported = !scrcpyTool.IsAvailable || ScrcpyCompatibility.SupportsNoAudio(scrcpyTool.Version);
        IsScrcpyVirtualDisplaySupported = !scrcpyTool.IsAvailable || ScrcpyCompatibility.SupportsVirtualDisplay(scrcpyTool.Version);
        if (!IsScrcpyNoAudioSupported)
        {
            ScrcpyDisableAudio = false;
        }
        if (!IsScrcpyVirtualDisplaySupported)
        {
            ScrcpyVirtualDisplay = false;
        }

        ScrcpyCompatibilityHint = !scrcpyTool.IsAvailable
            ? "Install external scrcpy 2.0+ (--no-audio) / 3.0+ (--new-display) to enable extended controls."
            : (ScrcpyCompatibility.TryParseVersion(scrcpyTool.Version, out var ver)
                ? (ver!.Major >= 3
                    ? $"scrcpy {ver}: audio toggle (--no-audio) and virtual display (--new-display) supported."
                    : ver.Major == 2
                        ? $"scrcpy {ver}: audio toggle (--no-audio) supported; virtual display (--new-display) requires scrcpy 3.0+."
                        : $"scrcpy {ver}: upgrade to scrcpy 2.0+ for --no-audio and 3.0+ for --new-display.")
                : "scrcpy version unparsed: extended flags (--no-audio, --new-display) remain available if supported by your build.");

        var activeSession = _scrcpyService?.GetActiveSession(selected.Serial);
        IsMirroringActive = activeSession is not null;
        ActiveMirroringLabel = activeSession is null
            ? string.Empty
            : (activeSession.IsRecording
                ? $"Mirroring & recording (PID {activeSession.ProcessId})"
                : $"Mirroring active (PID {activeSession.ProcessId})");

        if (_cleanMirrorService is not null)
        {
            IsEmbeddedMirrorActive = _cleanMirrorService.IsActive;
            if (!IsEmbeddedMirrorActive)
            {
                var ff = _cleanMirrorService.GetFfmpegStatus();
                IsFfmpegAvailable = ff.IsAvailable;
                EmbeddedMirrorStatusText = ff.IsAvailable
                    ? $"Embedded clean-room mirroring ready ({ff.SourceDescription})."
                    : "Embedded clean-room mirroring requires LGPL FFmpeg (configure or install to tools/ffmpeg).";
                IsEmbeddedAudioActive = false;
                EmbeddedAudioStatusText = !MirrorAudioOutputToPc
                    ? "Audio: Disabled (--no-audio)"
                    : "Audio: Ready (Android 10+ opt-in)";
            }
            else
            {
                IsEmbeddedAudioActive = _cleanMirrorService.AudioStatus.IsAudioActive;
                EmbeddedAudioStatusText = _cleanMirrorService.AudioStatus.Description;
            }
        }

        // Sync cached root state for selected device cleanly (non-intrusive)
        if (selected.Engine == DeviceEngine.Adb && selected.Status == DeviceStatus.Online && selected.Mode == DeviceMode.System)
        {
            ApplyRootCapabilitiesSnapshot(_rootAccessService?.GetCachedCapabilities(selected.Serial));
        }
        else
        {
            ApplyRootCapabilitiesSnapshot(null);
        }
        NotifyRootCommandsChanged();

        NotifyQuickActionCommands();
        RebootHint = CanReboot
            ? selected.Engine == DeviceEngine.Fastboot
                ? "Fastboot device selected: Reboot to System or Bootloader is available via fastboot -s."
                : "ADB device selected: Reboot operations require explicit confirmation and target only the selected serial via adb -s."
            : $"Maintenance reboot is unavailable while device status is '{selected.Status}'.";

        TelemetryWarnings.Clear();
        if (selected.InfoError is not null)
        {
            TelemetryWarnings.Add(selected.InfoError.Message);
        }

        if (selected.Info is not null)
        {
            foreach (var warning in selected.Info.Warnings)
            {
                TelemetryWarnings.Add(warning);
            }
        }

        OnPropertyChanged(nameof(HasWarnings));
        TotalPropertyCount = _allProperties.Count;
        ApplyPropertyFilter();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPropertiesTruncation))]
    private string _propertiesTruncationHint = string.Empty;

    public bool HasPropertiesTruncation => !string.IsNullOrWhiteSpace(PropertiesTruncationHint);

    private void ApplyPropertyFilter()
    {
        FilteredProperties.Clear();
        if (_allProperties.Count == 0)
        {
            PropertiesTruncationHint = string.Empty;
            return;
        }

        var query = PropertySearchText?.Trim();
        var matching = (string.IsNullOrEmpty(query)
            ? _allProperties
            : _allProperties.Where(p =>
                p.Key.Contains(query, StringComparison.OrdinalIgnoreCase)
                || p.Value.Contains(query, StringComparison.OrdinalIgnoreCase))).ToArray();

        const int maxShown = 400;
        foreach (var prop in matching.Take(maxShown))
        {
            FilteredProperties.Add(prop);
        }

        PropertiesTruncationHint = matching.Length > maxShown
            ? $"Showing first {maxShown} of {matching.Length} properties — search to filter."
            : string.Empty;
    }

    private ScrcpyLaunchOptions BuildScrcpyOptions(string? recordFilePath) => new()
    {
        MaxSize = ScrcpyMaxSize is { } ms and > 0 ? (int)Math.Round(ms) : null,
        MaxFps = ScrcpyMaxFps is { } fps and > 0 ? (int)Math.Round(fps) : null,
        StayAwake = ScrcpyStayAwake,
        TurnScreenOff = ScrcpyTurnScreenOff,
        ReadOnly = ScrcpyReadOnly,
        AlwaysOnTop = ScrcpyAlwaysOnTop,
        DisableAudio = IsScrcpyNoAudioSupported && ScrcpyDisableAudio,
        UseVirtualDisplay = IsScrcpyVirtualDisplaySupported && ScrcpyVirtualDisplay,
        VirtualDisplaySpec = string.IsNullOrWhiteSpace(ScrcpyVirtualDisplaySpec) ? null : ScrcpyVirtualDisplaySpec.Trim(),
        RecordFilePath = recordFilePath,
    };

    private void NotifyQuickActionCommands()
    {
        OnPropertyChanged(nameof(CanExecuteQuickAction));
        OnPropertyChanged(nameof(CanStartMirroring));
        OnPropertyChanged(nameof(CanStopMirroring));
        OnPropertyChanged(nameof(CanStartEmbeddedMirror));
        OnPropertyChanged(nameof(CanSetupEmbeddedMirror));
        OnPropertyChanged(nameof(CanStopEmbeddedMirror));
        OnPropertyChanged(nameof(CanManagePortForwards));
        OnPropertyChanged(nameof(CanSavePortForwardPreset));
        CaptureScreenshotCommand.NotifyCanExecuteChanged();
        CollectBugreportCommand.NotifyCanExecuteChanged();
        StartMirroringCommand.NotifyCanExecuteChanged();
        RecordMirroringCommand.NotifyCanExecuteChanged();
        StopMirroringCommand.NotifyCanExecuteChanged();
        StartEmbeddedMirrorCommand.NotifyCanExecuteChanged();
        SetupEmbeddedMirrorCommand.NotifyCanExecuteChanged();
        StopEmbeddedMirrorCommand.NotifyCanExecuteChanged();
        RequestEmbeddedMirrorPopoutCommand.NotifyCanExecuteChanged();
        RequestEmbeddedMirrorFullScreenCommand.NotifyCanExecuteChanged();
        ToggleEmbeddedAudioMuteCommand.NotifyCanExecuteChanged();
        SendEmbeddedHardwareKeyCommand.NotifyCanExecuteChanged();
        SetEmbeddedDisplayPowerCommand.NotifyCanExecuteChanged();
        SendEmbeddedTextCommand.NotifyCanExecuteChanged();
        SendEmbeddedClipboardCommand.NotifyCanExecuteChanged();
        RefreshDeveloperQuickStateCommand.NotifyCanExecuteChanged();
        SetStayAwakeCommand.NotifyCanExecuteChanged();
        SetAnimationScaleCommand.NotifyCanExecuteChanged();
        SetLayoutBoundsCommand.NotifyCanExecuteChanged();
        ResetDisplayOverridesCommand.NotifyCanExecuteChanged();
        RefreshPortForwardsCommand.NotifyCanExecuteChanged();
        AddPortForwardCommand.NotifyCanExecuteChanged();
        RemovePortForwardCommand.NotifyCanExecuteChanged();
        ApplyPortForwardPresetCommand.NotifyCanExecuteChanged();
        SavePortForwardPresetCommand.NotifyCanExecuteChanged();
        DeletePortForwardPresetCommand.NotifyCanExecuteChanged();
        NotifyRootCommandsChanged();
    }

    private void NotifyRootCommandsChanged()
    {
        OnPropertyChanged(nameof(HasRootModules));
        OnPropertyChanged(nameof(CanProbeRoot));
        OnPropertyChanged(nameof(CanVerifyRoot));
        OnPropertyChanged(nameof(CanRefreshRootModules));
        OnPropertyChanged(nameof(CanManageRootModules));
        OnPropertyChanged(nameof(CanExtractRootPartition));
        OnPropertyChanged(nameof(HasBootPatchStaging));
        OnPropertyChanged(nameof(CanPrepareStockBoot));
        OnPropertyChanged(nameof(CanPushStockBoot));
        OnPropertyChanged(nameof(CanPullPatchedBoot));
        OnPropertyChanged(nameof(CanPackagePatchedForOdin));
        OnPropertyChanged(nameof(CanStagePatchedInFirmware));
        OnPropertyChanged(nameof(StagedStockBootDisplay));
        OnPropertyChanged(nameof(PulledPatchedBootDisplay));
        ProbeRootCommand.NotifyCanExecuteChanged();
        VerifyRootAccessCommand.NotifyCanExecuteChanged();
        RefreshRootModulesCommand.NotifyCanExecuteChanged();
        InstallRootModuleZipCommand.NotifyCanExecuteChanged();
        ExtractRootPartitionCommand.NotifyCanExecuteChanged();
        PrepareStockBootForPatchingCommand.NotifyCanExecuteChanged();
        PushStockBootToPhoneCommand.NotifyCanExecuteChanged();
        PullPatchedBootFromPhoneCommand.NotifyCanExecuteChanged();
        PackagePatchedBootForOdinCommand.NotifyCanExecuteChanged();
        StagePatchedBootInFirmwareCenterCommand.NotifyCanExecuteChanged();
    }

    private void OnRootCapabilitiesChanged(object? sender, RootCapabilities caps)
    {
        if (string.Equals(_deviceRegistry.SelectedDevice?.Serial, caps.DeviceSerial, StringComparison.Ordinal))
        {
            _dispatcher.Post(() => ApplyRootCapabilitiesSnapshot(caps));
        }
    }

    private void ApplyRootCapabilitiesSnapshot(RootCapabilities? caps)
    {
        if (caps is null)
        {
            IsRootSuPresent = false;
            IsRootVerified = false;
            RootProviderBadge = "Unverified";
            RootSelinuxBadge = "Unknown";
            RootStatusSummary = "Click 'Probe Root' (non-intrusive) or 'Verify Root Access' (su -c id).";
            RootModules.Clear();
            OnPropertyChanged(nameof(HasRootModules));
            RefreshBootPatchGuidance();
            NotifyRootCommandsChanged();
            return;
        }

        IsRootSuPresent = caps.IsSuBinaryPresent;
        IsRootVerified = caps.IsRootGranted;
        RootProviderBadge = caps.ProviderBadge;
        RootSelinuxBadge = caps.SelinuxMode ?? "Unknown";
        RootStatusSummary = caps.StatusSummary;
        RefreshBootPatchGuidance();
        NotifyRootCommandsChanged();
    }

    private void RefreshBootPatchGuidance()
    {
        if (_bootPatchStagingService is null)
        {
            return;
        }

        BootPatchGuidanceSummary = _bootPatchStagingService.GetGuidanceForSelectedDevice().FlashGuidanceSummary;
    }

    [RelayCommand(CanExecute = nameof(CanProbeRoot))]
    public async Task ProbeRootAsync()
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (_rootAccessService is null || selected is null) return;

        IsBusyRootAction = true;
        try
        {
            var res = await _rootAccessService.ProbeCapabilitiesAsync(selected.Serial).ConfigureAwait(true);
            if (res.IsSuccess)
            {
                ApplyRootCapabilitiesSnapshot(res.Value);
                _workspace.Notify(res.Value.StatusSummary, res.Value.IsSuBinaryPresent ? NotificationTone.Info : NotificationTone.Warning);
            }
            else
            {
                _workspace.Notify(res.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsBusyRootAction = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanVerifyRoot))]
    public async Task VerifyRootAccessAsync()
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (_rootAccessService is null || selected is null) return;

        IsBusyRootAction = true;
        using var busy = _workspace.BeginBusyOperation(
            Strings.BusyVerifyingRootTitle,
            string.Format(Strings.BusyVerifyingRootDetailFormat, selected.DisplayName));
        try
        {
            var res = await _rootAccessService.VerifyRootAccessAsync(selected.Serial).ConfigureAwait(true);
            if (res.IsSuccess)
            {
                ApplyRootCapabilitiesSnapshot(res.Value);
                _workspace.Notify(res.Value.StatusSummary, res.Value.IsRootGranted ? NotificationTone.Success : NotificationTone.Warning);
                if (res.Value.IsRootGranted)
                {
                    await RefreshRootModulesCoreAsync(selected.Serial).ConfigureAwait(true);
                }
            }
            else if (res.Error.Code != ErrorCode.ConfirmationDeclined)
            {
                _workspace.Notify(res.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsBusyRootAction = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRefreshRootModules))]
    public async Task RefreshRootModulesAsync()
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (_rootAccessService is null || selected is null) return;

        IsBusyRootAction = true;
        try
        {
            await RefreshRootModulesCoreAsync(selected.Serial).ConfigureAwait(true);
        }
        finally
        {
            IsBusyRootAction = false;
        }
    }

    private async Task RefreshRootModulesCoreAsync(string serial)
    {
        if (_rootAccessService is null) return;
        var res = await _rootAccessService.ListModulesAsync(serial).ConfigureAwait(true);
        if (res.IsSuccess)
        {
            RootModules.Clear();
            foreach (var m in res.Value)
            {
                RootModules.Add(m);
            }
            OnPropertyChanged(nameof(HasRootModules));
        }
        else
        {
            _workspace.Notify(res.Error.Message, NotificationTone.Warning);
        }
    }

    [RelayCommand]
    public async Task ToggleRootModuleEnabledAsync(RootModuleInfo? module)
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (_rootAccessService is null || selected is null || module is null || !CanManageRootModules) return;

        IsBusyRootAction = true;
        try
        {
            var res = await _rootAccessService.SetModuleEnabledAsync(selected.Serial, module.Id, !module.IsEnabled, _workspace.IsAdvancedMode).ConfigureAwait(true);
            if (res.IsSuccess)
            {
                _workspace.Notify($"Module '{module.Name}' {(!module.IsEnabled ? "enabled" : "disabled")} (reboot to apply).", NotificationTone.Success);
                await RefreshRootModulesCoreAsync(selected.Serial).ConfigureAwait(true);
            }
            else if (res.Error.Code != ErrorCode.ConfirmationDeclined)
            {
                _workspace.Notify(res.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsBusyRootAction = false;
        }
    }

    [RelayCommand]
    public async Task ToggleRootModuleRemoveAsync(RootModuleInfo? module)
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (_rootAccessService is null || selected is null || module is null || !CanManageRootModules) return;

        IsBusyRootAction = true;
        try
        {
            var res = await _rootAccessService.SetModulePendingRemoveAsync(selected.Serial, module.Id, !module.PendingRemove, _workspace.IsAdvancedMode).ConfigureAwait(true);
            if (res.IsSuccess)
            {
                _workspace.Notify($"Module '{module.Name}' removal marker updated (reboot to apply).", NotificationTone.Success);
                await RefreshRootModulesCoreAsync(selected.Serial).ConfigureAwait(true);
            }
            else if (res.Error.Code != ErrorCode.ConfirmationDeclined)
            {
                _workspace.Notify(res.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsBusyRootAction = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanManageRootModules))]
    public async Task InstallRootModuleZipAsync()
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (_rootAccessService is null || _filePicker is null || selected is null) return;

        var zipPath = await _filePicker.PickFileForUploadAsync("Select Magisk / KernelSU Module (.zip)").ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(zipPath)) return;

        IsBusyRootAction = true;
        using var busy = _workspace.BeginBusyOperation(
            Strings.BusyInstallingRootModuleTitle,
            string.Format(Strings.BusyInstallingRootModuleDetailFormat, Path.GetFileName(zipPath)));
        try
        {
            var res = await _rootAccessService.InstallModuleZipAsync(selected.Serial, zipPath, _workspace.IsAdvancedMode).ConfigureAwait(true);
            if (res.IsSuccess)
            {
                _workspace.Notify(res.Value, NotificationTone.Success);
                await RefreshRootModulesCoreAsync(selected.Serial).ConfigureAwait(true);
            }
            else if (res.Error.Code != ErrorCode.ConfirmationDeclined)
            {
                _workspace.Notify(res.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsBusyRootAction = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanExtractRootPartition))]
    public async Task ExtractRootPartitionAsync()
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (_rootAccessService is null || _filePicker is null || selected is null) return;

        var folder = await _filePicker.PickDestinationFolderAsync($"Save {SelectedRootPartition} Partition Image").ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(folder)) return;

        IsBusyRootAction = true;
        using var busy = _workspace.BeginBusyOperation(
            Strings.BusyExtractingPartitionTitle,
            string.Format(Strings.BusyExtractingPartitionDetailFormat, SelectedRootPartition, selected.DisplayName));
        try
        {
            var res = await _rootAccessService.ExtractPartitionImageAsync(selected.Serial, SelectedRootPartition, folder, _workspace.IsAdvancedMode).ConfigureAwait(true);
            if (res.IsSuccess)
            {
                var dump = res.Value;
                LastRootDumpSummary = $"{dump.PartitionName} ({DisplayFormatters.FormatBytes(dump.SizeBytes)}) -> {dump.LocalOutputPath} • SHA-256: {dump.Sha256[..16]}...";
                if (File.Exists(dump.LocalOutputPath))
                {
                    StagedStockBootImage = await BootImageInspector.InspectBootImageAsync(dump.LocalOutputPath).ConfigureAwait(true);
                }
                _workspace.Notify($"Extracted {dump.PartitionName} image (SHA-256 verified on host).", NotificationTone.Success);
            }
            else if (res.Error.Code != ErrorCode.ConfirmationDeclined)
            {
                _workspace.Notify(res.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsBusyRootAction = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanPrepareStockBoot))]
    public async Task PrepareStockBootForPatchingAsync()
    {
        if (_bootPatchStagingService is null || _filePicker is null) return;

        var sourceFile = await _filePicker.PickFileForUploadAsync("Select stock boot/init_boot .img or Samsung AP_*.tar.md5").ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(sourceFile)) return;

        var workDir = Path.GetDirectoryName(sourceFile);
        if (sourceFile.EndsWith(".tar", StringComparison.OrdinalIgnoreCase) || sourceFile.EndsWith(".tar.md5", StringComparison.OrdinalIgnoreCase))
        {
            var pickedDir = await _filePicker.PickDestinationFolderAsync("Select Staging Folder for Extracted Boot Image").ConfigureAwait(true);
            if (!string.IsNullOrWhiteSpace(pickedDir))
            {
                workDir = pickedDir;
            }
        }

        if (string.IsNullOrWhiteSpace(workDir)) return;

        IsBusyRootAction = true;
        using var busy = _workspace.BeginBusyOperation(
            Strings.BusyStagingBootTitle,
            string.Format(Strings.BusyStagingBootDetailFormat, Path.GetFileName(sourceFile)));
        try
        {
            var res = await _bootPatchStagingService.PrepareStockBootImageAsync(sourceFile, workDir).ConfigureAwait(true);
            if (res.IsSuccess)
            {
                StagedStockBootImage = res.Value;
                RefreshBootPatchGuidance();
                BootPatchStepSummary = $"Step 1 OK: Staged '{res.Value.FileName}' ({res.Value.TargetPartitionName}). Push to phone /sdcard/Download next.";
                _workspace.Notify(BootPatchStepSummary, NotificationTone.Success);
            }
            else
            {
                BootPatchStepSummary = res.Error.Message;
                _workspace.Notify(res.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsBusyRootAction = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanPushStockBoot))]
    public async Task PushStockBootToPhoneAsync()
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (_bootPatchStagingService is null || selected is null || StagedStockBootImage is null) return;

        IsBusyRootAction = true;
        using var busy = _workspace.BeginBusyOperation(
            Strings.BusyPushingBootTitle,
            string.Format(Strings.BusyPushingBootDetailFormat, StagedStockBootImage.FileName));
        try
        {
            var res = await _bootPatchStagingService.PushImageToDeviceDownloadAsync(selected.Serial, StagedStockBootImage.FilePath).ConfigureAwait(true);
            if (res.IsSuccess)
            {
                BootPatchStepSummary = $"Step 2 OK: Pushed to {res.Value}. Open Magisk/KernelSU on phone -> Install -> Select and Patch a File -> pick '{StagedStockBootImage.FileName}'.";
                _workspace.Notify("Stock boot image pushed to /sdcard/Download.", NotificationTone.Success);
            }
            else
            {
                BootPatchStepSummary = res.Error.Message;
                _workspace.Notify(res.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsBusyRootAction = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanPullPatchedBoot))]
    public async Task PullPatchedBootFromPhoneAsync()
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (_bootPatchStagingService is null || _filePicker is null || selected is null) return;

        var destFolder = await _filePicker.PickDestinationFolderAsync("Select Folder to Save Patched Boot Image").ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(destFolder)) return;

        IsBusyRootAction = true;
        using var busy = _workspace.BeginBusyOperation(
            Strings.BusyPullingPatchedBootTitle,
            string.Format(Strings.BusyPullingPatchedBootDetailFormat, selected.DisplayName));
        try
        {
            var res = await _bootPatchStagingService.PullLatestPatchedImageAsync(selected.Serial, destFolder).ConfigureAwait(true);
            if (res.IsSuccess)
            {
                PulledPatchedBootImage = res.Value;
                BootPatchStepSummary = $"Step 3 OK: Pulled '{res.Value.FileName}' ({res.Value.FormatKind}, SHA-256 {res.Value.Sha256[..12]}...). Wrap as Odin .tar.md5 or stage in Firmware Center.";
                _workspace.Notify($"Pulled & verified {res.Value.FileName}.", NotificationTone.Success);
            }
            else
            {
                BootPatchStepSummary = res.Error.Message;
                _workspace.Notify(res.Error.Message, NotificationTone.Warning);
            }
        }
        finally
        {
            IsBusyRootAction = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanPackagePatchedForOdin))]
    public async Task PackagePatchedBootForOdinAsync()
    {
        if (_bootPatchStagingService is null || PulledPatchedBootImage is null) return;

        var outDir = Path.GetDirectoryName(PulledPatchedBootImage.FilePath);
        if (string.IsNullOrWhiteSpace(outDir)) return;

        IsBusyRootAction = true;
        try
        {
            var res = await _bootPatchStagingService.PackageForSamsungOdinTarAsync(PulledPatchedBootImage.FilePath, outDir).ConfigureAwait(true);
            if (res.IsSuccess)
            {
                PackagedPatchedOdinTar = res.Value;
                BootPatchStepSummary = $"Odin Package Ready: {Path.GetFileName(res.Value.OutputTarPath)} ({DisplayFormatters.FormatBytes(res.Value.TarSizeBytes)}, MD5 {res.Value.Md5Hex[..12]}...). Load in Firmware Center -> Samsung Odin AP slot.";
                _workspace.Notify("Created AP_PATCHED .tar.md5 for Odin/Heimdall.", NotificationTone.Success);
            }
            else
            {
                _workspace.Notify(res.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsBusyRootAction = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanStagePatchedInFirmware))]
    public async Task StagePatchedBootInFirmwareCenterAsync()
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (_bootPatchStagingService is null || PulledPatchedBootImage is null) return;

        IsBusyRootAction = true;
        try
        {
            var res = await _bootPatchStagingService.StageImageInFirmwareLibraryAsync(
                PulledPatchedBootImage.FilePath,
                selected?.Info?.Manufacturer,
                selected?.Info?.Model ?? selected?.ListingModel).ConfigureAwait(true);
            if (res.IsSuccess)
            {
                BootPatchStepSummary = $"Staged '{res.Value.Model}' ({Path.GetFileName(res.Value.ArchivePath)}) in Firmware Center library. Run 11-point validation before flashing.";
                _workspace.Notify("Patched image imported into Firmware Center library.", NotificationTone.Success);
            }
            else
            {
                _workspace.Notify(res.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsBusyRootAction = false;
        }
    }

    private static string SanitizeFileToken(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return "device";
        }

        var chars = input.Trim().Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray();
        return chars.Length > 0 ? new string(chars) : "device";
    }
}

public sealed class UndoRecordItemViewModel
{
    public UndoRecordItemViewModel(UndoRecord record, bool maskSerial, IRelayCommand<UndoRecordItemViewModel?> rollbackCommand)
    {
        Id = record.Id;
        Target = record.Target;
        PreviousState = record.PreviousState;
        AppliedState = record.AppliedState;
        IsRolledBack = record.IsRolledBack;
        CanRollback = !record.IsRolledBack;
        SerialDisplay = maskSerial ? SerialMasker.Mask(record.DeviceSerial) : record.DeviceSerial;
        Summary = $"{record.ActionKind}: {record.Target} ({record.PreviousState} -> {record.AppliedState})";
        TimestampDisplay = record.RolledBackAt is { } rb
            ? $"Rolled back {rb.ToLocalTime():HH:mm:ss}"
            : record.RecordedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        RollbackCommand = rollbackCommand;
    }

    public Guid Id { get; }

    public string Target { get; }

    public string PreviousState { get; }

    public string AppliedState { get; }

    public bool IsRolledBack { get; }

    public bool CanRollback { get; }

    public string SerialDisplay { get; }

    public string Summary { get; }

    public string TimestampDisplay { get; }

    public IRelayCommand<UndoRecordItemViewModel?> RollbackCommand { get; }
}

public sealed class PortForwardItemViewModel(
    AdbPortForwardRule rule,
    IRelayCommand<PortForwardItemViewModel?> removeCommand)
{
    public AdbPortForwardRule Rule { get; } = rule;

    public string DirectionLabel => Rule.DirectionLabel;

    public string MappingSummary => Rule.MappingSummary;

    public bool CanRemove => Rule.CanRemoveByPort;

    public IRelayCommand<PortForwardItemViewModel?> RemoveCommand { get; } = removeCommand;
}

public sealed class PortForwardPresetItemViewModel(
    SavedPortForwardPreset preset,
    bool isBuiltIn,
    IAsyncRelayCommand<PortForwardPresetItemViewModel?> applyCommand,
    IAsyncRelayCommand<PortForwardPresetItemViewModel?> deleteCommand)
{
    public SavedPortForwardPreset Preset { get; } = preset;

    public bool IsBuiltIn { get; } = isBuiltIn;

    public bool IsSavedCustom => !IsBuiltIn;

    public string DisplayLabel => Preset.DisplayLabel;

    public IAsyncRelayCommand<PortForwardPresetItemViewModel?> ApplyCommand { get; } = applyCommand;

    public IAsyncRelayCommand<PortForwardPresetItemViewModel?> DeleteCommand { get; } = deleteCommand;
}
