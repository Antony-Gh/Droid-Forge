using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using DroidForge.Core.Enums;
using DroidForge.Desktop.Localization;
using DroidForge.Modules;

namespace DroidForge.Desktop.Navigation;

public enum NotificationTone
{
    Info = 0,
    Success,
    Warning,
    Error,
}

/// <summary>
/// Holds shared UI state across Normal Mode and Advanced Mode so switching modes or pages never loses
/// selected device context, privacy preferences, or notifications.
/// </summary>
public interface IWorkspaceContext
{
    bool IsAdvancedMode { get; set; }

    bool MaskSerialNumbers { get; set; }

    bool IsFocusMode { get; set; }

    AppThemeMode ThemeMode { get; set; }

    string UiLanguageCode { get; set; }

    FlowDirection UiFlowDirection { get; }

    NavigationSectionId CurrentSection { get; }

    string? NotificationMessage { get; }

    NotificationTone NotificationTone { get; }

    event EventHandler? ModeChanged;

    event EventHandler? PrivacyChanged;

    event EventHandler? FocusModeChanged;

    event EventHandler? ThemeChanged;

    event EventHandler? LanguageChanged;

    event EventHandler<NavigationSectionId>? SectionChanged;

    event EventHandler? NotificationChanged;

    void NavigateTo(NavigationSectionId section);

    void Notify(string message, NotificationTone tone = NotificationTone.Info);

    void DismissNotification();
}

public sealed partial class WorkspaceContext : ObservableObject, IWorkspaceContext
{
    private bool _syncingFromLocalization;

    public WorkspaceContext()
    {
        _uiLanguageCode = LocalizationService.Instance.CurrentLanguageCode;
        LocalizationService.Instance.LanguageChanged += OnLocalizationServiceLanguageChanged;
    }

    [ObservableProperty]
    private bool _isAdvancedMode;

    [ObservableProperty]
    private bool _maskSerialNumbers = true;

    [ObservableProperty]
    private bool _isFocusMode;

    [ObservableProperty]
    private AppThemeMode _themeMode = AppThemeMode.Dark;

    [ObservableProperty]
    private string _uiLanguageCode = string.Empty;

    public FlowDirection UiFlowDirection => LocalizationService.Instance.CurrentFlowDirection;

    [ObservableProperty]
    private NavigationSectionId _currentSection = NavigationSectionId.Dashboard;

    [ObservableProperty]
    private string? _notificationMessage;

    [ObservableProperty]
    private NotificationTone _notificationTone = NotificationTone.Info;

    public event EventHandler? ModeChanged;

    public event EventHandler? PrivacyChanged;

    public event EventHandler? FocusModeChanged;

    public event EventHandler? ThemeChanged;

    public event EventHandler? LanguageChanged;

    public event EventHandler<NavigationSectionId>? SectionChanged;

    public event EventHandler? NotificationChanged;

    partial void OnIsAdvancedModeChanged(bool value) => ModeChanged?.Invoke(this, EventArgs.Empty);

    partial void OnMaskSerialNumbersChanged(bool value) => PrivacyChanged?.Invoke(this, EventArgs.Empty);

    partial void OnIsFocusModeChanged(bool value) => FocusModeChanged?.Invoke(this, EventArgs.Empty);

    partial void OnThemeModeChanged(AppThemeMode value) => ThemeChanged?.Invoke(this, EventArgs.Empty);

    partial void OnUiLanguageCodeChanged(string value)
    {
        if (_syncingFromLocalization)
        {
            return;
        }

        var normalized = value?.Trim() ?? string.Empty;
        if (!string.Equals(LocalizationService.Instance.CurrentLanguageCode, normalized, StringComparison.OrdinalIgnoreCase))
        {
            Strings.ApplyLanguage(normalized);
        }

        OnPropertyChanged(nameof(UiFlowDirection));
    }

    private void OnLocalizationServiceLanguageChanged(object? sender, EventArgs e)
    {
        _syncingFromLocalization = true;
        try
        {
            var effective = LocalizationService.Instance.CurrentLanguageCode;
            if (!string.Equals(UiLanguageCode, effective, StringComparison.Ordinal))
            {
                UiLanguageCode = effective;
            }
        }
        finally
        {
            _syncingFromLocalization = false;
        }

        OnPropertyChanged(nameof(UiFlowDirection));
        LanguageChanged?.Invoke(this, EventArgs.Empty);
    }

    public void NavigateTo(NavigationSectionId section)
    {
        if (section != NavigationSectionId.FileManager && IsFocusMode)
        {
            IsFocusMode = false;
        }

        CurrentSection = section;
        SectionChanged?.Invoke(this, section);
    }

    public void Notify(string message, NotificationTone tone = NotificationTone.Info)
    {
        NotificationMessage = message;
        NotificationTone = tone;
        NotificationChanged?.Invoke(this, EventArgs.Empty);
    }

    public void DismissNotification()
    {
        NotificationMessage = null;
        NotificationChanged?.Invoke(this, EventArgs.Empty);
    }
}
