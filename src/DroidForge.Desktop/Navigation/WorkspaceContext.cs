using CommunityToolkit.Mvvm.ComponentModel;
using DroidForge.Core.Enums;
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

    NavigationSectionId CurrentSection { get; }

    string? NotificationMessage { get; }

    NotificationTone NotificationTone { get; }

    event EventHandler? ModeChanged;

    event EventHandler? PrivacyChanged;

    event EventHandler? FocusModeChanged;

    event EventHandler? ThemeChanged;

    event EventHandler<NavigationSectionId>? SectionChanged;

    event EventHandler? NotificationChanged;

    void NavigateTo(NavigationSectionId section);

    void Notify(string message, NotificationTone tone = NotificationTone.Info);

    void DismissNotification();
}

public sealed partial class WorkspaceContext : ObservableObject, IWorkspaceContext
{
    [ObservableProperty]
    private bool _isAdvancedMode;

    [ObservableProperty]
    private bool _maskSerialNumbers = true;

    [ObservableProperty]
    private bool _isFocusMode;

    [ObservableProperty]
    private AppThemeMode _themeMode = AppThemeMode.Dark;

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

    public event EventHandler<NavigationSectionId>? SectionChanged;

    public event EventHandler? NotificationChanged;

    partial void OnIsAdvancedModeChanged(bool value) => ModeChanged?.Invoke(this, EventArgs.Empty);

    partial void OnMaskSerialNumbersChanged(bool value) => PrivacyChanged?.Invoke(this, EventArgs.Empty);

    partial void OnIsFocusModeChanged(bool value) => FocusModeChanged?.Invoke(this, EventArgs.Empty);

    partial void OnThemeModeChanged(AppThemeMode value) => ThemeChanged?.Invoke(this, EventArgs.Empty);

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
