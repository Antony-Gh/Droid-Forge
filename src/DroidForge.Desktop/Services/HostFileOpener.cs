using System.Diagnostics;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using DroidForge.Core.Enums;
using DroidForge.Core.Results;

namespace DroidForge.Desktop.Services;

/// <summary>Opens a verified local staged file using the host OS default application.</summary>
public interface IHostFileOpener
{
    Task<Result> OpenFileAsync(string localFilePath, CancellationToken cancellationToken = default);
}

public sealed class ShellHostFileOpener : IHostFileOpener
{
    public Task<Result> OpenFileAsync(string localFilePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(localFilePath) || !File.Exists(localFilePath))
        {
            return Task.FromResult(Result.Failure(ErrorCode.ValidationFailed, "Staged file could not be found on disk."));
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = localFilePath,
                UseShellExecute = true,
            };
            Process.Start(psi);
            return Task.FromResult(Result.Success());
        }
        catch (Exception ex)
        {
            return Task.FromResult(Result.Failure(ErrorCode.CommandFailed, $"Could not open '{Path.GetFileName(localFilePath)}': {ex.Message}"));
        }
    }
}

/// <summary>
/// Decodes raw image bytes into a memory-bounded Avalonia thumbnail image.
/// Kept behind an interface so ViewModels stay testable without initializing Avalonia's render platform.
/// </summary>
public interface IImageThumbnailDecoder
{
    IImage? DecodeThumbnail(byte[] imageBytes, int decodeWidth = 96);
}

public sealed class AvaloniaImageThumbnailDecoder : IImageThumbnailDecoder
{
    public IImage? DecodeThumbnail(byte[] imageBytes, int decodeWidth = 96)
    {
        if (imageBytes is null || imageBytes.Length == 0)
        {
            return null;
        }

        try
        {
            using var ms = new MemoryStream(imageBytes, writable: false);
            return Bitmap.DecodeToWidth(ms, Math.Clamp(decodeWidth, 32, 256), BitmapInterpolationMode.MediumQuality);
        }
        catch
        {
            return null;
        }
    }
}
