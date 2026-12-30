using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;

namespace DroidForge.Desktop.Services;

/// <summary>Abstraction over system clipboard text reads and writes so ViewModels stay testable headlessly.</summary>
public interface IClipboardService
{
    Task<bool> SetTextAsync(string text, CancellationToken cancellationToken = default);

    Task<string?> GetTextAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>(null);
}

public sealed class AvaloniaClipboardService : IClipboardService
{
    public async Task<bool> SetTextAsync(string text, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        try
        {
            var topLevel = Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
                ? TopLevel.GetTopLevel(desktop.MainWindow)
                : null;

            if (topLevel?.Clipboard is null)
            {
                return false;
            }

            await topLevel.Clipboard.SetTextAsync(text).ConfigureAwait(true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<string?> GetTextAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var topLevel = Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
                ? TopLevel.GetTopLevel(desktop.MainWindow)
                : null;

            if (topLevel?.Clipboard is null)
            {
                return null;
            }

#pragma warning disable CS0618
            return await topLevel.Clipboard.GetTextAsync().ConfigureAwait(true);
#pragma warning restore CS0618
        }
        catch
        {
            return null;
        }
    }
}
