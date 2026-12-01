using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;

namespace DroidForge.Desktop.Services;

/// <summary>
/// Testable host filesystem picker abstraction wrapping Avalonia <see cref="IStorageProvider"/>
/// so ViewModels never depend directly on native Avalonia window or storage-provider APIs.
/// </summary>
public interface IHostFilePicker
{
    /// <summary>Prompts the user to select a single local host file to upload. Returns <c>null</c> if cancelled.</summary>
    Task<string?> PickFileForUploadAsync(string title, CancellationToken cancellationToken = default);

    /// <summary>Prompts the user to select a local host destination directory for downloads. Returns <c>null</c> if cancelled.</summary>
    Task<string?> PickDestinationFolderAsync(string title, CancellationToken cancellationToken = default);
}

public sealed class AvaloniaHostFilePicker : IHostFilePicker
{
    public async Task<string?> PickFileForUploadAsync(string title, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var provider = ResolveStorageProvider();
        if (provider is null || !provider.CanOpen)
        {
            return null;
        }

        var files = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
        }).ConfigureAwait(true);

        cancellationToken.ThrowIfCancellationRequested();
        if (files is null || files.Count == 0)
        {
            return null;
        }

        return files[0].TryGetLocalPath();
    }

    public async Task<string?> PickDestinationFolderAsync(string title, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var provider = ResolveStorageProvider();
        if (provider is null || !provider.CanPickFolder)
        {
            return null;
        }

        var folders = await provider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
        }).ConfigureAwait(true);

        cancellationToken.ThrowIfCancellationRequested();
        if (folders is null || folders.Count == 0)
        {
            return null;
        }

        return folders[0].TryGetLocalPath();
    }

    private static IStorageProvider? ResolveStorageProvider()
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            return desktop.MainWindow?.StorageProvider;
        }

        return null;
    }
}
