using System.ComponentModel;
using System.Globalization;
using Avalonia.Media;
using Avalonia.Threading;

namespace DroidForge.Desktop.Localization;

/// <summary>
/// Thread-safe reactive localization service publishing live culture, indexer lookup, and RTL
/// <see cref="FlowDirection"/> changes to Avalonia bindings and shell ViewModels.
/// </summary>
public sealed class LocalizationService : INotifyPropertyChanged
{
    public static LocalizationService Instance { get; } = new();

    private LocalizationService()
    {
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public event EventHandler? LanguageChanged;

    public string this[string key] => Strings.Get(key);

    public CultureInfo CurrentCulture => Strings.Culture ?? CultureInfo.CurrentUICulture;

    public bool IsRightToLeft => CurrentCulture.TextInfo.IsRightToLeft;

    public FlowDirection CurrentFlowDirection =>
        IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;

    public string CurrentLanguageCode => Strings.Culture?.Name ?? string.Empty;

    public void ApplyLanguage(string? languageCode) => Strings.ApplyLanguage(languageCode);

    internal void NotifyCultureChanged()
    {
        if (Avalonia.Application.Current is not null && !Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(RaiseNotifications);
            return;
        }

        RaiseNotifications();
    }

    private void RaiseNotifications()
    {
        OnPropertyChanged("Item");
        OnPropertyChanged("Item[]");
        OnPropertyChanged(nameof(CurrentCulture));
        OnPropertyChanged(nameof(IsRightToLeft));
        OnPropertyChanged(nameof(CurrentFlowDirection));
        OnPropertyChanged(nameof(CurrentLanguageCode));
        LanguageChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnPropertyChanged(string propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
