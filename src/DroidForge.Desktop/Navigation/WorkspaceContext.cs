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

public sealed record BusyOperationSnapshot(
    Guid OperationId,
    string Title,
    string Detail,
    double? ProgressPercent,
    bool CanCancel = false);

public interface IBusyOperationScope : IDisposable
{
    void ReportProgress(string detail, double? progressPercent = null);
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

    BusyOperationSnapshot? ActiveBusyOperation { get; }

    event EventHandler? ModeChanged;

    event EventHandler? PrivacyChanged;

    event EventHandler? FocusModeChanged;

    event EventHandler? ThemeChanged;

    event EventHandler? LanguageChanged;

    event EventHandler<NavigationSectionId>? SectionChanged;

    event EventHandler? NotificationChanged;

    event EventHandler? BusyOperationChanged;

    void NavigateTo(NavigationSectionId section);

    void Notify(string message, NotificationTone tone = NotificationTone.Info);

    void DismissNotification();

    IBusyOperationScope BeginBusyOperation(string title, string? detail = null, double? progressPercent = null);

    IBusyOperationScope BeginBusyOperation(string title, string? detail, double? progressPercent, Action? onCancel) =>
        BeginBusyOperation(title, detail, progressPercent);

    bool CancelActiveBusyOperation() => false;
}

public sealed partial class WorkspaceContext : ObservableObject, IWorkspaceContext
{
    private bool _syncingFromLocalization;
    private readonly Lock _busyLock = new();
    private readonly List<BusyOperationEntry> _busyStack = [];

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

    public BusyOperationSnapshot? ActiveBusyOperation
    {
        get
        {
            lock (_busyLock)
            {
                return _busyStack.Count > 0 ? _busyStack[^1].Snapshot : null;
            }
        }
    }

    public event EventHandler? ModeChanged;

    public event EventHandler? PrivacyChanged;

    public event EventHandler? FocusModeChanged;

    public event EventHandler? ThemeChanged;

    public event EventHandler? LanguageChanged;

    public event EventHandler<NavigationSectionId>? SectionChanged;

    public event EventHandler? NotificationChanged;

    public event EventHandler? BusyOperationChanged;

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

    public IBusyOperationScope BeginBusyOperation(string title, string? detail = null, double? progressPercent = null) =>
        BeginBusyOperation(title, detail, progressPercent, onCancel: null);

    public IBusyOperationScope BeginBusyOperation(string title, string? detail, double? progressPercent, Action? onCancel)
    {
        var entry = new BusyOperationEntry(
            new BusyOperationSnapshot(
                Guid.NewGuid(),
                string.IsNullOrWhiteSpace(title) ? "Working..." : title.Trim(),
                detail?.Trim() ?? string.Empty,
                progressPercent is { } p && !double.IsNaN(p) ? Math.Clamp(p, 0.0, 100.0) : null,
                CanCancel: onCancel is not null),
            onCancel);

        lock (_busyLock)
        {
            _busyStack.Add(entry);
        }

        OnPropertyChanged(nameof(ActiveBusyOperation));
        BusyOperationChanged?.Invoke(this, EventArgs.Empty);
        return new BusyOperationScope(this, entry);
    }

    public bool CancelActiveBusyOperation()
    {
        Action? callback = null;
        lock (_busyLock)
        {
            if (_busyStack.Count > 0)
            {
                var top = _busyStack[^1];
                callback = top.OnCancel;
                if (callback is not null && top.Snapshot.CanCancel)
                {
                    top.OnCancel = null;
                    top.Snapshot = top.Snapshot with
                    {
                        Detail = string.IsNullOrWhiteSpace(top.Snapshot.Detail)
                            ? "Cancelling..."
                            : $"{top.Snapshot.Detail} (cancelling...)",
                        CanCancel = false,
                    };
                }
            }
        }

        if (callback is null)
        {
            return false;
        }

        OnPropertyChanged(nameof(ActiveBusyOperation));
        BusyOperationChanged?.Invoke(this, EventArgs.Empty);
        callback();
        return true;
    }

    public static bool TryExtractProgressPercent(string? message, out double percent)
    {
        percent = 0.0;
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        var pctIdx = message.IndexOf('%');
        if (pctIdx <= 0)
        {
            return false;
        }

        var start = pctIdx - 1;
        while (start >= 0 && (char.IsDigit(message[start]) || message[start] == '.'))
        {
            start--;
        }

        var slice = message[(start + 1)..pctIdx];
        if (double.TryParse(slice, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            && !double.IsNaN(parsed)
            && !double.IsInfinity(parsed))
        {
            percent = Math.Clamp(parsed, 0.0, 100.0);
            return true;
        }

        return false;
    }

    private void UpdateBusyEntry(BusyOperationEntry entry, string detail, double? progressPercent)
    {
        var isTop = false;
        lock (_busyLock)
        {
            if (!_busyStack.Contains(entry))
            {
                return;
            }

            var nextProgress = progressPercent is { } p && !double.IsNaN(p)
                ? Math.Clamp(p, 0.0, 100.0)
                : entry.Snapshot.ProgressPercent;
            entry.Snapshot = entry.Snapshot with
            {
                Detail = detail?.Trim() ?? string.Empty,
                ProgressPercent = nextProgress,
            };
            isTop = ReferenceEquals(_busyStack[^1], entry);
        }

        if (isTop)
        {
            OnPropertyChanged(nameof(ActiveBusyOperation));
            BusyOperationChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void EndBusyEntry(BusyOperationEntry entry)
    {
        var removed = false;
        lock (_busyLock)
        {
            removed = _busyStack.Remove(entry);
        }

        if (removed)
        {
            OnPropertyChanged(nameof(ActiveBusyOperation));
            BusyOperationChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private sealed class BusyOperationEntry(BusyOperationSnapshot snapshot, Action? onCancel = null)
    {
        public BusyOperationSnapshot Snapshot { get; set; } = snapshot;
        public Action? OnCancel { get; set; } = onCancel;
    }

    private sealed class BusyOperationScope(WorkspaceContext owner, BusyOperationEntry entry) : IBusyOperationScope
    {
        private int _disposed;

        public void ReportProgress(string detail, double? progressPercent = null)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            owner.UpdateBusyEntry(entry, detail, progressPercent);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.EndBusyEntry(entry);
            }
        }
    }
}
