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

    /// <summary>Prompts the user to select one or more local host files to upload. Returns empty list if cancelled.</summary>
    async Task<IReadOnlyList<string>> PickFilesForUploadAsync(string title, CancellationToken cancellationToken = default)
    {
        var single = await PickFileForUploadAsync(title, cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(single) ? [] : [single];
    }

    /// <summary>Prompts the user to select one or more local .apk files (single or split bundle) for installation.</summary>
    Task<IReadOnlyList<string>> PickApkFilesForInstallAsync(string title, CancellationToken cancellationToken = default) =>
        PickFilesForUploadAsync(title, cancellationToken);

    /// <summary>Prompts the user to select a local host destination directory for downloads. Returns <c>null</c> if cancelled.</summary>
    Task<string?> PickDestinationFolderAsync(string title, CancellationToken cancellationToken = default);

    /// <summary>Prompts the user to choose a destination file path for saving outputs such as PNG screenshots or ZIP bugreports.</summary>
    async Task<string?> PickSaveFileAsync(
        string title,
        string suggestedFileName,
        string defaultExtension,
        string fileTypeDescription,
        CancellationToken cancellationToken = default)
    {
        var folder = await PickDestinationFolderAsync(title, cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(folder) ? null : Path.Combine(folder, suggestedFileName);
    }
}

public sealed class AvaloniaHostFilePicker : IHostFilePicker
{
    public async Task<string?> PickFileForUploadAsync(string title, CancellationToken cancellationToken = default)
    {
        var files = await PickFilesCoreAsync(title, allowMultiple: false, fileTypeFilter: null, cancellationToken).ConfigureAwait(true);
        return files.Count > 0 ? files[0] : null;
    }

    public Task<IReadOnlyList<string>> PickFilesForUploadAsync(string title, CancellationToken cancellationToken = default) =>
        PickFilesCoreAsync(title, allowMultiple: true, fileTypeFilter: null, cancellationToken);

    public Task<IReadOnlyList<string>> PickApkFilesForInstallAsync(string title, CancellationToken cancellationToken = default) =>
        PickFilesCoreAsync(
            title,
            allowMultiple: true,
            fileTypeFilter:
            [
                new FilePickerFileType("Android Packages & Bundles (*.apk, *.apks, *.xapk, *.apkm)")
                {
                    Patterns = ["*.apk", "*.apks", "*.xapk", "*.apkm"],
                },
            ],
            cancellationToken);

    private static async Task<IReadOnlyList<string>> PickFilesCoreAsync(
        string title,
        bool allowMultiple,
        IReadOnlyList<FilePickerFileType>? fileTypeFilter,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var provider = ResolveStorageProvider();
        if (provider is null || !provider.CanOpen)
        {
            return [];
        }

        var files = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = allowMultiple,
            FileTypeFilter = fileTypeFilter,
        }).ConfigureAwait(true);

        cancellationToken.ThrowIfCancellationRequested();
        if (files is null || files.Count == 0)
        {
            return [];
        }

        var resolved = new List<string>(files.Count);
        foreach (var file in files)
        {
            var localPath = file.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(localPath))
            {
                resolved.Add(localPath);
            }
        }

        return resolved;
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

    public async Task<string?> PickSaveFileAsync(
        string title,
        string suggestedFileName,
        string defaultExtension,
        string fileTypeDescription,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var provider = ResolveStorageProvider();
        if (provider is null || !provider.CanSave)
        {
            return null;
        }

        var ext = defaultExtension.TrimStart('.');
        var saved = await provider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedFileName,
            DefaultExtension = ext,
            FileTypeChoices =
            [
                new FilePickerFileType(fileTypeDescription) { Patterns = [$"*.{ext}"] },
            ],
        }).ConfigureAwait(true);

        cancellationToken.ThrowIfCancellationRequested();
        return saved?.TryGetLocalPath();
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
