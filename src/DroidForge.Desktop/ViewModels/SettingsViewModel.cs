using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Desktop.Localization;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;
using DroidForge.Infrastructure.Storage;
using DroidForge.Platform.Abstractions;

namespace DroidForge.Desktop.ViewModels;

public sealed record UiLanguageOption(string Code, string DisplayName)
{
    public override string ToString() => DisplayName;
}

public sealed partial class SettingsViewModel : ViewModelBase, IDisposable
{
    private readonly ISettingsService _settingsService;
    private readonly IDeviceMaintenanceService _maintenanceService;
    private readonly IPlatformService _platformService;
    private readonly IWorkspaceContext _workspace;
    private readonly IRuntimeStoragePaths? _runtimeStoragePaths;
    private readonly IUiDispatcher? _dispatcher;
    private readonly IFfmpegToolManager? _ffmpegToolManager;
    private readonly ILocalApkInspector? _localApkInspector;
    private readonly IHostFilePicker? _filePicker;
    private readonly ICompanionApkLocator? _companionApkLocator;
    private readonly IEmbeddedMirrorSetupService? _embeddedMirrorSetupService;
    private readonly IDeviceRegistry? _deviceRegistry;
    private readonly ILogLevelController? _logLevelController;
    private readonly IWorkstationPresetService? _presetService;
    private readonly IConfirmationService? _confirmationService;

    [ObservableProperty]
    private string _adbPathOverride = string.Empty;

    [ObservableProperty]
    private string _fastbootPathOverride = string.Empty;

    [ObservableProperty]
    private string _scrcpyPathOverride = string.Empty;

    [ObservableProperty]
    private string _heimdallPathOverride = string.Empty;

    [ObservableProperty]
    private bool _autoRefreshEnabled = true;

    [ObservableProperty]
    private decimal? _autoRefreshIntervalSeconds = 5;

    [ObservableProperty]
    private decimal? _commandTimeoutSeconds = 20;

    [ObservableProperty]
    private bool _maskSerialNumbers = true;

    [ObservableProperty]
    private bool _startInAdvancedMode;

    [ObservableProperty]
    private bool _verboseDiagnosticsLogging;

    [ObservableProperty]
    private AppThemeMode _themeMode = AppThemeMode.Dark;

    [ObservableProperty]
    private IReadOnlyList<AppThemeMode> _themeModes = Enum.GetValues<AppThemeMode>();

    public ObservableCollection<UiLanguageOption> AvailableUiLanguages { get; } =
    [
        new(string.Empty, Strings.SettingsLanguageSystemDefault),
        new("en", "English (en)"),
        new("es", "Español (es)"),
        new("fr", "Français (fr)"),
        new("de", "Deutsch (de)"),
        new("ar", "العربية (ar)"),
    ];

    [ObservableProperty]
    private UiLanguageOption? _selectedUiLanguage;

    [ObservableProperty]
    private decimal? _logRetentionDays = 14;

    [ObservableProperty]
    private decimal? _historyRetentionDays = 90;

    [ObservableProperty]
    private string _companionDisplayName = string.Empty;

    [ObservableProperty]
    private string _companionPackageName = string.Empty;

    [ObservableProperty]
    private string _companionExpectedSha256 = string.Empty;

    [ObservableProperty]
    private string _companionMinVersionCodeText = string.Empty;

    [ObservableProperty]
    private bool _companionAllowBaseApkPullFallback;

    [ObservableProperty]
    private string? _validationError;

    [ObservableProperty]
    private bool _hasValidationError;

    [ObservableProperty]
    private string _dataDirectoryPath = string.Empty;

    [ObservableProperty]
    private string _databaseFilePath = string.Empty;

    [ObservableProperty]
    private string _settingsFilePath = string.Empty;

    [ObservableProperty]
    private string _logsDirectoryPath = string.Empty;

    [ObservableProperty]
    private bool _usingLegacyStorageFallback;

    [ObservableProperty]
    private bool _isFfmpegInstalled;

    [ObservableProperty]
    private string _ffmpegStatusText = Strings.SettingsFfmpegNotChecked;

    [ObservableProperty]
    private string _ffmpegInstallDirectory = string.Empty;

    [ObservableProperty]
    private string _ffmpegReleaseVersion = "7.1-lgpl";

    [ObservableProperty]
    private string _ffmpegDownloadUrl = string.Empty;

    [ObservableProperty]
    private string _ffmpegSha256Hex = string.Empty;

