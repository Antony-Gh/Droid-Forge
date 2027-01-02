using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Results;

namespace DroidForge.Desktop.Services;

/// <summary>Opens a verified local staged file using the host OS default application.</summary>
public interface IHostFileOpener
{
    Task<Result> OpenFileAsync(string localFilePath, CancellationToken cancellationToken = default);

    Task<Result> OpenFolderAsync(string localDirectoryPath, CancellationToken cancellationToken = default) =>
        OpenFileAsync(localDirectoryPath, cancellationToken);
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

        return LaunchShellTarget(localFilePath);
    }

    public Task<Result> OpenFolderAsync(string localDirectoryPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(localDirectoryPath) || !Directory.Exists(localDirectoryPath))
        {
            return Task.FromResult(Result.Failure(ErrorCode.ValidationFailed, "Folder could not be found on disk."));
        }

        return LaunchShellTarget(localDirectoryPath);
    }

    private static Task<Result> LaunchShellTarget(string path)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true,
            };
            Process.Start(psi);
            return Task.FromResult(Result.Success());
        }
        catch (Exception ex)
        {
            return Task.FromResult(Result.Failure(ErrorCode.CommandFailed, $"Could not open '{Path.GetFileName(path)}': {ex.Message}"));
        }
    }
}

/// <summary>
/// Decodes raw image bytes and local video frames into memory-bounded Avalonia thumbnail images.
/// Kept behind an interface so ViewModels stay testable without initializing Avalonia's render platform.
/// </summary>
public interface IImageThumbnailDecoder
{
    IImage? DecodeThumbnail(byte[] imageBytes, int decodeWidth = 96);

    IImage? DecodeVideoThumbnail(string localVideoPath, int decodeWidth = 96) => null;
}

public sealed class AvaloniaImageThumbnailDecoder(IFfmpegToolManager? ffmpegToolManager = null) : IImageThumbnailDecoder
{
    public IImage? DecodeThumbnail(byte[] imageBytes, int decodeWidth = 96)
    {
        if (imageBytes is null || imageBytes.Length == 0)
        {
            return null;
        }

        try
        {
            if (ApkVectorIconCodec.IsVectorPayload(imageBytes))
            {
                var vectorIcon = ApkVectorIconCodec.Decode(imageBytes);
                if (vectorIcon is null)
                {
                    return null;
                }

                if (Dispatcher.UIThread.CheckAccess())
                {
                    return ApkVectorIconRenderer.Render(vectorIcon, decodeWidth);
                }

                return Dispatcher.UIThread.Invoke(() => ApkVectorIconRenderer.Render(vectorIcon, decodeWidth));
            }

            using var ms = new MemoryStream(imageBytes, writable: false);
            return Bitmap.DecodeToWidth(ms, Math.Clamp(decodeWidth, 32, 256), BitmapInterpolationMode.MediumQuality);
        }
        catch
        {
            return null;
        }
    }

    public IImage? DecodeVideoThumbnail(string localVideoPath, int decodeWidth = 96)
    {
        if (string.IsNullOrWhiteSpace(localVideoPath) || !File.Exists(localVideoPath))
        {
            return null;
        }

        var targetWidth = Math.Clamp(decodeWidth, 32, 256);

        if (OperatingSystem.IsWindows() && AppContext.TryGetSwitch("System.Runtime.InteropServices.BuiltInComInterop.IsSupported", out var comSupported) && comSupported)
        {
            var shellThumb = WindowsShellThumbnailExtractor.TryExtractVideoThumbnail(localVideoPath, targetWidth);
            if (shellThumb is not null)
            {
                return shellThumb;
            }
        }

        var ffmpegExe = ResolveFfmpegExecutable();
        return ffmpegExe is null ? null : TryExtractWithFfmpeg(ffmpegExe, localVideoPath, targetWidth);
    }

    private string? ResolveFfmpegExecutable()
    {
        if (ffmpegToolManager is not null)
        {
            var status = ffmpegToolManager.DetectInstalled();
            if (status.IsAvailable
                && !string.IsNullOrWhiteSpace(status.ExecutablePath)
                && Path.IsPathFullyQualified(status.ExecutablePath)
                && File.Exists(status.ExecutablePath))
            {
                return status.ExecutablePath;
            }
        }

        // Security: never fall back to bare unqualified "ffmpeg" / "ffmpeg.exe" via PATH/CWD lookup.
        return null;
    }

