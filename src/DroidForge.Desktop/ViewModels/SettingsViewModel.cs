using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;
using DroidForge.Infrastructure.Storage;
using DroidForge.Platform.Abstractions;

namespace DroidForge.Desktop.ViewModels;

public sealed partial class SettingsViewModel : ViewModelBase, IDisposable
{
    private readonly ISettingsService _settingsService;
    private readonly IDeviceMaintenanceService _maintenanceService;
    private readonly IPlatformService _platformService;
    private readonly IWorkspaceContext _workspace;
    private readonly IRuntimeStoragePaths? _runtimeStoragePaths;
    private readonly IUiDispatcher? _dispatcher;

    [ObservableProperty]
    private string _adbPathOverride = string.Empty;

    [ObservableProperty]
    private string _fastbootPathOverride = string.Empty;

    [ObservableProperty]
    private string _scrcpyPathOverride = string.Empty;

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
    private AppThemeMode _themeMode = AppThemeMode.Dark;

    public IReadOnlyList<AppThemeMode> ThemeModes { get; } = Enum.GetValues<AppThemeMode>();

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

    public SettingsViewModel(
        ISettingsService settingsService,
        IDeviceMaintenanceService maintenanceService,
        IPlatformService platformService,
        IWorkspaceContext workspace,
        IRuntimeStoragePaths? runtimeStoragePaths = null,
        IUiDispatcher? dispatcher = null)
    {
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _maintenanceService = maintenanceService ?? throw new ArgumentNullException(nameof(maintenanceService));
        _platformService = platformService ?? throw new ArgumentNullException(nameof(platformService));
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _runtimeStoragePaths = runtimeStoragePaths;
        _dispatcher = dispatcher;

        RefreshStoragePaths();
        if (_runtimeStoragePaths is not null)
        {
            _runtimeStoragePaths.PathsChanged += OnRuntimePathsChanged;
        }

        LoadFromCurrent(_settingsService.Current);
    }

    public void Dispose()
    {
        if (_runtimeStoragePaths is not null)
        {
            _runtimeStoragePaths.PathsChanged -= OnRuntimePathsChanged;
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

    public string ProductTagline => "Control. Diagnose. Engineer.";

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
            AutoRefreshEnabled = AutoRefreshEnabled,
            AutoRefreshIntervalSeconds = (int)Math.Round(AutoRefreshIntervalSeconds ?? 5),
            CommandTimeoutSeconds = (int)Math.Round(CommandTimeoutSeconds ?? 20),
            MaskSerialNumbers = MaskSerialNumbers,
            StartInAdvancedMode = StartInAdvancedMode,
            ThemeMode = ThemeMode,
            LogRetentionDays = (int)Math.Round(LogRetentionDays ?? 14),
            HistoryRetentionDays = (int)Math.Round(HistoryRetentionDays ?? 90),
            CompanionProfile = companionProfile,
        };

        var result = await _settingsService.UpdateAsync(candidate).ConfigureAwait(true);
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
        LoadFromCurrent(_settingsService.Current);

        var pathsChanged = !string.Equals(previous.AdbPathOverride, _settingsService.Current.AdbPathOverride, StringComparison.Ordinal)
            || !string.Equals(previous.FastbootPathOverride, _settingsService.Current.FastbootPathOverride, StringComparison.Ordinal)
            || !string.Equals(previous.ScrcpyPathOverride, _settingsService.Current.ScrcpyPathOverride, StringComparison.Ordinal);

        if (pathsChanged)
        {
            await _maintenanceService.RedetectToolsAsync().ConfigureAwait(true);
        }

        _workspace.Notify("Settings saved and applied.", NotificationTone.Success);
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
    private void ClearCompanionProfile()
    {
        CompanionDisplayName = string.Empty;
        CompanionPackageName = string.Empty;
        CompanionExpectedSha256 = string.Empty;
        CompanionMinVersionCodeText = string.Empty;
        CompanionAllowBaseApkPullFallback = false;
    }

    private void LoadFromCurrent(AppSettings settings)
    {
        AdbPathOverride = settings.AdbPathOverride ?? string.Empty;
        FastbootPathOverride = settings.FastbootPathOverride ?? string.Empty;
        ScrcpyPathOverride = settings.ScrcpyPathOverride ?? string.Empty;
        AutoRefreshEnabled = settings.AutoRefreshEnabled;
        AutoRefreshIntervalSeconds = settings.AutoRefreshIntervalSeconds;
        CommandTimeoutSeconds = settings.CommandTimeoutSeconds;
        MaskSerialNumbers = settings.MaskSerialNumbers;
        StartInAdvancedMode = settings.StartInAdvancedMode;
        ThemeMode = settings.ThemeMode;
        LogRetentionDays = settings.LogRetentionDays;
        HistoryRetentionDays = settings.HistoryRetentionDays;
        CompanionDisplayName = settings.CompanionProfile?.DisplayName ?? string.Empty;
        CompanionPackageName = settings.CompanionProfile?.PackageName ?? string.Empty;
        CompanionExpectedSha256 = settings.CompanionProfile?.ExpectedSignerSha256 ?? string.Empty;
        CompanionMinVersionCodeText = settings.CompanionProfile?.MinVersionCode?.ToString() ?? string.Empty;
        CompanionAllowBaseApkPullFallback = settings.CompanionProfile?.AllowBaseApkPullFallback ?? false;
    }
}
