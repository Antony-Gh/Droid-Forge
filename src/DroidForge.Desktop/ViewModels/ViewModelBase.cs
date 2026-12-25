using CommunityToolkit.Mvvm.ComponentModel;
using DroidForge.Desktop.Navigation;

namespace DroidForge.Desktop.ViewModels;

public abstract class ViewModelBase : ObservableObject;

/// <summary>
/// Shared base for workspace ViewModels that present tone-aware operational feedback banners.
/// </summary>
public abstract partial class FeedbackViewModelBase : ViewModelBase
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFeedback))]
    [NotifyPropertyChangedFor(nameof(IsFeedbackInfo))]
    [NotifyPropertyChangedFor(nameof(IsFeedbackSuccess))]
    [NotifyPropertyChangedFor(nameof(IsFeedbackWarning))]
    [NotifyPropertyChangedFor(nameof(IsFeedbackError))]
    private string _feedbackMessage = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFeedbackInfo))]
    [NotifyPropertyChangedFor(nameof(IsFeedbackSuccess))]
    [NotifyPropertyChangedFor(nameof(IsFeedbackWarning))]
    [NotifyPropertyChangedFor(nameof(IsFeedbackError))]
    private NotificationTone _feedbackTone = NotificationTone.Info;

    public bool HasFeedback => !string.IsNullOrWhiteSpace(FeedbackMessage);

    public bool IsFeedbackInfo => HasFeedback && FeedbackTone == NotificationTone.Info;

    public bool IsFeedbackSuccess => HasFeedback && FeedbackTone == NotificationTone.Success;

    public bool IsFeedbackWarning => HasFeedback && FeedbackTone == NotificationTone.Warning;

    public bool IsFeedbackError => HasFeedback && FeedbackTone == NotificationTone.Error;

    protected void SetFeedback(string? message, NotificationTone tone = NotificationTone.Info)
    {
        FeedbackTone = tone;
        FeedbackMessage = message ?? string.Empty;
    }

    protected void ClearFeedback()
    {
        FeedbackMessage = string.Empty;
        FeedbackTone = NotificationTone.Info;
    }
}