    internal static IImage? TryExtractWithFfmpeg(string ffmpegExecutable, string localVideoPath, int targetWidth)
    {
        if (string.IsNullOrWhiteSpace(ffmpegExecutable)
            || !Path.IsPathFullyQualified(ffmpegExecutable)
            || !File.Exists(ffmpegExecutable))
        {
            return null;
        }

        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = ffmpegExecutable,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                },
            };
            process.StartInfo.ArgumentList.Add("-hide_banner");
            process.StartInfo.ArgumentList.Add("-loglevel");
            process.StartInfo.ArgumentList.Add("error");
            process.StartInfo.ArgumentList.Add("-ss");
            process.StartInfo.ArgumentList.Add("00:00:01");
            process.StartInfo.ArgumentList.Add("-i");
            process.StartInfo.ArgumentList.Add(localVideoPath);
            process.StartInfo.ArgumentList.Add("-vframes");
            process.StartInfo.ArgumentList.Add("1");
            process.StartInfo.ArgumentList.Add("-vf");
            process.StartInfo.ArgumentList.Add($"scale={targetWidth}:-1");
            process.StartInfo.ArgumentList.Add("-f");
            process.StartInfo.ArgumentList.Add("image2pipe");
            process.StartInfo.ArgumentList.Add("-vcodec");
            process.StartInfo.ArgumentList.Add("png");
            process.StartInfo.ArgumentList.Add("pipe:1");

            if (!process.Start())
            {
                return null;
            }

            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var ms = new MemoryStream();
            var completed = Task.Run(async () =>
            {
                const int maxBytes = 16 * 1024 * 1024;
                var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
                var stdoutCopyTask = Task.Run(async () =>
                {
                    var buffer = new byte[32 * 1024];
                    while (true)
                    {
                        var read = await process.StandardOutput.BaseStream.ReadAsync(buffer, timeoutCts.Token).ConfigureAwait(false);
                        if (read <= 0)
                        {
                            break;
                        }

                        if (ms.Length + read > maxBytes)
                        {
                            throw new InvalidDataException("FFmpeg thumbnail output exceeds 16 MiB safety limit.");
                        }

                        ms.Write(buffer, 0, read);
                    }
                }, timeoutCts.Token);

                await Task.WhenAll(stderrTask, stdoutCopyTask, process.WaitForExitAsync(timeoutCts.Token)).ConfigureAwait(false);
            }).ContinueWith(t => !t.IsFaulted && !t.IsCanceled, TaskScheduler.Default).GetAwaiter().GetResult();

            if (!completed || process.ExitCode != 0 || ms.Length == 0)
            {
                if (!process.HasExited)
                {
                    try { process.Kill(entireProcessTree: true); } catch { }
                }

                return null;
            }

            ms.Position = 0;
            return new Bitmap(ms);
        }
        catch
        {
            return null;
        }
    }

    private static class WindowsShellThumbnailExtractor
    {
        private const uint CoinitApartmentThreaded = 0x2;
        private const uint SiigbfThumbnailOnly = 0x08;
        private const uint SiigbfBiggerSizeOk = 0x01;
        private const uint DibRgbColors = 0;
        private static readonly Guid ShellItemImageFactoryGuid = new("bcc18b79-ba16-442f-80c4-8a59c30c463b");

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeSize
        {
            public int cx;
            public int cy;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeBitmap
        {
            public int bmType;
            public int bmWidth;
            public int bmHeight;
            public int bmWidthBytes;
            public ushort bmPlanes;
            public ushort bmBitsPixel;
            public IntPtr bmBits;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BitmapInfoHeader
        {
            public uint biSize;
            public int biWidth;
            public int biHeight;
            public ushort biPlanes;
            public ushort biBitCount;
            public uint biCompression;
            public uint biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public uint biClrUsed;
            public uint biClrImportant;
        }

        [ComImport]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
        private interface IShellItemImageFactory
        {
            [PreserveSig]
            int GetImage([In, MarshalAs(UnmanagedType.Struct)] NativeSize size, [In] uint flags, [Out] out IntPtr phbm);
        }

        [DllImport("ole32.dll")]
        private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

        [DllImport("ole32.dll")]
        private static extern void CoUninitialize();

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHCreateItemFromParsingName(
            [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
            IntPtr pbc,
            ref Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory? ppv);

        [DllImport("gdi32.dll")]
        private static extern int GetObject(IntPtr hgdiobj, int cbBuffer, out NativeBitmap lpvObject);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        private static extern int GetDIBits(
            IntPtr hdc,
            IntPtr hbm,
            uint start,
            uint cLines,
            [Out] byte[] lpvBits,
            ref BitmapInfoHeader lpbmi,
            uint usage);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr hObject);

        public static IImage? TryExtractVideoThumbnail(string localPath, int size)
        {
            if (!OperatingSystem.IsWindows())
            {
                return null;
            }

            var initHr = CoInitializeEx(IntPtr.Zero, CoinitApartmentThreaded);
            var shouldUninit = initHr >= 0;
            IShellItemImageFactory? factory = null;
            var hBitmap = IntPtr.Zero;

            try
            {
                var iid = ShellItemImageFactoryGuid;
                var hr = SHCreateItemFromParsingName(localPath, IntPtr.Zero, ref iid, out factory);
                if (hr < 0 || factory is null)
                {
                    return null;
                }

                var reqSize = new NativeSize { cx = size, cy = size };
                hr = factory.GetImage(reqSize, SiigbfThumbnailOnly | SiigbfBiggerSizeOk, out hBitmap);
                if (hr < 0 || hBitmap == IntPtr.Zero)
                {
                    return null;
                }

                return ConvertHBitmapToWriteableBitmap(hBitmap);
            }
            catch
            {
                return null;
            }
            finally
            {
                if (hBitmap != IntPtr.Zero)
                {
                    DeleteObject(hBitmap);
                }

                if (factory is not null && Marshal.IsComObject(factory))
                {
                    Marshal.ReleaseComObject(factory);
                }

                if (shouldUninit)
                {
                    CoUninitialize();
                }
            }
        }

        private static WriteableBitmap? ConvertHBitmapToWriteableBitmap(IntPtr hBitmap)
        {
            if (GetObject(hBitmap, Marshal.SizeOf<NativeBitmap>(), out var bmp) == 0
                || bmp.bmWidth <= 0
                || bmp.bmHeight <= 0)
            {
                return null;
            }

            var width = bmp.bmWidth;
            var height = bmp.bmHeight;
            var stride = width * 4;
            var pixels = new byte[stride * height];

            var header = new BitmapInfoHeader
            {
                biSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                biWidth = width,
                biHeight = -height, // top-down BGRA
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0, // BI_RGB
            };

            var hdc = CreateCompatibleDC(IntPtr.Zero);
            if (hdc == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                var lines = GetDIBits(hdc, hBitmap, 0, (uint)height, pixels, ref header, DibRgbColors);
                if (lines == 0)
                {
                    return null;
                }

                // Ensure alpha channel is opaque when Shell returns 32bpp RGBX with 0 alpha
                var hasNonZeroAlpha = false;
                for (var i = 3; i < pixels.Length; i += 4)
                {
                    if (pixels[i] != 0)
                    {
                        hasNonZeroAlpha = true;
                        break;
                    }
                }

                if (!hasNonZeroAlpha)
                {
                    for (var i = 3; i < pixels.Length; i += 4)
                    {
                        pixels[i] = 255;
                    }
                }

                var wb = new WriteableBitmap(
                    new PixelSize(width, height),
                    new Vector(96, 96),
                    Avalonia.Platform.PixelFormat.Bgra8888,
                    AlphaFormat.Premul);

                using (var fb = wb.Lock())
                {
                    for (var y = 0; y < height; y++)
                    {
                        Marshal.Copy(pixels, y * stride, IntPtr.Add(fb.Address, y * fb.RowBytes), stride);
                    }
                }

                return wb;
            }
            finally
            {
                DeleteDC(hdc);
            }
        }
    }
}
