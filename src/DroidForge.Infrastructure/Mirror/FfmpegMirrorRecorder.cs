using System.Diagnostics;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Results;
using DroidForge.Infrastructure.Processes;
using Microsoft.Extensions.Logging;

namespace DroidForge.Infrastructure.Mirror;

/// <summary>
/// Out-of-process FFmpeg muxer converting live Annex-B H.264/H.265 mirror packets into
/// fragmented <c>.mp4</c> or Matroska <c>.mkv</c> recordings with zero re-encoding overhead.
/// </summary>
public sealed class FfmpegMirrorRecorder(
    ILogger<FfmpegMirrorRecorder> logger,
    IChildProcessRegistry? childProcessRegistry = null) : IMirrorVideoRecorder
{
    private static readonly TimeSpan GracefulExitTimeout = TimeSpan.FromSeconds(5);

    private readonly ILogger<FfmpegMirrorRecorder> _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly ChildProcessRegistry? _registry = childProcessRegistry as ChildProcessRegistry;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly object _lifecycleLock = new();

    private Process? _process;
    private IDisposable? _trackingHandle;
    private Task? _stderrLoop;
    private CancellationTokenSource? _loopCts;
    private long _bytesWritten;
    private long _packetsWritten;
    private string? _outputFilePath;
    private bool _disposed;

    public bool IsRecording
    {
        get
        {
            lock (_lifecycleLock)
            {
                return _process is { HasExited: false };
            }
        }
    }

    public string? OutputFilePath => _outputFilePath;

    public long BytesWritten => Volatile.Read(ref _bytesWritten);

    public long PacketsWritten => Volatile.Read(ref _packetsWritten);

    internal static IReadOnlyList<string> BuildFfmpegArguments(string inputFormat, string outputFilePath)
    {
        var ext = Path.GetExtension(outputFilePath);
        var isMkv = string.Equals(ext, ".mkv", StringComparison.OrdinalIgnoreCase);
        var args = new List<string>
        {
            "-hide_banner",
            "-loglevel", "error",
            "-use_wallclock_as_timestamps", "1",
            "-fflags", "+genpts",
            "-f", inputFormat,
            "-i", "pipe:0",
            "-c:v", "copy",
        };

        if (isMkv)
        {
            args.Add("-f");
            args.Add("matroska");
        }
        else
        {
            args.Add("-f");
            args.Add("mp4");
            args.Add("-movflags");
            args.Add("+frag_keyframe+empty_moov+default_base_moof");
        }

        args.Add("-y");
        args.Add(outputFilePath);
        return args;
    }

    public Task<Result> StartAsync(
        string ffmpegExecutablePath,
        string codec,
        string outputFilePath,
        CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return Task.FromResult(Result.Failure(ErrorCode.Cancelled, "Mirror recorder has been disposed."));
        }

        if (string.IsNullOrWhiteSpace(ffmpegExecutablePath)
            || !Path.IsPathFullyQualified(ffmpegExecutablePath)
            || !File.Exists(ffmpegExecutablePath))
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
            return Task.FromResult(Result.Failure(ErrorCode.ValidationFailed, "Mirror recorder supports 'h264' or 'h265' codecs."));
        }

        if (string.IsNullOrWhiteSpace(outputFilePath)
            || outputFilePath.Contains('\0', StringComparison.Ordinal)
            || !Path.IsPathFullyQualified(outputFilePath))
        {
            return Task.FromResult(Result.Failure(ErrorCode.ValidationFailed, "Provide a valid, fully-qualified destination file path."));
        }

        var ext = Path.GetExtension(outputFilePath);
        if (!string.Equals(ext, ".mp4", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(ext, ".mkv", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(Result.Failure(ErrorCode.ValidationFailed, "Mirror recordings support .mp4 or .mkv output files."));
        }

        var parentDir = Path.GetDirectoryName(outputFilePath);
        if (string.IsNullOrWhiteSpace(parentDir))
        {
            return Task.FromResult(Result.Failure(ErrorCode.ValidationFailed, "Invalid recording destination folder."));
        }

        Directory.CreateDirectory(parentDir);

        lock (_lifecycleLock)
        {
            if (_process is not null)
            {
                return Task.FromResult(Result.Failure(ErrorCode.OperationConflict, "A mirror recording is already in progress."));
            }

            var psi = new ProcessStartInfo
            {
                FileName = ffmpegExecutablePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = false,
                RedirectStandardError = true,
            };

            foreach (var arg in BuildFfmpegArguments(inputFormat, outputFilePath))
            {
                psi.ArgumentList.Add(arg);
            }

            var proc = new Process { StartInfo = psi };
            if (!proc.Start())
            {
                proc.Dispose();
                return Task.FromResult(Result.Failure(ErrorCode.ToolStartFailed, "Could not start FFmpeg mirror recorder process."));
            }

            _process = proc;
            _outputFilePath = outputFilePath;
            Volatile.Write(ref _bytesWritten, 0);
            Volatile.Write(ref _packetsWritten, 0);
            _trackingHandle = _registry?.Track(
                proc,
                Path.GetFileName(ffmpegExecutablePath),
                $"ffmpeg-mirror-recorder ({codec})",
                killEntireProcessTree: true);
            _loopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var loopToken = _loopCts.Token;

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

                        _logger.LogDebug("FFmpeg recorder stderr: {Line}", line);
                    }
                }
                catch
                {
                }
            }, CancellationToken.None);
        }

        return Task.FromResult(Result.Success());
    }

    public async Task<Result> FeedEncodedPacketAsync(ReadOnlyMemory<byte> encodedBytes, CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return Result.Failure(ErrorCode.Cancelled, "Mirror recorder has been disposed.");
        }

        if (encodedBytes.IsEmpty)
        {
            return Result.Success();
        }

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Process? proc;
            lock (_lifecycleLock)
            {
                proc = _process;
            }

            if (proc is null || proc.HasExited)
            {
                return Result.Failure(ErrorCode.CommandFailed, "FFmpeg mirror recorder process is not active.");
            }

            await proc.StandardInput.BaseStream.WriteAsync(encodedBytes, cancellationToken).ConfigureAwait(false);
            await proc.StandardInput.BaseStream.FlushAsync(cancellationToken).ConfigureAwait(false);
            Interlocked.Add(ref _bytesWritten, encodedBytes.Length);
            Interlocked.Increment(ref _packetsWritten);
            return Result.Success();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Result.Failure(ErrorCode.Cancelled, "Mirror recording packet write cancelled.");
        }
        catch (Exception ex)
        {
            return Result.Failure(ErrorCode.CommandFailed, $"Failed writing packet to FFmpeg recorder: {ex.Message}");
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<Result<MirrorRecordingResult>> StopAsync(CancellationToken cancellationToken = default)
    {
        Process? proc;
        IDisposable? tracker;
        CancellationTokenSource? cts;
        Task? stderrTask;
        string? outPath;

        lock (_lifecycleLock)
        {
            proc = _process;
            tracker = _trackingHandle;
            cts = _loopCts;
            stderrTask = _stderrLoop;
            outPath = _outputFilePath;

            _process = null;
            _trackingHandle = null;
            _loopCts = null;
            _stderrLoop = null;
        }

        if (proc is null || string.IsNullOrWhiteSpace(outPath))
        {
            return Result<MirrorRecordingResult>.Failure(ErrorCode.Cancelled, "No active mirror recording.");
        }

        await _writeGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            try
            {
                proc.StandardInput.Close();
            }
            catch
            {
            }
        }
        finally
        {
            _writeGate.Release();
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(GracefulExitTimeout);
            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch
            {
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

            if (cts is not null)
            {
                try { await cts.CancelAsync().ConfigureAwait(false); } catch { }
            }

            if (stderrTask is not null)
            {
                try { await stderrTask.WaitAsync(TimeSpan.FromMilliseconds(300)).ConfigureAwait(false); } catch { }
            }
        }
        finally
        {
            cts?.Dispose();
            tracker?.Dispose();
            proc.Dispose();
        }

        var fileSize = File.Exists(outPath) ? new FileInfo(outPath).Length : 0L;
        var packets = Volatile.Read(ref _packetsWritten);
        return Result<MirrorRecordingResult>.Success(new MirrorRecordingResult(outPath, fileSize, packets));
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        _writeGate.Dispose();
    }
}

public sealed class FfmpegMirrorRecorderFactory(
    ILoggerFactory loggerFactory,
    IChildProcessRegistry? childProcessRegistry = null) : IMirrorVideoRecorderFactory
{
    private readonly ILoggerFactory _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
    private readonly IChildProcessRegistry? _childProcessRegistry = childProcessRegistry;

    public IMirrorVideoRecorder Create() =>
        new FfmpegMirrorRecorder(_loggerFactory.CreateLogger<FfmpegMirrorRecorder>(), _childProcessRegistry);
}
