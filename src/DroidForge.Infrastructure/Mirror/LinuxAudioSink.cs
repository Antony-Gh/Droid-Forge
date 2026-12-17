using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Results;
using DroidForge.Infrastructure.Processes;
using DroidForge.Infrastructure.Security;
using Microsoft.Extensions.Logging;

namespace DroidForge.Infrastructure.Mirror;

/// <summary>
/// Linux PCM audio output sink that prefers <c>libpulse-simple.so.0</c> (PulseAudio and PipeWire's
/// <c>pipewire-pulse</c> compatibility layer), falls back to strictly allowlisted CLI players
/// (<c>pw-cat</c>, <c>pacat</c>, <c>aplay</c>) tracked via <see cref="ChildProcessRegistry"/>,
/// and fails cleanly without crashing when no daemon/device is available.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxAudioSink(
    ILogger<LinuxAudioSink> logger,
    IChildProcessRegistry? childProcessRegistry = null,
    IReadOnlyList<string>? cliPlayerCandidates = null) : IMirrorAudioSink
{
    private const int PaSampleS16Le = 3;
    private const int PaStreamPlayback = 1;

    private static readonly TimeSpan ShutdownWaitTimeout = TimeSpan.FromMilliseconds(500);
    private static readonly string[] DefaultCliPlayerCandidates =
    [
        "/usr/bin/pw-cat",
        "/usr/bin/pacat",
        "/usr/bin/aplay",
    ];

    private readonly ILogger<LinuxAudioSink> _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly ChildProcessRegistry? _registry = childProcessRegistry as ChildProcessRegistry;
    private readonly IReadOnlyList<string> _cliPlayerCandidates = cliPlayerCandidates ?? DefaultCliPlayerCandidates;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly Lock _lifecycleLock = new();

    private nint _paSimple;
    private Process? _cliProcess;
    private IDisposable? _trackingHandle;
    private CancellationTokenSource? _stderrCts;
    private Task? _stderrLoop;
    private Task? _activeStopTask;
    private string? _activeCliName;
    private int _blockAlign;
    private volatile bool _active;
    private int _disposed;

    public bool IsAudioOutputActive => _active;

    public string MechanismDescription
    {
        get
        {
            if (!_active)
            {
                return "Linux Audio (inactive)";
            }

            if (_paSimple != 0)
            {
                return "Linux PulseAudio / PipeWire (libpulse-simple)";
            }

            return !string.IsNullOrWhiteSpace(_activeCliName)
                ? $"Linux Audio CLI ({_activeCliName})"
                : "Linux Audio (inactive)";
        }
    }

    internal static IReadOnlyList<string>? BuildCliPlayerArguments(string executablePath, int sampleRateHz, int channels)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return null;
        }

        var executableName = Path.GetFileNameWithoutExtension(executablePath).ToLowerInvariant();
        var rate = sampleRateHz.ToString(CultureInfo.InvariantCulture);
        var ch = channels.ToString(CultureInfo.InvariantCulture);

        return executableName switch
        {
            "pw-cat" => ["--playback", "--raw", "--rate", rate, "--channels", ch, "--format", "s16", "-"],
            "pacat" => ["--playback", "--raw", $"--rate={rate}", $"--channels={ch}", "--format=s16le", "--latency-msec=80"],
            "aplay" => ["-q", "-t", "raw", "-f", "S16_LE", "-r", rate, "-c", ch, "-"],
            _ => null,
        };
    }

    public Task<Result> StartAsync(
        int sampleRateHz,
        int channels,
        int bitsPerSample,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return Task.FromResult(Result.Failure(ErrorCode.Cancelled, "Linux audio sink has been disposed."));
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromResult(Result.Failure(ErrorCode.Cancelled, "Linux audio sink start cancelled."));
        }

        var formatCheck = MirrorAudioSinkValidation.ValidateFormat(sampleRateHz, channels, bitsPerSample);
        if (!formatCheck.IsSuccess)
        {
            return Task.FromResult(formatCheck);
        }

        lock (_lifecycleLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return Task.FromResult(Result.Failure(ErrorCode.Cancelled, "Linux audio sink has been disposed."));
            }

            if (_active || _paSimple != 0 || _cliProcess is not null)
            {
                return Task.FromResult(Result.Failure(ErrorCode.OperationConflict, "Linux audio sink is already active."));
            }

            var blockAlign = channels * (bitsPerSample / 8);

            if (TryOpenPulseSimple(sampleRateHz, channels, out var paSimple))
            {
                _paSimple = paSimple;
                _activeCliName = null;
                _blockAlign = blockAlign;
                _active = true;
                _logger.LogDebug(
                    "Linux PulseAudio audio sink started ({SampleRate} Hz, {Channels} ch, {BitsPerSample}-bit).",
                    sampleRateHz,
                    channels,
                    bitsPerSample);
                return Task.FromResult(Result.Success());
            }

            if (TryStartCliFallback(sampleRateHz, channels, out var proc, out var cliName, out var trackingHandle, out var stderrCts, out var stderrLoop))
            {
                _cliProcess = proc;
                _activeCliName = cliName;
                _trackingHandle = trackingHandle;
                _stderrCts = stderrCts;
                _stderrLoop = stderrLoop;
                _blockAlign = blockAlign;
                _active = true;
                _logger.LogDebug(
                    "Linux CLI audio fallback ({Player}) started ({SampleRate} Hz, {Channels} ch, {BitsPerSample}-bit).",
                    cliName,
                    sampleRateHz,
                    channels,
                    bitsPerSample);
                return Task.FromResult(Result.Success());
            }

            return Task.FromResult(
                Result.Failure(ErrorCode.ToolNotFound, "No Linux audio output daemon (PulseAudio/PipeWire/ALSA) is available."));
        }
    }

    public async ValueTask<Result> WritePcmAsync(
        ReadOnlyMemory<byte> pcmBytes,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return Result.Failure(ErrorCode.Cancelled, "Linux audio sink has been disposed.");
        }

        if (!_active)
        {
            return Result.Failure(ErrorCode.Cancelled, "Linux audio sink is not active.");
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Result.Failure(ErrorCode.Cancelled, "Linux audio write cancelled.");
        }

        if (pcmBytes.IsEmpty)
        {
            return Result.Success();
        }

        var gateEntered = false;
        try
        {
            await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            gateEntered = true;

            nint paSimple;
            Process? proc;
            string? cliName;
            int blockAlign;
            lock (_lifecycleLock)
            {
                if (Volatile.Read(ref _disposed) != 0 || !_active)
                {
                    return Result.Failure(ErrorCode.Cancelled, "Linux audio sink is not active.");
                }

                paSimple = _paSimple;
                proc = _cliProcess;
                cliName = _activeCliName;
                blockAlign = _blockAlign;
            }

            var chunkCheck = MirrorAudioSinkValidation.ValidatePcmChunk(pcmBytes, blockAlign);
            if (!chunkCheck.IsSuccess)
            {
                return chunkCheck;
            }

            if (paSimple != 0)
            {
                return WritePulseSimple(paSimple, pcmBytes);
            }

            if (proc is not null)
            {
                if (proc.HasExited)
                {
                    return Result.Failure(
                        ErrorCode.CommandFailed,
                        $"Linux audio player '{cliName}' exited with code {proc.ExitCode}.");
                }

                await proc.StandardInput.BaseStream.WriteAsync(pcmBytes, cancellationToken).ConfigureAwait(false);
                await proc.StandardInput.BaseStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                return Result.Success();
            }

            return Result.Failure(ErrorCode.Cancelled, "Linux audio sink is not active.");
        }
        catch (OperationCanceledException)
        {
            return Result.Failure(ErrorCode.Cancelled, "Linux audio write cancelled.");
        }
        catch (ObjectDisposedException)
        {
            return Result.Failure(ErrorCode.Cancelled, "Linux audio sink has been disposed.");
        }
        catch (InvalidOperationException ex)
        {
            return Result.Failure(ErrorCode.CommandFailed, $"Linux audio output process unavailable: {SanitizeAndRedact(ex.Message)}");
        }
        catch (IOException ex)
        {
            return Result.Failure(ErrorCode.ConnectionRefused, $"Linux audio output pipe closed: {SanitizeAndRedact(ex.Message)}");
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return Result.Failure(
                ErrorCode.ToolNotFound,
                "Linux PulseAudio library (libpulse-simple.so.0) is unavailable.",
                SanitizeAndRedact(ex.Message));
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
        }
    }

    public Task StopAsync() => StopCoreAsync(disposing: false);

    public async ValueTask DisposeAsync() => await StopCoreAsync(disposing: true).ConfigureAwait(false);

    private bool TryOpenPulseSimple(int sampleRateHz, int channels, out nint paSimple)
    {
        paSimple = 0;
        var spec = new PaSampleSpec
        {
            Format = PaSampleS16Le,
            Rate = (uint)sampleRateHz,
            Channels = (byte)channels,
        };

        try
        {
            paSimple = pa_simple_new(
                null,
                "DroidForge",
                PaStreamPlayback,
                null,
                "Android Mirror Audio",
                ref spec,
                0,
                0,
                out var paError);

            if (paSimple == 0)
            {
                _logger.LogDebug("pa_simple_new failed to connect (error={PaError}); probing Linux CLI players.", paError);
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _logger.LogDebug("libpulse-simple.so.0 unavailable ({Reason}); probing Linux CLI players.", SanitizeAndRedact(ex.Message));
            paSimple = 0;
            return false;
        }
    }

    private bool TryStartCliFallback(
        int sampleRateHz,
        int channels,
        out Process? startedProcess,
        out string? cliName,
        out IDisposable? trackingHandle,
        out CancellationTokenSource? stderrCts,
        out Task? stderrLoop)
    {
        startedProcess = null;
        cliName = null;
        trackingHandle = null;
        stderrCts = null;
        stderrLoop = null;

        foreach (var candidate in _cliPlayerCandidates)
        {
            if (string.IsNullOrWhiteSpace(candidate)
                || candidate.Contains('\0', StringComparison.Ordinal)
                || !Path.IsPathFullyQualified(candidate)
                || !File.Exists(candidate))
            {
                continue;
            }

            var args = BuildCliPlayerArguments(candidate, sampleRateHz, channels);
            if (args is null)
            {
                continue;
            }

            var workingDir = Path.GetDirectoryName(candidate);
            if (string.IsNullOrWhiteSpace(workingDir) || !Directory.Exists(workingDir))
            {
                workingDir = AppContext.BaseDirectory;
            }

            var psi = new ProcessStartInfo
            {
                FileName = candidate,
                WorkingDirectory = workingDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardError = true,
            };

            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            var proc = new Process { StartInfo = psi };
            try
            {
                if (!proc.Start())
                {
                    proc.Dispose();
                    continue;
                }

                if (proc.HasExited)
                {
                    proc.Dispose();
                    continue;
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(
                    "Linux audio CLI fallback '{Candidate}' failed to start ({ExceptionType}: {Reason}).",
                    LogSanitizer.Sanitize(candidate),
                    ex.GetType().Name,
                    SanitizeAndRedact(ex.Message));
                proc.Dispose();
                continue;
            }

            var name = Path.GetFileName(candidate);
            var cts = new CancellationTokenSource();
            var token = cts.Token;
            var handle = _registry?.Track(proc, name, $"linux-audio-sink ({name})", killEntireProcessTree: true);
            var drainTask = Task.Run(async () =>
            {
                try
                {
                    while (!token.IsCancellationRequested)
                    {
                        var line = await proc.StandardError.ReadLineAsync(token).ConfigureAwait(false);
                        if (line is null)
                        {
                            break;
                        }

                        _logger.LogDebug("Linux audio CLI ({Player}) stderr: {Line}", name, SanitizeAndRedact(line));
                    }
                }
                catch
                {
                }
            }, CancellationToken.None);

            startedProcess = proc;
            cliName = name;
            trackingHandle = handle;
            stderrCts = cts;
            stderrLoop = drainTask;
            return true;
        }

        return false;
    }

    private Result WritePulseSimple(nint paSimple, ReadOnlyMemory<byte> pcmBytes)
    {
        byte[] buffer;
        int offset;
        if (MemoryMarshal.TryGetArray(pcmBytes, out var segment) && segment.Array is not null)
        {
            buffer = segment.Array;
            offset = segment.Offset;
        }
        else
        {
            buffer = pcmBytes.ToArray();
            offset = 0;
        }

        var pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try
        {
            var dataPtr = pin.AddrOfPinnedObject() + offset;
            var writeResult = pa_simple_write(paSimple, dataPtr, (nuint)pcmBytes.Length, out var paError);
            if (writeResult < 0)
            {
                return Result.Failure(ErrorCode.CommandFailed, $"PulseAudio pa_simple_write failed ({paError}).");
            }

            return Result.Success();
        }
        finally
        {
            pin.Free();
        }
    }

    private async Task StopCoreAsync(bool disposing)
    {
        Task? priorStop;
        nint paSimple;
        Process? proc;
        IDisposable? trackingHandle;
        CancellationTokenSource? stderrCts;
        Task? stderrLoop;
        var markDisposedNow = false;
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_lifecycleLock)
        {
            priorStop = _activeStopTask;
            if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                markDisposedNow = true;
            }

            _active = false;
            paSimple = _paSimple;
            _paSimple = 0;

            proc = _cliProcess;
            _cliProcess = null;

            trackingHandle = _trackingHandle;
            _trackingHandle = null;

            stderrCts = _stderrCts;
            _stderrCts = null;

            stderrLoop = _stderrLoop;
            _stderrLoop = null;

            _activeCliName = null;
            _blockAlign = 0;
            _activeStopTask = tcs.Task;
        }

        try
        {
            if (priorStop is not null)
            {
                try
                {
                    await priorStop.ConfigureAwait(false);
                }
                catch
                {
                }
            }

            if (stderrCts is not null)
            {
                try
                {
                    await stderrCts.CancelAsync().ConfigureAwait(false);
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
            catch (ObjectDisposedException)
            {
            }
            catch
            {
            }

            if (paSimple != 0)
            {
                try
                {
                    pa_simple_free(paSimple);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(
                        "pa_simple_free threw during teardown ({ExceptionType}: {Reason}).",
                        ex.GetType().Name,
                        SanitizeAndRedact(ex.Message));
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
                catch (ObjectDisposedException)
                {
                }
            }

            stderrCts?.Dispose();

            if (markDisposedNow)
            {
                _writeGate.Dispose();
            }
        }
        finally
        {
            lock (_lifecycleLock)
            {
                if (ReferenceEquals(_activeStopTask, tcs.Task))
                {
                    _activeStopTask = null;
                }
            }

            tcs.TrySetResult();
        }
    }

    private static string SanitizeAndRedact(string? raw) =>
        LogcatPrivacyRedactor.Redact(LogSanitizer.Sanitize(raw)).RedactedText;

    [StructLayout(LayoutKind.Sequential)]
    private struct PaSampleSpec
    {
        public int Format;
        public uint Rate;
        public byte Channels;
    }

    [DllImport("libpulse-simple.so.0", CharSet = CharSet.Ansi)]
    private static extern nint pa_simple_new(
        string? server,
        string name,
        int dir,
        string? dev,
        string streamName,
        ref PaSampleSpec ss,
        nint map,
        nint attr,
        out int error);

    [DllImport("libpulse-simple.so.0")]
    private static extern int pa_simple_write(
        nint s,
        nint data,
        nuint bytes,
        out int error);

    [DllImport("libpulse-simple.so.0")]
    private static extern void pa_simple_free(nint s);
}
