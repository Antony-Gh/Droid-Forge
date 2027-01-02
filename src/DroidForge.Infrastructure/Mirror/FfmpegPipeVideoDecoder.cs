using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Results;
using DroidForge.Infrastructure.Processes;
using DroidForge.Infrastructure.Security;
using Microsoft.Extensions.Logging;

namespace DroidForge.Infrastructure.Mirror;

/// <summary>
/// Out-of-process FFmpeg H.264/H.265 video decoder reading self-describing uncompressed BGRA32 BMP
/// frames from <c>stdout</c>. Avoids C-struct ABI coupling across FFmpeg versions and isolates untrusted
/// device media streams from the desktop host process, tracked by <see cref="ChildProcessRegistry"/> when provided.
/// </summary>
public sealed class FfmpegPipeVideoDecoder(
    ILogger<FfmpegPipeVideoDecoder> logger,
    IChildProcessRegistry? childProcessRegistry = null) : IMirrorVideoDecoder
{
    public const int MaxFrameWidth = 4096;
    public const int MaxFrameHeight = 4096;

    private static readonly TimeSpan ShutdownWaitTimeout = TimeSpan.FromMilliseconds(500);

    private readonly ILogger<FfmpegPipeVideoDecoder> _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly ChildProcessRegistry? _registry = childProcessRegistry as ChildProcessRegistry;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly Lock _lifecycleLock = new();

    private Process? _process;
    private IDisposable? _trackingHandle;
    private Task? _stdoutLoop;
    private Task? _stderrLoop;
    private CancellationTokenSource? _loopCts;
    private int _disposed;

    public Task<Result> StartAsync(
        string ffmpegExecutablePath,
        string codec,
        Func<DecodedVideoFrame, ValueTask> onFrameDecoded,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onFrameDecoded);

        if (Volatile.Read(ref _disposed) != 0)
        {
            return Task.FromResult(Result.Failure(ErrorCode.Cancelled, "Mirror video decoder has been disposed."));
        }

        if (string.IsNullOrWhiteSpace(ffmpegExecutablePath)
            || ffmpegExecutablePath.Contains('\0', StringComparison.Ordinal)
            || !Path.IsPathFullyQualified(ffmpegExecutablePath)
            || !File.Exists(ffmpegExecutablePath))
        {
            return Task.FromResult(Result.Failure(ErrorCode.ToolNotFound, "Fully-qualified FFmpeg executable path was not found."));
        }

        var inputFormat = codec?.Trim().ToLowerInvariant() switch
        {
            "h264" => "h264",
            "h265" => "hevc",
            _ => null,
        };
        if (inputFormat is null)
        {
            return Task.FromResult(Result.Failure(ErrorCode.ValidationFailed, "Mirror decoder supports 'h264' or 'h265' codecs."));
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromResult(Result.Failure(ErrorCode.Cancelled, "Mirror video decoder start cancelled."));
        }

        var workingDir = Path.GetDirectoryName(ffmpegExecutablePath);
        if (string.IsNullOrWhiteSpace(workingDir) || !Directory.Exists(workingDir))
        {
            workingDir = AppContext.BaseDirectory;
        }

        var psi = new ProcessStartInfo
        {
            FileName = ffmpegExecutablePath,
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        foreach (var arg in BuildFfmpegArguments(inputFormat))
        {
            psi.ArgumentList.Add(arg);
        }

        lock (_lifecycleLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return Task.FromResult(Result.Failure(ErrorCode.Cancelled, "Mirror video decoder has been disposed."));
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromResult(Result.Failure(ErrorCode.Cancelled, "Mirror video decoder start cancelled."));
            }

            if (_process is not null)
            {
                return Task.FromResult(Result.Failure(ErrorCode.OperationConflict, "Video decoder is already running."));
            }

            var proc = new Process { StartInfo = psi };
            try
            {
                if (!proc.Start())
                {
                    proc.Dispose();
                    return Task.FromResult(Result.Failure(ErrorCode.ToolStartFailed, "Could not start FFmpeg decoder process."));
                }
            }
            catch (Exception ex)
            {
                proc.Dispose();
                return Task.FromResult(
                    Result.Failure(ErrorCode.ToolStartFailed, $"Could not start FFmpeg decoder process: {SanitizeAndRedact(ex.Message)}"));
            }

            var loopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var loopToken = loopCts.Token;

            _process = proc;
            _loopCts = loopCts;
            _trackingHandle = _registry?.Track(
                proc,
                Path.GetFileName(ffmpegExecutablePath),
                $"ffmpeg-video-decoder ({inputFormat})",
                killEntireProcessTree: true);

            _stderrLoop = Task.Run(async () =>
            {
                try
                {
                    while (!loopToken.IsCancellationRequested)
                    {
                        var line = await proc.StandardError.ReadLineAsync(loopToken).ConfigureAwait(false);
                        if (line is null)
                        {
                            break;
                        }

                        _logger.LogDebug("FFmpeg decoder stderr: {Line}", SanitizeAndRedact(line));
                    }
                }
                catch
                {
                }
            }, CancellationToken.None);

            _stdoutLoop = Task.Run(async () =>
            {
                try
                {
                    await ReadBmpStreamAsync(proc.StandardOutput.BaseStream, onFrameDecoded, loopToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (loopToken.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    if (!loopToken.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
                    {
                        _logger.LogWarning(
                            "FFmpeg video stdout decoder loop ended with {ExceptionType}: {Reason}.",
                            ex.GetType().Name,
                            SanitizeAndRedact(ex.Message));
                    }
                }
            }, CancellationToken.None);
        }

        return Task.FromResult(Result.Success());
    }

    internal static IReadOnlyList<string> BuildFfmpegArguments(string inputFormat) =>
    [
        "-hide_banner",
        "-loglevel", "error",
        "-flags", "low_delay",
        "-fpsprobesize", "0",
        "-probesize", "2048",
        "-analyzeduration", "0",
        "-f", inputFormat,
        "-i", "pipe:0",
        "-flush_packets", "1",
        "-f", "image2pipe",
        "-vcodec", "bmp",
        "-pix_fmt", "bgra",
        "pipe:1",
    ];

    public async Task<Result> FeedEncodedPacketAsync(ReadOnlyMemory<byte> encodedBytes, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return Result.Failure(ErrorCode.Cancelled, "Mirror video decoder is not active.");
        }

        var proc = Volatile.Read(ref _process);
        var loopCts = Volatile.Read(ref _loopCts);
        if (proc is null || loopCts is null)
        {
            return Result.Failure(ErrorCode.Cancelled, "Mirror video decoder is not active.");
        }

        if (encodedBytes.IsEmpty)
        {
            return Result.Success();
        }

        CancellationTokenSource? linkedCts = null;
        var gateEntered = false;
        try
        {
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, loopCts.Token);
            await _writeGate.WaitAsync(linkedCts.Token).ConfigureAwait(false);
            gateEntered = true;

            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _process) is null)
            {
                return Result.Failure(ErrorCode.Cancelled, "Mirror video decoder is not active.");
            }

            if (proc.HasExited)
            {
                return Result.Failure(ErrorCode.CommandFailed, $"FFmpeg decoder exited with code {proc.ExitCode}.");
            }

            await proc.StandardInput.BaseStream.WriteAsync(encodedBytes, linkedCts.Token).ConfigureAwait(false);
            await proc.StandardInput.BaseStream.FlushAsync(linkedCts.Token).ConfigureAwait(false);
            return Result.Success();
        }
        catch (OperationCanceledException)
        {
            return Result.Failure(ErrorCode.Cancelled, "Decoder feed cancelled.");
        }
        catch (ObjectDisposedException)
        {
            return Result.Failure(ErrorCode.Cancelled, "Mirror video decoder has been disposed.");
        }
        catch (InvalidOperationException ex)
        {
            return Result.Failure(ErrorCode.CommandFailed, $"FFmpeg decoder process unavailable: {SanitizeAndRedact(ex.Message)}");
        }
        catch (IOException ex)
        {
            return Result.Failure(ErrorCode.ConnectionRefused, $"FFmpeg decoder pipe closed: {SanitizeAndRedact(ex.Message)}");
        }
        finally
        {
            if (gateEntered)
            {
                try
                {
                    _writeGate.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            linkedCts?.Dispose();
        }
    }

    /// <summary>
    /// Decodes a continuous stream of uncompressed 32-bit BGRA BMP frames emitted by FFmpeg <c>image2pipe</c>.
    /// Exposed as internal/public static for deterministic unit testing without spawning a real FFmpeg binary.
    /// </summary>
    public static async Task ReadBmpStreamAsync(
        Stream stdout,
        Func<DecodedVideoFrame, ValueTask> onFrameDecoded,
        CancellationToken cancellationToken)
    {
        var fileHeader = new byte[14];
        var dibPrefix = new byte[40];

        while (!cancellationToken.IsCancellationRequested)
        {
            if (!await ReadExactOrEofAsync(stdout, fileHeader.AsMemory(), cancellationToken).ConfigureAwait(false))
            {
                break;
            }

            if (fileHeader[0] != (byte)'B' || fileHeader[1] != (byte)'M')
            {
                throw new InvalidDataException($"Expected 'BM' BMP header signature, received 0x{fileHeader[0]:X2}{fileHeader[1]:X2}.");
            }

            var totalFileSize = BinaryPrimitives.ReadUInt32LittleEndian(fileHeader.AsSpan(2, 4));
            var pixelOffset = BinaryPrimitives.ReadUInt32LittleEndian(fileHeader.AsSpan(10, 4));
            if (pixelOffset < 54 || totalFileSize < pixelOffset)
            {
                throw new InvalidDataException($"Invalid BMP header offsets (size={totalFileSize}, offset={pixelOffset}).");
            }

            if (!await ReadExactOrEofAsync(stdout, dibPrefix.AsMemory(), cancellationToken).ConfigureAwait(false))
            {
                break;
            }

            var dibSize = BinaryPrimitives.ReadUInt32LittleEndian(dibPrefix.AsSpan(0, 4));
            var width = BinaryPrimitives.ReadInt32LittleEndian(dibPrefix.AsSpan(4, 4));
            var rawHeight = BinaryPrimitives.ReadInt32LittleEndian(dibPrefix.AsSpan(8, 4));
            var bitsPerPixel = BinaryPrimitives.ReadUInt16LittleEndian(dibPrefix.AsSpan(14, 2));
            var compression = BinaryPrimitives.ReadUInt32LittleEndian(dibPrefix.AsSpan(16, 4));

            var absHeight = Math.Abs(rawHeight);
            if (dibSize < 40 || width <= 0 || absHeight <= 0 || width > MaxFrameWidth || absHeight > MaxFrameHeight)
            {
                throw new InvalidDataException($"Invalid BMP dimensions {width}x{rawHeight}.");
            }

            if (bitsPerPixel != 32 || (compression != 0 && compression != 3))
            {
                throw new InvalidDataException($"Unsupported BMP pixel format ({bitsPerPixel}bpp, compression={compression}).");
            }

            var extraHeaderBytes = checked((int)(pixelOffset - 54));
            if (extraHeaderBytes > 0)
            {
                var skip = ArrayPool<byte>.Shared.Rent(extraHeaderBytes);
                try
                {
                    if (!await ReadExactOrEofAsync(stdout, skip.AsMemory(0, extraHeaderBytes), cancellationToken).ConfigureAwait(false))
                    {
                        break;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(skip);
                }
            }

            var stride = checked(width * 4);
            var pixelByteCount = checked(stride * absHeight);
            var pixels = new byte[pixelByteCount];
            if (!await ReadExactOrEofAsync(stdout, pixels.AsMemory(), cancellationToken).ConfigureAwait(false))
            {
                break;
            }

            var trailing = checked((int)(totalFileSize - pixelOffset - (uint)pixelByteCount));
            if (trailing > 0)
            {
                var pad = ArrayPool<byte>.Shared.Rent(trailing);
                try
                {
                    if (!await ReadExactOrEofAsync(stdout, pad.AsMemory(0, trailing), cancellationToken).ConfigureAwait(false))
                    {
                        break;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(pad);
                }
            }

            if (rawHeight > 0 && absHeight > 1)
            {
                // Standard BMP stores rows bottom-up when biHeight > 0; flip in-place to halve per-frame allocations.
                var rowScratch = ArrayPool<byte>.Shared.Rent(stride);
                try
                {
                    var halfHeight = absHeight / 2;
                    for (var y = 0; y < halfHeight; y++)
                    {
                        var topOffset = y * stride;
                        var bottomOffset = (absHeight - 1 - y) * stride;
                        Buffer.BlockCopy(pixels, topOffset, rowScratch, 0, stride);
                        Buffer.BlockCopy(pixels, bottomOffset, pixels, topOffset, stride);
                        Buffer.BlockCopy(rowScratch, 0, pixels, bottomOffset, stride);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rowScratch);
                }
            }

            await onFrameDecoded(new DecodedVideoFrame(width, absHeight, stride, pixels)).ConfigureAwait(false);
        }
    }

    private static async Task<bool> ReadExactOrEofAsync(Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer[offset..], cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return false;
            }

            offset += read;
        }

        return true;
    }

    public async ValueTask DisposeAsync()
    {
        Process? proc;
        IDisposable? trackingHandle;
        CancellationTokenSource? loopCts;
        Task? stdoutLoop;
        Task? stderrLoop;

        lock (_lifecycleLock)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            proc = _process;
            _process = null;

            trackingHandle = _trackingHandle;
            _trackingHandle = null;

            loopCts = _loopCts;
            _loopCts = null;

            stdoutLoop = _stdoutLoop;
            _stdoutLoop = null;

            stderrLoop = _stderrLoop;
            _stderrLoop = null;
        }

        if (loopCts is not null)
        {
            try
            {
                await loopCts.CancelAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }

        if (proc is not null)
        {
            try
            {
                proc.StandardInput.Close();
            }
            catch
            {
            }

            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
            catch
            {
            }
        }

        var writeGateAcquired = false;
        try
        {
            writeGateAcquired = await _writeGate.WaitAsync(ShutdownWaitTimeout).ConfigureAwait(false);
        }
        catch
        {
        }

        if (stdoutLoop is not null)
        {
            try
            {
                await stdoutLoop.WaitAsync(ShutdownWaitTimeout).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        if (stderrLoop is not null)
        {
            try
            {
                await stderrLoop.WaitAsync(ShutdownWaitTimeout).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        try
        {
            trackingHandle?.Dispose();
        }
        catch
        {
        }

        if (proc is not null)
        {
            try
            {
                proc.Dispose();
            }
            catch
            {
            }
        }

        if (writeGateAcquired)
        {
            try
            {
                _writeGate.Release();
            }
            catch
            {
            }
        }

        loopCts?.Dispose();
        _writeGate.Dispose();
    }

    private static string SanitizeAndRedact(string? raw) =>
        LogcatPrivacyRedactor.Redact(LogSanitizer.Sanitize(raw)).RedactedText;
}

public sealed class FfmpegPipeVideoDecoderFactory(
    ILoggerFactory loggerFactory,
    IChildProcessRegistry? childProcessRegistry = null) : IMirrorVideoDecoderFactory
{
    private readonly ILoggerFactory _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
    private readonly IChildProcessRegistry? _childProcessRegistry = childProcessRegistry;

    public IMirrorVideoDecoder Create() =>
        new FfmpegPipeVideoDecoder(
            _loggerFactory.CreateLogger<FfmpegPipeVideoDecoder>(),
            _childProcessRegistry);
}
