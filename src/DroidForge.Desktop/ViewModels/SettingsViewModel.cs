using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using DroidForge.Core.Models;
using DroidForge.Desktop.Navigation;
using DroidForge.Infrastructure.Storage;
using DroidForge.Platform.Abstractions;

namespace DroidForge.Desktop.ViewModels;

public sealed partial class SettingsViewModel : ViewModelBase
{
    private readonly ISettingsService _settingsService;
    private readonly IDeviceMaintenanceService _maintenanceService;
    private readonly IWorkspaceContext _workspace;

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
    private decimal? _logRetentionDays = 14;

    [ObservableProperty]
    private decimal? _historyRetentionDays = 90;

    [ObservableProperty]
    private string? _validationError;

    [ObservableProperty]
    private bool _hasValidationError;

    public SettingsViewModel(
        ISettingsService settingsService,
        IDeviceMaintenanceService maintenanceService,
        IPlatformService platformService,
        IWorkspaceContext workspace,
        IRuntimeStoragePaths? runtimeStoragePaths = null)
    {
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _maintenanceService = maintenanceService ?? throw new ArgumentNullException(nameof(maintenanceService));
        ArgumentNullException.ThrowIfNull(platformService);
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));

        DataDirectoryPath = runtimeStoragePaths?.EffectiveDataDirectory ?? platformService.ApplicationDataDirectory;
        DatabaseFilePath = runtimeStoragePaths?.EffectiveDatabasePath ?? platformService.DatabasePath;
        SettingsFilePath = runtimeStoragePaths?.EffectiveSettingsPath ?? platformService.SettingsPath;
        LogsDirectoryPath = runtimeStoragePaths?.EffectiveLogDirectory ?? platformService.LogDirectory;
        UsingLegacyStorageFallback = runtimeStoragePaths?.UsingLegacyFallback ?? false;

        LoadFromCurrent(_settingsService.Current);
    }

    public string DataDirectoryPath { get; }

    public string DatabaseFilePath { get; }

    public string SettingsFilePath { get; }

    public string LogsDirectoryPath { get; }

    public bool UsingLegacyStorageFallback { get; }

    public string ProductVersion => $"DroidForge {MainWindowViewModel.ResolveAppVersion()}";

    public string ProductTagline => "Control. Diagnose. Engineer.";

    public string ProductDescription =>
        "DroidForge is a cross-platform Android device management, diagnostics, maintenance, and engineering workstation.";

    public string ProvisionalAppId => "io.droidforge.workstation.provisional (provisional)";

    [RelayCommand]
    private async Task SaveSettingsAsync()
    {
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
            LogRetentionDays = (int)Math.Round(LogRetentionDays ?? 14),
            HistoryRetentionDays = (int)Math.Round(HistoryRetentionDays ?? 90),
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
        LogRetentionDays = settings.LogRetentionDays;
        HistoryRetentionDays = settings.HistoryRetentionDays;
    }
}