    [ObservableProperty]
    private bool _ffmpegLgplAccepted;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanInstallFfmpeg))]
    private bool _isInstallingFfmpeg;

    [ObservableProperty]
    private string _ffmpegInstallProgressText = string.Empty;

    [ObservableProperty]
    private string _presetNameInput = "DroidForge Workstation Preset";

    [ObservableProperty]
    private bool _presetIncludeStayAwake;

    [ObservableProperty]
    private bool _presetStayAwakeValue = true;

    [ObservableProperty]
    private bool _presetIncludeLayoutBounds;

    [ObservableProperty]
    private bool _presetLayoutBoundsValue;

    [ObservableProperty]
    private bool _presetIncludeAnimationScale;

    [ObservableProperty]
    private DeveloperAnimationScale _presetAnimationScaleValue = DeveloperAnimationScale.Half;

    public IReadOnlyList<DeveloperAnimationScale> AnimationScaleOptions { get; } = Enum.GetValues<DeveloperAnimationScale>();

    [ObservableProperty]
    private string _presetStatusText = "Export or import allowlisted workstation preferences and optional non-destructive device onboarding toggles.";

    public bool CanManageWorkstationPresets => _presetService is not null && _filePicker is not null;

    public bool CanInstallFfmpeg => _ffmpegToolManager is not null && !IsInstallingFfmpeg;

    public bool CanPinCompanionFromApk => _localApkInspector is not null && _filePicker is not null;

    public bool CanAutoPinCompanion => _companionApkLocator is not null || _embeddedMirrorSetupService is not null;

    public SettingsViewModel(
        ISettingsService settingsService,
        IDeviceMaintenanceService maintenanceService,
        IPlatformService platformService,
        IWorkspaceContext workspace,
        IRuntimeStoragePaths? runtimeStoragePaths = null,
        IUiDispatcher? dispatcher = null,
        IFfmpegToolManager? ffmpegToolManager = null,
        ILocalApkInspector? localApkInspector = null,
        IHostFilePicker? filePicker = null,
        ICompanionApkLocator? companionApkLocator = null,
        IEmbeddedMirrorSetupService? embeddedMirrorSetupService = null,
        IDeviceRegistry? deviceRegistry = null,
        ILogLevelController? logLevelController = null,
        IWorkstationPresetService? presetService = null,
        IConfirmationService? confirmationService = null)
    {
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _maintenanceService = maintenanceService ?? throw new ArgumentNullException(nameof(maintenanceService));
        _platformService = platformService ?? throw new ArgumentNullException(nameof(platformService));
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _runtimeStoragePaths = runtimeStoragePaths;
        _dispatcher = dispatcher;
        _ffmpegToolManager = ffmpegToolManager;
        _localApkInspector = localApkInspector;
        _filePicker = filePicker;
        _companionApkLocator = companionApkLocator;
        _embeddedMirrorSetupService = embeddedMirrorSetupService;
        _deviceRegistry = deviceRegistry;
        _logLevelController = logLevelController;
        _presetService = presetService;
        _confirmationService = confirmationService;

        RefreshStoragePaths();
        RefreshFfmpegStatus();
        if (_runtimeStoragePaths is not null)
        {
            _runtimeStoragePaths.PathsChanged += OnRuntimePathsChanged;
        }

        LocalizationService.Instance.LanguageChanged += OnLocalizationChanged;
        _settingsService.SettingsChanged += OnExternalSettingsChanged;
        LoadFromCurrent(_settingsService.Current);
    }

    private bool _isSavingSettings;
    private bool _disposed;

    public void Dispose()
    {
        _disposed = true;
        _settingsService.SettingsChanged -= OnExternalSettingsChanged;
        LocalizationService.Instance.LanguageChanged -= OnLocalizationChanged;
        if (_runtimeStoragePaths is not null)
        {
            _runtimeStoragePaths.PathsChanged -= OnRuntimePathsChanged;
        }
    }

    private void OnExternalSettingsChanged(object? sender, AppSettings updated)
    {
        if (_disposed || _isSavingSettings)
        {
            return;
        }

        if (_dispatcher is not null && !_dispatcher.CheckAccess())
        {
            _dispatcher.Post(() => ApplyExternalCompanionSettings(updated));
            return;
        }

        ApplyExternalCompanionSettings(updated);
    }

    private void ApplyExternalCompanionSettings(AppSettings updated)
    {
        if (_disposed || _isSavingSettings)
        {
            return;
        }

        LoadFromCurrent(updated);
    }

    private void OnLocalizationChanged(object? sender, EventArgs e)
    {
        if (_dispatcher is not null && !_dispatcher.CheckAccess())
        {
            _dispatcher.Post(RefreshLocalization);
            return;
        }

        RefreshLocalization();
    }

    private void RefreshLocalization()
    {
        var selectedCode = SelectedUiLanguage?.Code;
        var systemDefaultLabel = Strings.SettingsLanguageSystemDefault;
        if (!string.Equals(AvailableUiLanguages[0].DisplayName, systemDefaultLabel, StringComparison.Ordinal))
        {
            AvailableUiLanguages[0] = new UiLanguageOption(string.Empty, systemDefaultLabel);
        }

        if (selectedCode is not null)
        {
            SelectedUiLanguage = AvailableUiLanguages.FirstOrDefault(l =>
                string.Equals(l.Code, selectedCode, StringComparison.OrdinalIgnoreCase))
                ?? AvailableUiLanguages[0];
        }

        OnPropertyChanged(nameof(ProductTagline));
        var currentTheme = ThemeMode;
        ThemeModes = Enum.GetValues<AppThemeMode>();
        OnPropertyChanged(nameof(ThemeMode));
        ThemeMode = currentTheme;
        if (_ffmpegToolManager is null)
        {
            FfmpegStatusText = Strings.SettingsFfmpegUnavailable;
        }
    }

    private void OnRuntimePathsChanged(object? sender, EventArgs e)
    {
        if (_dispatcher is not null && !_dispatcher.CheckAccess())
        {
            _dispatcher.Post(RefreshStoragePaths);
            return;
        }

        RefreshStoragePaths();
    }

    private void RefreshStoragePaths()
    {
        DataDirectoryPath = _runtimeStoragePaths?.EffectiveDataDirectory ?? _platformService.ApplicationDataDirectory;
        DatabaseFilePath = _runtimeStoragePaths?.EffectiveDatabasePath ?? _platformService.DatabasePath;
        SettingsFilePath = _runtimeStoragePaths?.EffectiveSettingsPath ?? _platformService.SettingsPath;
        LogsDirectoryPath = _runtimeStoragePaths?.EffectiveLogDirectory ?? _platformService.LogDirectory;
        UsingLegacyStorageFallback = _runtimeStoragePaths?.UsingLegacyFallback ?? false;
    }

    public string ProductVersion => $"DroidForge {MainWindowViewModel.ResolveAppVersion()}";

    public string ProductTagline => Strings.AppTagline;

    public string ProductDescription =>
        "DroidForge is a cross-platform Android device management, diagnostics, maintenance, and engineering workstation.";

    public string ProvisionalAppId => "io.droidforge.workstation.provisional (provisional)";

    [RelayCommand]
    private async Task SaveSettingsAsync()
    {
        CompanionHelperProfile? companionProfile = null;
        if (!string.IsNullOrWhiteSpace(CompanionPackageName))
        {
            long? parsedMinVer = null;
            if (!string.IsNullOrWhiteSpace(CompanionMinVersionCodeText))
            {
                if (!long.TryParse(CompanionMinVersionCodeText.Trim(), out var v) || v < 0)
                {
                    ValidationError = "Companion minimum versionCode must be a non-negative integer.";
                    HasValidationError = true;
                    _workspace.Notify(ValidationError, NotificationTone.Error);
                    return;
                }

                parsedMinVer = v;
            }

            companionProfile = new CompanionHelperProfile
            {
                DisplayName = CompanionDisplayName.Trim(),
                PackageName = CompanionPackageName.Trim(),
                ExpectedSignerSha256 = string.IsNullOrWhiteSpace(CompanionExpectedSha256) ? null : CompanionExpectedSha256.Trim(),
                MinVersionCode = parsedMinVer,
                AllowBaseApkPullFallback = CompanionAllowBaseApkPullFallback,
            };
        }

        var previous = _settingsService.Current;
        var candidate = new AppSettings
        {
            AdbPathOverride = string.IsNullOrWhiteSpace(AdbPathOverride) ? null : AdbPathOverride.Trim(),
            FastbootPathOverride = string.IsNullOrWhiteSpace(FastbootPathOverride) ? null : FastbootPathOverride.Trim(),
            ScrcpyPathOverride = string.IsNullOrWhiteSpace(ScrcpyPathOverride) ? null : ScrcpyPathOverride.Trim(),
            HeimdallPathOverride = string.IsNullOrWhiteSpace(HeimdallPathOverride) ? null : HeimdallPathOverride.Trim(),
            AutoRefreshEnabled = AutoRefreshEnabled,
            AutoRefreshIntervalSeconds = (int)Math.Round(AutoRefreshIntervalSeconds ?? 5),
            CommandTimeoutSeconds = (int)Math.Round(CommandTimeoutSeconds ?? 20),
            MaskSerialNumbers = MaskSerialNumbers,
            StartInAdvancedMode = StartInAdvancedMode,
            VerboseDiagnosticsLogging = VerboseDiagnosticsLogging,
            ThemeMode = ThemeMode,
            UiLanguageCode = SelectedUiLanguage?.Code ?? string.Empty,
            LogRetentionDays = (int)Math.Round(LogRetentionDays ?? 14),
            HistoryRetentionDays = (int)Math.Round(HistoryRetentionDays ?? 90),
            CompanionProfile = companionProfile,
        };

        _isSavingSettings = true;
        Result result;
        try
        {
            result = await _settingsService.UpdateAsync(candidate).ConfigureAwait(true);
        }
        finally
        {
            _isSavingSettings = false;
        }
        if (!result.IsSuccess)
        {
            ValidationError = result.Error.Message;
            HasValidationError = true;
            _workspace.Notify(result.Error.Message, NotificationTone.Error);
            return;
        }

        ValidationError = null;
        HasValidationError = false;
        _workspace.MaskSerialNumbers = _settingsService.Current.MaskSerialNumbers;
        _workspace.ThemeMode = _settingsService.Current.ThemeMode;
        _workspace.UiLanguageCode = _settingsService.Current.UiLanguageCode;
        _logLevelController?.SetVerbose(_settingsService.Current.VerboseDiagnosticsLogging);
        Strings.ApplyLanguage(_settingsService.Current.UiLanguageCode);
        LoadFromCurrent(_settingsService.Current);

        var pathsChanged = !string.Equals(previous.AdbPathOverride, _settingsService.Current.AdbPathOverride, StringComparison.Ordinal)
            || !string.Equals(previous.FastbootPathOverride, _settingsService.Current.FastbootPathOverride, StringComparison.Ordinal)
            || !string.Equals(previous.ScrcpyPathOverride, _settingsService.Current.ScrcpyPathOverride, StringComparison.Ordinal)
            || !string.Equals(previous.HeimdallPathOverride, _settingsService.Current.HeimdallPathOverride, StringComparison.Ordinal);

        if (pathsChanged)
        {
            await _maintenanceService.RedetectToolsAsync().ConfigureAwait(true);
        }

        _workspace.Notify(Strings.SettingsSavedNotification, NotificationTone.Success);
    }

    [RelayCommand]
    private void ResetDefaults()
    {
        LoadFromCurrent(new AppSettings());
        ValidationError = null;
        HasValidationError = false;
    }

    [RelayCommand]
    private void ClearAdbOverride() => AdbPathOverride = string.Empty;

    [RelayCommand]
    private void ClearFastbootOverride() => FastbootPathOverride = string.Empty;

    [RelayCommand]
    private void ClearScrcpyOverride() => ScrcpyPathOverride = string.Empty;

    [RelayCommand]
    private void ClearHeimdallOverride() => HeimdallPathOverride = string.Empty;

    [RelayCommand]
    private void ClearCompanionProfile()
    {
        CompanionDisplayName = string.Empty;
        CompanionPackageName = string.Empty;
        CompanionExpectedSha256 = string.Empty;
        CompanionMinVersionCodeText = string.Empty;
        CompanionAllowBaseApkPullFallback = false;
    }

    [RelayCommand]
    private void UseDroidForgeCompanionPreset()
    {
        CompanionDisplayName = "DroidForge Companion";
        CompanionPackageName = Core.Protocols.CompanionProtocolConstants.DefaultCompanionPackageId;
        CompanionAllowBaseApkPullFallback = true;
        _workspace.Notify(
            "Filled DroidForge Companion package ID. Inspect MainActivity or select your APK to pin its SHA-256 signer fingerprint.",
            NotificationTone.Info);
    }

    [RelayCommand(CanExecute = nameof(CanAutoPinCompanion))]
    private async Task AutoPinCompanionAsync()
    {
        var candidate = _companionApkLocator?.DiscoverLocalApks().FirstOrDefault();
        if (candidate is not null && _localApkInspector is not null)
        {
            await PinCompanionFromApkPathAsync(candidate.FilePath).ConfigureAwait(true);
            return;
        }

        var target = _deviceRegistry?.SelectedDevice
            ?? _deviceRegistry?.Devices.FirstOrDefault(d =>
                d.Engine == DeviceEngine.Adb && d.Status == DeviceStatus.Online && d.Mode == DeviceMode.System);
        if (target is { Engine: DeviceEngine.Adb, Status: DeviceStatus.Online, Mode: DeviceMode.System }
            && _embeddedMirrorSetupService is not null)
        {
            using var busy = _workspace.BeginBusyOperation(
                Strings.BusyPinningCompanionTitle,
                Strings.BusyPinningCompanionGenericDetail);
            var pinRes = await _embeddedMirrorSetupService.PinInstalledCompanionAsync(target.Serial).ConfigureAwait(true);
            if (pinRes.IsSuccess)
            {
                LoadFromCurrent(_settingsService.Current);
                ValidationError = null;
                HasValidationError = false;
                _workspace.Notify("Auto-pinned installed companion signer from connected device.", NotificationTone.Success);
                return;
            }

            _workspace.Notify(pinRes.Error.Message, NotificationTone.Warning);
            return;
        }

        _workspace.Notify(
            "No local DroidForge Companion APK or connected device with installed companion found. Use 'Pin From APK' to select an APK manually.",
            NotificationTone.Info);
    }

    [RelayCommand(CanExecute = nameof(CanPinCompanionFromApk))]
    private async Task PinCompanionFromApkAsync()
    {
        if (_filePicker is null)
        {
            return;
        }

        var path = await _filePicker.PickFileForUploadAsync("Select Companion APK to Pin Signer").ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(path))
        {
            await PinCompanionFromApkPathAsync(path).ConfigureAwait(true);
        }
    }

    public async Task PinCompanionFromApkPathAsync(string apkPath)
    {
        if (_localApkInspector is null)
        {
            return;
        }

        var inspectRes = await _localApkInspector.InspectAsync([apkPath]).ConfigureAwait(true);
        if (!inspectRes.IsSuccess)
        {
            ValidationError = inspectRes.Error.Message;
            HasValidationError = true;
            _workspace.Notify(inspectRes.Error.Message, NotificationTone.Error);
            return;
        }

        var info = inspectRes.Value;
        CompanionDisplayName = string.IsNullOrWhiteSpace(info.DisplayTitle) ? "DroidForge Companion" : info.DisplayTitle;
        if (!string.IsNullOrWhiteSpace(info.PackageName))
        {
            CompanionPackageName = info.PackageName;
        }

        CompanionExpectedSha256 = info.Signing?.Sha256Fingerprint ?? string.Empty;
        CompanionMinVersionCodeText = info.VersionCode?.ToString() ?? string.Empty;
        CompanionAllowBaseApkPullFallback = true;
        ValidationError = null;
        HasValidationError = false;
        _workspace.Notify(
            $"Loaded '{CompanionPackageName}' signer metadata from APK. Click 'Save & Apply Settings' to persist.",
            NotificationTone.Success);
    }

    [RelayCommand]
    private void RefreshFfmpegStatus()
    {
        if (_ffmpegToolManager is null)
        {
            IsFfmpegInstalled = false;
            FfmpegStatusText = Strings.SettingsFfmpegUnavailable;
            FfmpegInstallDirectory = string.Empty;
            return;
        }

        var status = _ffmpegToolManager.DetectInstalled();
        IsFfmpegInstalled = status.IsAvailable;
        FfmpegInstallDirectory = _ffmpegToolManager.InstallDirectory;
        FfmpegStatusText = status.IsAvailable && !string.IsNullOrWhiteSpace(status.ExecutablePath)
            ? $"{status.SourceDescription}: {status.ExecutablePath}"
            : status.SourceDescription;
    }

    [RelayCommand(CanExecute = nameof(CanInstallFfmpeg))]
    private async Task InstallFfmpegAsync()
    {
        if (_ffmpegToolManager is null)
        {
            return;
        }

        IsInstallingFfmpeg = true;
        FfmpegInstallProgressText = "Starting verified LGPL-2.1 FFmpeg download...";
        try
        {
            using var busy = _workspace.BeginBusyOperation(
                Strings.BusyDownloadingFfmpegTitle,
                Strings.BusyDownloadingFfmpegDetail,
                0);
            var progress = new Progress<string>(msg =>
            {
                double? pct = WorkspaceContext.TryExtractProgressPercent(msg, out var parsed) ? parsed : null;
                busy.ReportProgress(msg, pct);
                if (_dispatcher is not null && !_dispatcher.CheckAccess())
                {
                    _dispatcher.Post(() => FfmpegInstallProgressText = msg);
                }
                else
                {
                    FfmpegInstallProgressText = msg;
                }
            });

            var descriptor = new FfmpegReleaseDescriptor(
                Version: string.IsNullOrWhiteSpace(FfmpegReleaseVersion) ? "custom" : FfmpegReleaseVersion.Trim(),
                DownloadUrl: FfmpegDownloadUrl.Trim(),
                Sha256Hex: FfmpegSha256Hex.Trim(),
                LicenseSummary: "LGPL-2.1");

            var res = await _ffmpegToolManager.DownloadAndInstallAsync(
                FfmpegLgplAccepted,
                descriptor,
                progress).ConfigureAwait(true);

            if (res.IsSuccess)
            {
                ValidationError = null;
                HasValidationError = false;
                FfmpegInstallProgressText = $"Installed verified FFmpeg at: {res.Value.ExecutablePath}";
                RefreshFfmpegStatus();
                _workspace.Notify("Verified LGPL-2.1 FFmpeg installed cleanly.", NotificationTone.Success);
            }
            else
            {
                ValidationError = res.Error.Message;
                HasValidationError = true;
                FfmpegInstallProgressText = res.Error.Message;
                _workspace.Notify(res.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsInstallingFfmpeg = false;
        }
    }

    private void LoadFromCurrent(AppSettings settings)
    {
        AdbPathOverride = settings.AdbPathOverride ?? string.Empty;
        FastbootPathOverride = settings.FastbootPathOverride ?? string.Empty;
        ScrcpyPathOverride = settings.ScrcpyPathOverride ?? string.Empty;
        HeimdallPathOverride = settings.HeimdallPathOverride ?? string.Empty;
        AutoRefreshEnabled = settings.AutoRefreshEnabled;
        AutoRefreshIntervalSeconds = settings.AutoRefreshIntervalSeconds;
        CommandTimeoutSeconds = settings.CommandTimeoutSeconds;
        MaskSerialNumbers = settings.MaskSerialNumbers;
        StartInAdvancedMode = settings.StartInAdvancedMode;
        VerboseDiagnosticsLogging = settings.VerboseDiagnosticsLogging;
        ThemeMode = settings.ThemeMode;
        SelectedUiLanguage = AvailableUiLanguages.FirstOrDefault(l =>
            string.Equals(l.Code, settings.UiLanguageCode, StringComparison.OrdinalIgnoreCase))
            ?? AvailableUiLanguages[0];
        LogRetentionDays = settings.LogRetentionDays;
        HistoryRetentionDays = settings.HistoryRetentionDays;
        CompanionDisplayName = settings.CompanionProfile?.DisplayName ?? string.Empty;
        CompanionPackageName = settings.CompanionProfile?.PackageName ?? string.Empty;
        CompanionExpectedSha256 = settings.CompanionProfile?.ExpectedSignerSha256 ?? string.Empty;
        CompanionMinVersionCodeText = settings.CompanionProfile?.MinVersionCode?.ToString() ?? string.Empty;
        CompanionAllowBaseApkPullFallback = settings.CompanionProfile?.AllowBaseApkPullFallback ?? false;
    }

    [RelayCommand(CanExecute = nameof(CanManageWorkstationPresets))]
    private async Task ExportWorkstationPresetAsync()
    {
        if (_presetService is null || _filePicker is null)
        {
            return;
        }

        var suggested = $"droidforge_preset_{DateTime.Now:yyyyMMdd}.json";
        var path = await _filePicker.PickSaveFileAsync("Export Allowlisted Workstation Preset", suggested, "json", "JSON Preset (*.json)").ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        await ExportWorkstationPresetToFileAsync(path).ConfigureAwait(true);
    }

    public async Task<Result<string>> ExportWorkstationPresetToFileAsync(string path)
    {
        if (_presetService is null)
        {
            return Result<string>.Failure(ErrorCode.CommandFailed, "Preset service is unavailable.");
        }

        DeviceOnboardingRecipe? recipe = PresetIncludeStayAwake || PresetIncludeLayoutBounds || PresetIncludeAnimationScale
            ? new DeviceOnboardingRecipe(
                StayAwakeOnUsb: PresetIncludeStayAwake ? PresetStayAwakeValue : null,
                AnimationScale: PresetIncludeAnimationScale ? PresetAnimationScaleValue : null,
                ShowLayoutBounds: PresetIncludeLayoutBounds ? PresetLayoutBoundsValue : null)
            : null;

        var doc = _presetService.CreateFromCurrentSettings(PresetNameInput, onboardingRecipe: recipe);
        var res = await _presetService.ExportToFileAsync(path, doc).ConfigureAwait(true);
        if (res.IsSuccess)
        {
            PresetStatusText = $"Exported allowlisted preset '{doc.Name}' to {res.Value}.";
            _workspace.Notify(PresetStatusText, NotificationTone.Success);
        }
        else
        {
            PresetStatusText = res.Error.Message;
            _workspace.Notify(res.Error.Message, NotificationTone.Error);
        }

        return res;
    }

    [RelayCommand(CanExecute = nameof(CanManageWorkstationPresets))]
    private async Task ImportWorkstationPresetAsync()
    {
        if (_presetService is null || _filePicker is null)
        {
            return;
        }

        var path = await _filePicker.PickFileForUploadAsync("Import Allowlisted Workstation Preset (.json)").ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        await ImportWorkstationPresetFromFileAsync(path, applyOnboardingToSelectedDevice: true).ConfigureAwait(true);
    }

    public async Task<Result<WorkstationPresetApplyResult>> ImportWorkstationPresetFromFileAsync(
        string path,
        bool applyOnboardingToSelectedDevice = true)
    {
        if (_presetService is null)
        {
            return Result<WorkstationPresetApplyResult>.Failure(ErrorCode.CommandFailed, "Preset service is unavailable.");
        }

        var importRes = await _presetService.ImportFromFileAsync(path).ConfigureAwait(true);
        if (!importRes.IsSuccess)
        {
            ValidationError = importRes.Error.Message;
            HasValidationError = true;
            PresetStatusText = importRes.Error.Message;
            _workspace.Notify(importRes.Error.Message, NotificationTone.Error);
            return Result<WorkstationPresetApplyResult>.Failure(importRes.Error);
        }

        var doc = importRes.Value;
        var selectedOnline = _deviceRegistry?.SelectedDevice is { Engine: DeviceEngine.Adb, Status: DeviceStatus.Online, Mode: DeviceMode.System } d
            ? d
            : null;
        var targetSerial = applyOnboardingToSelectedDevice && doc.DeviceOnboarding is not null
            ? selectedOnline?.Serial
            : null;

        if (_confirmationService is not null)
        {
            var confirmed = await _confirmationService.ConfirmAsync(new ConfirmationRequest
            {
                Title = "Apply Allowlisted Workstation Preset?",
                Message = $"Apply validated preset '{doc.Name}'? Host tool binary overrides and pinned Companion keys are preserved.",
                Risk = RiskLevel.Low,
                DataLossPossible = false,
                ConfirmButtonText = "Apply Preset",
                Details =
                [
                    $"Settings Included: {(doc.Settings is not null ? "Yes" : "No")}",
                    $"Device Onboarding Target: {(targetSerial is not null ? $"{selectedOnline!.DisplayName}" : "Skipped / Not connected")}",
                ],
            }).ConfigureAwait(true);

            if (!confirmed)
            {
                return Result<WorkstationPresetApplyResult>.Failure(ErrorCode.ConfirmationDeclined, "Preset import cancelled.");
            }
        }

        var applyRes = await _presetService.ApplyAsync(doc, applySettings: doc.Settings is not null, targetDeviceSerial: targetSerial).ConfigureAwait(true);
        if (applyRes.IsSuccess)
        {
            LoadFromCurrent(_settingsService.Current);
            ValidationError = null;
            HasValidationError = false;
            PresetStatusText = applyRes.Value.Summary;
            _workspace.Notify(applyRes.Value.Summary, NotificationTone.Success);
        }
        else
        {
            PresetStatusText = applyRes.Error.Message;
            _workspace.Notify(applyRes.Error.Message, NotificationTone.Error);
        }

        return applyRes;
    }
}
