using System.Buffers.Binary;
using System.Diagnostics;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Results;
using Microsoft.Extensions.Logging;

namespace DroidForge.Infrastructure.Mirror;

/// <summary>
/// Out-of-process FFmpeg H.264/H.265 video decoder reading self-describing uncompressed BGRA32 BMP
/// frames from <c>stdout</c>. Avoids C-struct ABI coupling across FFmpeg versions and isolates untrusted
/// device media streams from the desktop host process.
/// </summary>
public sealed class FfmpegPipeVideoDecoder(ILogger<FfmpegPipeVideoDecoder> logger) : IMirrorVideoDecoder
{
    public const int MaxFrameWidth = 4096;
    public const int MaxFrameHeight = 4096;

    private readonly ILogger<FfmpegPipeVideoDecoder> _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    private Process? _process;
    private Task? _stdoutLoop;
    private CancellationTokenSource? _loopCts;
    private bool _disposed;

    public Task<Result> StartAsync(
        string ffmpegExecutablePath,
        string codec,
        Func<DecodedVideoFrame, ValueTask> onFrameDecoded,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onFrameDecoded);

        if (string.IsNullOrWhiteSpace(ffmpegExecutablePath) || !Path.IsPathFullyQualified(ffmpegExecutablePath) || !File.Exists(ffmpegExecutablePath))
        {
            return Task.FromResult(Result.Failure(ErrorCode.ToolNotFound, "Fully-qualified FFmpeg executable path was not found."));
        }

        var inputFormat = codec.ToLowerInvariant() switch
        {
            "h264" => "h264",
            "h265" => "hevc",
            _ => null,
        };
        if (inputFormat is null)
        {
            return Task.FromResult(Result.Failure(ErrorCode.ValidationFailed, "Mirror decoder supports 'h264' or 'h265' codecs."));
        }

        if (_process is not null)
        {
            return Task.FromResult(Result.Failure(ErrorCode.OperationConflict, "Video decoder is already running."));
        }

        var psi = new ProcessStartInfo
        {
            FileName = ffmpegExecutablePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        string[] args = [.. BuildFfmpegArguments(inputFormat)];
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        var proc = new Process { StartInfo = psi };
        if (!proc.Start())
        {
            proc.Dispose();
            return Task.FromResult(Result.Failure(ErrorCode.ToolStartFailed, "Could not start FFmpeg decoder process."));
        }

        _process = proc;
        _loopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var loopToken = _loopCts.Token;

        _ = Task.Run(async () =>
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

                    _logger.LogDebug("FFmpeg decoder stderr: {Line}", line);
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
                _logger.LogWarning(ex, "FFmpeg video stdout decoder loop ended with {ExceptionType}.", ex.GetType().Name);
            }
        }, CancellationToken.None);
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
        if (_disposed || _process is null)
        {
            return Result.Failure(ErrorCode.Cancelled, "Mirror video decoder is not active.");
        }

        if (encodedBytes.IsEmpty)
        {
            return Result.Success();
        }

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_process.HasExited)
            {
                return Result.Failure(ErrorCode.CommandFailed, $"FFmpeg decoder exited with code {_process.ExitCode}.");
            }

            await _process.StandardInput.BaseStream.WriteAsync(encodedBytes, cancellationToken).ConfigureAwait(false);
            await _process.StandardInput.BaseStream.FlushAsync(cancellationToken).ConfigureAwait(false);
            return Result.Success();
        }
        catch (OperationCanceledException)
        {
            return Result.Failure(ErrorCode.Cancelled, "Decoder feed cancelled.");
        }
        catch (IOException ex)
        {
            return Result.Failure(ErrorCode.ConnectionRefused, $"FFmpeg decoder pipe closed: {ex.Message}");
        }
        finally
        {
            _writeGate.Release();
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
            if (!await ReadExactOrEofAsync(stdout, fileHeader, cancellationToken).ConfigureAwait(false))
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

            if (!await ReadExactOrEofAsync(stdout, dibPrefix, cancellationToken).ConfigureAwait(false))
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
                var skip = new byte[extraHeaderBytes];
                if (!await ReadExactOrEofAsync(stdout, skip, cancellationToken).ConfigureAwait(false))
                {
                    break;
                }
            }

            var stride = checked(width * 4);
            var pixelByteCount = checked(stride * absHeight);
            var rawPixels = new byte[pixelByteCount];
            if (!await ReadExactOrEofAsync(stdout, rawPixels, cancellationToken).ConfigureAwait(false))
            {
                break;
            }

            var trailing = checked((int)(totalFileSize - pixelOffset - (uint)pixelByteCount));
            if (trailing > 0)
            {
                var pad = new byte[trailing];
                if (!await ReadExactOrEofAsync(stdout, pad, cancellationToken).ConfigureAwait(false))
                {
                    break;
                }
            }

            byte[] topDownPixels;
            if (rawHeight > 0)
            {
                // Standard BMP stores rows bottom-up when biHeight > 0; flip into top-down BGRA32.
                topDownPixels = new byte[pixelByteCount];
                for (var y = 0; y < absHeight; y++)
                {
                    var srcOffset = (absHeight - 1 - y) * stride;
                    var dstOffset = y * stride;
                    Buffer.BlockCopy(rawPixels, srcOffset, topDownPixels, dstOffset, stride);
                }
            }
            else
            {
                topDownPixels = rawPixels;
            }

            await onFrameDecoded(new DecodedVideoFrame(width, absHeight, stride, topDownPixels)).ConfigureAwait(false);
        }
    }

    private static async Task<bool> ReadExactOrEofAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset), cancellationToken).ConfigureAwait(false);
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
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_loopCts is not null)
        {
            try
            {
                await _loopCts.CancelAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }

        var proc = _process;
        _process = null;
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

            proc.Dispose();
        }

        if (_stdoutLoop is not null)
        {
            try
            {
                await _stdoutLoop.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        _loopCts?.Dispose();
        _writeGate.Dispose();
    }
}

public sealed class FfmpegPipeVideoDecoderFactory(ILoggerFactory loggerFactory) : IMirrorVideoDecoderFactory
{
    private readonly ILoggerFactory _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));

    public IMirrorVideoDecoder Create() =>
        new FfmpegPipeVideoDecoder(_loggerFactory.CreateLogger<FfmpegPipeVideoDecoder>());
}
