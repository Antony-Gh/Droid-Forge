using System.Diagnostics;
using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Protocols;
using DroidForge.Core.Results;
using DroidForge.Infrastructure.Processes;
using DroidForge.Infrastructure.Security;
using Microsoft.Extensions.Logging;

namespace DroidForge.Infrastructure.Mirror;

/// <summary>
/// Out-of-process FFmpeg audio decoder converting DFCP/1 <see cref="MirrorMediaKind.Audio"/>
/// packets on <c>stdin</c> into canonical 48 kHz 2-channel signed 16-bit little-endian PCM
/// chunks on <c>stdout</c>, tracked by <see cref="ChildProcessRegistry"/> when provided.
/// </summary>
public sealed class FfmpegPipeAudioDecoder(
    ILogger<FfmpegPipeAudioDecoder> logger,
    IChildProcessRegistry? childProcessRegistry = null) : IMirrorAudioDecoder
{
    public const int OutputSampleRateHz = AudioStreamConfig.DefaultSampleRateHz;
    public const int OutputChannels = AudioStreamConfig.DefaultChannels;
    public const int OutputBitsPerSample = AudioStreamConfig.DefaultBitsPerSample;
    public const int DefaultChunkFrames = 960;

    private static readonly TimeSpan ShutdownWaitTimeout = TimeSpan.FromMilliseconds(500);

    private readonly ILogger<FfmpegPipeAudioDecoder> _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly ChildProcessRegistry? _registry = childProcessRegistry as ChildProcessRegistry;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly object _lifecycleLock = new();

    private Process? _process;
    private IDisposable? _trackingHandle;
    private Task? _stdoutLoop;
    private Task? _stderrLoop;
    private CancellationTokenSource? _loopCts;
    private int _disposed;

    internal static IReadOnlyList<string> BuildFfmpegArguments(AudioStreamConfig streamConfig)
    {
        ArgumentNullException.ThrowIfNull(streamConfig);

        if (streamConfig.Codec != AudioCodec.Aac
            || !string.Equals(streamConfig.Framing, AudioStreamConfig.AdtsFraming, StringComparison.OrdinalIgnoreCase))
        {
            throw new NotSupportedException(
                $"FFmpeg audio decoder only supports AAC with ADTS framing (got codec '{streamConfig.Codec}', framing '{streamConfig.Framing}').");
        }

        return
        [
            "-hide_banner",
            "-loglevel", "error",
            "-fflags", "nobuffer",
            "-flags", "low_delay",
            "-probesize", "32",
            "-analyzeduration", "0",
            "-f", "aac",
            "-i", "pipe:0",
            "-vn",
            "-sn",
            "-dn",
            "-f", "s16le",
            "-acodec", "pcm_s16le",
            "-ar", "48000",
            "-ac", "2",
            "pipe:1",
        ];
    }

    public Task<Result> StartAsync(
        string ffmpegExecutablePath,
        AudioStreamConfig streamConfig,
        Func<DecodedAudioChunk, ValueTask> onAudioDecoded,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(streamConfig);
        ArgumentNullException.ThrowIfNull(onAudioDecoded);

        if (Volatile.Read(ref _disposed) != 0)
        {
            return Task.FromResult(Result.Failure(ErrorCode.Cancelled, "Mirror audio decoder has been disposed."));
        }

        if (string.IsNullOrWhiteSpace(ffmpegExecutablePath)
            || ffmpegExecutablePath.Contains('\0', StringComparison.Ordinal)
            || !Path.IsPathFullyQualified(ffmpegExecutablePath)
            || !File.Exists(ffmpegExecutablePath))
        {
            return Task.FromResult(Result.Failure(ErrorCode.ToolNotFound, "Fully-qualified FFmpeg executable path was not found."));
        }

        if (!streamConfig.Available
            || streamConfig.Codec != AudioCodec.Aac
            || !string.Equals(streamConfig.Framing, AudioStreamConfig.AdtsFraming, StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(
                Result.Failure(ErrorCode.ValidationFailed, "Audio decoder requires an available AAC ADTS stream configuration."));
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromResult(Result.Failure(ErrorCode.Cancelled, "Mirror audio decoder start cancelled."));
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

        foreach (var arg in BuildFfmpegArguments(streamConfig))
        {
            psi.ArgumentList.Add(arg);
        }

        lock (_lifecycleLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return Task.FromResult(Result.Failure(ErrorCode.Cancelled, "Mirror audio decoder has been disposed."));
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromResult(Result.Failure(ErrorCode.Cancelled, "Mirror audio decoder start cancelled."));
            }

            if (_process is not null)
            {
                return Task.FromResult(Result.Failure(ErrorCode.OperationConflict, "Audio decoder is already running."));
            }

            var proc = new Process { StartInfo = psi };
            try
            {
                if (!proc.Start())
                {
                    proc.Dispose();
                    return Task.FromResult(Result.Failure(ErrorCode.ToolStartFailed, "Could not start FFmpeg audio decoder process."));
                }
            }
            catch (Exception ex)
            {
                proc.Dispose();
                return Task.FromResult(
                    Result.Failure(ErrorCode.ToolStartFailed, $"Could not start FFmpeg audio decoder process: {SanitizeAndRedact(ex.Message)}"));
            }

            var loopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var loopToken = loopCts.Token;

            _process = proc;
            _loopCts = loopCts;
            _trackingHandle = _registry?.Track(
                proc,
                Path.GetFileName(ffmpegExecutablePath),
                $"ffmpeg-audio-decoder ({streamConfig.Codec})",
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

                        _logger.LogDebug("FFmpeg audio decoder stderr: {Line}", SanitizeAndRedact(line));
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
                    await ReadPcmStreamAsync(
                        proc.StandardOutput.BaseStream,
                        OutputSampleRateHz,
                        OutputChannels,
                        OutputBitsPerSample,
                        onAudioDecoded,
                        loopToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    if (!loopToken.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
                    {
                        _logger.LogDebug(
                            "FFmpeg audio decoder stdout loop exited with error ({ExceptionType}: {Reason}).",
                            ex.GetType().Name,
                            SanitizeAndRedact(ex.Message));
                    }
                }
            }, CancellationToken.None);
        }

        return Task.FromResult(Result.Success());
    }

    public async Task<Result> FeedEncodedPacketAsync(ReadOnlyMemory<byte> encodedBytes, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return Result.Failure(ErrorCode.Cancelled, "Mirror audio decoder is not active.");
        }

        var proc = Volatile.Read(ref _process);
        var loopCts = Volatile.Read(ref _loopCts);
        if (proc is null || loopCts is null)
        {
            return Result.Failure(ErrorCode.Cancelled, "Mirror audio decoder is not active.");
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
                return Result.Failure(ErrorCode.Cancelled, "Mirror audio decoder is not active.");
            }

            if (proc.HasExited)
            {
                return Result.Failure(ErrorCode.CommandFailed, $"FFmpeg audio decoder exited with code {proc.ExitCode}.");
            }

            await proc.StandardInput.BaseStream.WriteAsync(encodedBytes, linkedCts.Token).ConfigureAwait(false);
            await proc.StandardInput.BaseStream.FlushAsync(linkedCts.Token).ConfigureAwait(false);
            return Result.Success();
        }
        catch (OperationCanceledException)
        {
            return Result.Failure(ErrorCode.Cancelled, "Audio decoder feed cancelled.");
        }
        catch (ObjectDisposedException)
        {
            return Result.Failure(ErrorCode.Cancelled, "Mirror audio decoder has been disposed.");
        }
        catch (InvalidOperationException ex)
        {
            return Result.Failure(ErrorCode.CommandFailed, $"FFmpeg audio decoder process unavailable: {SanitizeAndRedact(ex.Message)}");
        }
        catch (IOException ex)
        {
            return Result.Failure(ErrorCode.ConnectionRefused, $"FFmpeg audio decoder pipe closed: {SanitizeAndRedact(ex.Message)}");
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
    /// Reads continuous interleaved PCM bytes from <paramref name="stdout"/> and emits
    /// frame-aligned <see cref="DecodedAudioChunk"/> slices without splitting multi-byte sample frames
    /// across arbitrary pipe read boundaries.
    /// Exposed as public static for deterministic unit testing without spawning an FFmpeg binary.
    /// </summary>
    public static async Task ReadPcmStreamAsync(
        Stream stdout,
        int sampleRateHz,
        int channels,
        int bitsPerSample,
        Func<DecodedAudioChunk, ValueTask> onAudioDecoded,
        CancellationToken cancellationToken,
        int chunkFrames = DefaultChunkFrames)
    {
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(onAudioDecoded);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(sampleRateHz, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(channels, 0);
        if (bitsPerSample is not (8 or 16 or 24 or 32))
        {
            throw new ArgumentOutOfRangeException(nameof(bitsPerSample), bitsPerSample, "PCM bit depth must be 8, 16, 24, or 32.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(chunkFrames, 0);

        var frameAlignment = checked(channels * (bitsPerSample / 8));
        var bufferSize = checked(chunkFrames * frameAlignment);
        var buffer = new byte[bufferSize];
        var carriedCount = 0;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var read = await stdout.ReadAsync(buffer.AsMemory(carriedCount), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                var totalBytes = carriedCount + read;
                if (totalBytes < frameAlignment)
                {
                    carriedCount = totalBytes;
                    continue;
                }

                var alignedBytes = (totalBytes / frameAlignment) * frameAlignment;
                var slice = new byte[alignedBytes];
                Buffer.BlockCopy(buffer, 0, slice, 0, alignedBytes);

                await onAudioDecoded(new DecodedAudioChunk(sampleRateHz, channels, bitsPerSample, slice)).ConfigureAwait(false);

                var remainder = totalBytes - alignedBytes;
                if (remainder > 0)
                {
                    Buffer.BlockCopy(buffer, alignedBytes, buffer, 0, remainder);
                }

                carriedCount = remainder;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Exit cleanly when cancelled.
        }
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

public sealed class FfmpegPipeAudioDecoderFactory(
    ILoggerFactory loggerFactory,
    IChildProcessRegistry? childProcessRegistry = null) : IMirrorAudioDecoderFactory
{
    private readonly ILoggerFactory _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
    private readonly IChildProcessRegistry? _childProcessRegistry = childProcessRegistry;

    public IMirrorAudioDecoder Create() =>
        new FfmpegPipeAudioDecoder(
            _loggerFactory.CreateLogger<FfmpegPipeAudioDecoder>(),
            _childProcessRegistry);
}
