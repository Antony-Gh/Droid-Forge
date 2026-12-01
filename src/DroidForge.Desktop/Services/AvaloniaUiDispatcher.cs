using Avalonia.Threading;

namespace DroidForge.Desktop.Services;

/// <summary>Abstracts UI-thread marshaling so ViewModels remain deterministic in both desktop and headless test hosts.</summary>
public interface IUiDispatcher
{
    bool CheckAccess();

    void Post(Action action);
}

public sealed class AvaloniaUiDispatcher : IUiDispatcher
{
    public bool CheckAccess() => Dispatcher.UIThread.CheckAccess();

    public void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.Post(action);
        }
    }
}
