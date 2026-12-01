using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using Microsoft.Extensions.Logging;

namespace DroidForge.Infrastructure.Processes;

/// <summary>
/// Executes external binaries safely using <see cref="ProcessStartInfo.ArgumentList"/> without shell interpolation,
/// supports real-time line streaming (including <c>\r</c> progress updates), sensitive BOM-free UTF-8 stdin delivery,
/// raw binary stdout capture, bounded stream draining, timeouts/cancellation, and <see cref="ChildProcessRegistry"/> tracking.
/// </summary>
public sealed class SafeProcessRunner(
    ILogger<SafeProcessRunner> logger,
    IChildProcessRegistry? childProcessRegistry = null) : IProcessRunner
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly HashSet<string> DisallowedShells = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd",
        "cmd.exe",
        "powershell",
        "powershell.exe",
        "pwsh",
        "pwsh.exe",
        "sh",
        "bash",
        "zsh",
    };

    private readonly ChildProcessRegistry? _registry = childProcessRegistry as ChildProcessRegistry;

    public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default) =>
        RunTextCoreAsync(request, handlers: null, cancellationToken);

    public Task<ProcessResult> RunStreamingAsync(
        ProcessRequest request,
        ProcessStreamHandlers handlers,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handlers);
        return RunTextCoreAsync(request, handlers, cancellationToken);
    }

    public async Task<BinaryProcessResult> RunBinaryAsync(
        ProcessRequest request,
        CancellationToken cancellationToken = default)
    {
        using var ms = new MemoryStream();
        var result = await RunBinaryToStreamAsync(request, ms, cancellationToken).ConfigureAwait(false);
        return result with { StandardOutputBytes = ms.ToArray() };
    }

    public async Task<BinaryProcessResult> RunBinaryToStreamAsync(
        ProcessRequest request,
        Stream destination,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(destination);

        var validationError = ValidateRequest(request, out var executableBaseName);
        if (validationError is not null)
        {
            return new BinaryProcessResult
            {
                StartFailed = true,
                StartError = validationError,
            };
        }

        var startInfo = BuildStartInfo(request, redirectStdoutAsText: false);
        using var process = new Process { StartInfo = startInfo };
        var stopwatch = Stopwatch.StartNew();

        var startFailure = TryStartProcess(process, executableBaseName, request, stopwatch);
        if (startFailure is not null)
        {
            return new BinaryProcessResult
            {
                StartFailed = true,
                AccessDenied = startFailure.AccessDenied,
                StartError = startFailure.StartError,
                Duration = startFailure.Duration,
            };
        }

        using var tracked = _registry?.Track(
            process,
            executableBaseName,
            request.LogDescription ?? "binary-command",
            request.KillEntireProcessTree);

        var maxBytes = Math.Max(1024, request.MaxOutputBytes);
        var maxErrChars = Math.Max(1024, request.MaxOutputChars);

        var stdinTask = WriteStandardInputAsync(process, request.StandardInputText);
        var stdoutTask = ReadBinaryBoundedAsync(process.StandardOutput.BaseStream, destination, maxBytes);
        var stderrTask = ReadTextBoundedAsync(process.StandardError, maxErrChars, null, false, ProcessStreamHandlers.DefaultMaxLineLength);

        var (timedOut, cancelled) = await WaitForExitWithTimeoutAsync(process, request, executableBaseName, cancellationToken)
            .ConfigureAwait(false);

        await SafeAwaitTaskAsync(stdinTask).ConfigureAwait(false);
        var (bytesCaptured, stdoutTruncated) = await SafeAwaitBinaryStreamAsync(stdoutTask).ConfigureAwait(false);
        var (stderr, stderrTruncated) = await SafeAwaitTextStreamAsync(stderrTask).ConfigureAwait(false);
        stopwatch.Stop();

        var exitCode = TryReadExitCode(process, timedOut, cancelled);

        logger.LogDebug(
            "Binary process {Executable} ({Description}) finished: ExitCode={ExitCode}, Bytes={Bytes}, Truncated={Truncated}, TimedOut={TimedOut}, Cancelled={Cancelled}, DurationMs={DurationMs}",
            executableBaseName,
            request.LogDescription ?? "binary-command",
            exitCode,
            bytesCaptured,
            stdoutTruncated,
            timedOut,
            cancelled,
            stopwatch.Elapsed.TotalMilliseconds);

        return new BinaryProcessResult
        {
            ExitCode = exitCode,
            BytesCaptured = bytesCaptured,
            StandardOutputTruncated = stdoutTruncated,
            StandardError = stderr,
            StandardErrorTruncated = stderrTruncated,
            Duration = stopwatch.Elapsed,
            TimedOut = timedOut,
            Cancelled = cancelled,
        };
    }

    private async Task<ProcessResult> RunTextCoreAsync(
        ProcessRequest request,
        ProcessStreamHandlers? handlers,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var validationError = ValidateRequest(request, out var executableBaseName);
        if (validationError is not null)
        {
            return new ProcessResult
            {
                StartFailed = true,
                StartError = validationError,
            };
        }

        var startInfo = BuildStartInfo(request, redirectStdoutAsText: true);
        using var process = new Process { StartInfo = startInfo };
        var stopwatch = Stopwatch.StartNew();

        var startFailure = TryStartProcess(process, executableBaseName, request, stopwatch);
        if (startFailure is not null)
        {
            return startFailure;
        }

        using var tracked = _registry?.Track(
            process,
            executableBaseName,
            request.LogDescription ?? "command",
            request.KillEntireProcessTree);

        var maxChars = Math.Max(1024, request.MaxOutputChars);
        var maxLineLen = Math.Max(256, handlers?.MaxLineLength ?? ProcessStreamHandlers.DefaultMaxLineLength);
        var splitOnCr = handlers?.SplitOnCarriageReturn ?? false;

        var stdinTask = WriteStandardInputAsync(process, request.StandardInputText);
        var stdoutTask = ReadTextBoundedAsync(process.StandardOutput, maxChars, handlers?.OnStdoutLine, splitOnCr, maxLineLen);
        var stderrTask = ReadTextBoundedAsync(process.StandardError, maxChars, handlers?.OnStderrLine, splitOnCr, maxLineLen);

        var (timedOut, cancelled) = await WaitForExitWithTimeoutAsync(process, request, executableBaseName, cancellationToken)
            .ConfigureAwait(false);

        await SafeAwaitTaskAsync(stdinTask).ConfigureAwait(false);
        var (stdout, stdoutTruncated) = await SafeAwaitTextStreamAsync(stdoutTask).ConfigureAwait(false);
        var (stderr, stderrTruncated) = await SafeAwaitTextStreamAsync(stderrTask).ConfigureAwait(false);
        stopwatch.Stop();

        var exitCode = TryReadExitCode(process, timedOut, cancelled);

        logger.LogDebug(
            "Process {Executable} ({Description}) finished: ExitCode={ExitCode}, TimedOut={TimedOut}, Cancelled={Cancelled}, DurationMs={DurationMs}",
            executableBaseName,
            request.LogDescription ?? "command",
            exitCode,
            timedOut,
            cancelled,
            stopwatch.Elapsed.TotalMilliseconds);

        return new ProcessResult
        {
            ExitCode = exitCode,
            StandardOutput = stdout,
            StandardError = stderr,
            StandardOutputTruncated = stdoutTruncated,
            StandardErrorTruncated = stderrTruncated,
            Duration = stopwatch.Elapsed,
            TimedOut = timedOut,
            Cancelled = cancelled,
        };
    }

    private static string? ValidateRequest(ProcessRequest request, out string executableBaseName)
    {
        executableBaseName = string.Empty;

        if (string.IsNullOrWhiteSpace(request.FileName)
            || request.FileName.Contains('\0', StringComparison.Ordinal)
            || !Path.IsPathFullyQualified(request.FileName))
        {
            return "Executable path must be a non-empty, fully qualified path.";
        }

        executableBaseName = Path.GetFileName(request.FileName);
        if (DisallowedShells.Contains(executableBaseName))
        {
            return $"Executing shell intermediary '{executableBaseName}' is prohibited by security policy.";
        }

        foreach (var arg in request.Arguments)
        {
            if (arg is null || arg.Contains('\0', StringComparison.Ordinal))
            {
                return "Process arguments must not be null or contain NUL characters.";
            }
        }

        if (request.StandardInputText is not null && request.StandardInputText.Contains('\0', StringComparison.Ordinal))
        {
            return "Standard input text must not contain NUL characters.";
        }

        return null;
    }

    private static ProcessStartInfo BuildStartInfo(ProcessRequest request, bool redirectStdoutAsText)
    {
        var workingDir = request.WorkingDirectory;
        if (string.IsNullOrWhiteSpace(workingDir))
        {
            workingDir = Path.GetDirectoryName(request.FileName);
        }

        if (string.IsNullOrWhiteSpace(workingDir) || !Directory.Exists(workingDir))
        {
            workingDir = AppContext.BaseDirectory;
        }

        var redirectStdin = request.StandardInputText is not null;
        var startInfo = new ProcessStartInfo
        {
            FileName = request.FileName,
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = redirectStdin,
            StandardErrorEncoding = Utf8NoBom,
        };

        if (redirectStdoutAsText)
        {
            startInfo.StandardOutputEncoding = Utf8NoBom;
        }

        if (redirectStdin)
        {
            startInfo.StandardInputEncoding = Utf8NoBom;
        }

        foreach (var argument in request.Arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (request.Environment is not null)
        {
            foreach (var kvp in request.Environment)
            {
                startInfo.Environment[kvp.Key] = kvp.Value;
            }
        }

        return startInfo;
    }

    private ProcessResult? TryStartProcess(
        Process process,
        string executableBaseName,
        ProcessRequest request,
        Stopwatch stopwatch)
    {
        try
        {
            if (!process.Start())
            {
                return new ProcessResult
                {
                    StartFailed = true,
                    StartError = "Process failed to start.",
                    Duration = stopwatch.Elapsed,
                };
            }

            return null;
        }
        catch (Win32Exception ex)
        {
            var accessDenied = ex.NativeErrorCode is 5 or 13;
            logger.LogWarning(
                "Failed to start process {Executable} ({Description}): {Message} (Code={NativeErrorCode})",
                executableBaseName,
                request.LogDescription ?? "command",
                ex.Message,
                ex.NativeErrorCode);

            return new ProcessResult
            {
                StartFailed = true,
                AccessDenied = accessDenied,
                StartError = ex.Message,
                Duration = stopwatch.Elapsed,
            };
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unexpected error starting process {Executable}.", executableBaseName);
            return new ProcessResult
            {
                StartFailed = true,
                StartError = ex.Message,
                Duration = stopwatch.Elapsed,
            };
        }
    }

    private async Task<(bool TimedOut, bool Cancelled)> WaitForExitWithTimeoutAsync(
        Process process,
        ProcessRequest request,
        string executableBaseName,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = new CancellationTokenSource();
        if (request.Timeout > TimeSpan.Zero && request.Timeout != Timeout.InfiniteTimeSpan)
        {
            timeoutCts.CancelAfter(request.Timeout);
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        var timedOut = false;
        var cancelled = false;

        try
        {
            await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            cancelled = cancellationToken.IsCancellationRequested;
            timedOut = !cancelled && timeoutCts.IsCancellationRequested;
            TryKill(process, request.KillEntireProcessTree, executableBaseName);
        }

        return (timedOut, cancelled);
    }

    private static int? TryReadExitCode(Process process, bool timedOut, bool cancelled)
    {
        if (timedOut || cancelled)
        {
            return null;
        }

        try
        {
            return process.ExitCode;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static async Task WriteStandardInputAsync(Process process, string? inputText)
    {
        if (inputText is null)
        {
            return;
        }

        try
        {
            await process.StandardInput.WriteAsync(inputText).ConfigureAwait(false);
            await process.StandardInput.FlushAsync().ConfigureAwait(false);
        }
        catch (IOException)
        {
            // Child process exited before reading all of stdin (expected for immediate failures).
        }
        catch (ObjectDisposedException)
        {
            // Stream already closed.
        }
        finally
        {
            try
            {
                process.StandardInput.Close();
            }
            catch
            {
                // Ignore close errors on already-terminated processes.
            }
        }
    }

    private void TryKill(Process process, bool entireTree, string executableBaseName)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireTree);
            }
        }
        catch (InvalidOperationException)
        {
            // Already exited.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Error while terminating process {Executable}.", executableBaseName);
        }
    }

    private static async Task<(string Content, bool Truncated)> ReadTextBoundedAsync(
        StreamReader reader,
        int maxChars,
        Action<string>? onLine,
        bool splitOnCarriageReturn,
        int maxLineLength)
    {
        var sb = new StringBuilder(Math.Min(maxChars, 4096));
        var lineBuffer = onLine is null ? null : new StringBuilder(Math.Min(maxLineLength, 256));
        var buffer = new char[4096];
        var truncated = false;
        var lastWasCr = false;

        while (true)
        {
            var read = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            if (!truncated)
            {
                var remaining = maxChars - sb.Length;
                if (read <= remaining)
                {
                    sb.Append(buffer, 0, read);
                }
                else
                {
                    if (remaining > 0)
                    {
                        sb.Append(buffer, 0, remaining);
                    }

                    truncated = true;
                }
            }

            if (onLine is not null && lineBuffer is not null)
            {
                for (var i = 0; i < read; i++)
                {
                    var ch = buffer[i];
                    if (ch == '\n')
                    {
                        if (lastWasCr && splitOnCarriageReturn)
                        {
                            // Already flushed on preceding '\r' of a "\r\n" pair.
                            lastWasCr = false;
                            continue;
                        }

                        lastWasCr = false;
                        FlushStreamingLine(lineBuffer, onLine);
                    }
                    else if (ch == '\r')
                    {
                        var wasCr = lastWasCr;
                        lastWasCr = true;
                        if (splitOnCarriageReturn && !(wasCr && lineBuffer.Length == 0))
                        {
                            FlushStreamingLine(lineBuffer, onLine);
                        }
                    }
                    else
                    {
                        if (lastWasCr && !splitOnCarriageReturn)
                        {
                            // Standalone '\r' followed by non-'\n' when not splitting on CR: keep CR semantics or treat as overwrite.
                            lastWasCr = false;
                        }
                        else
                        {
                            lastWasCr = false;
                        }

                        lineBuffer.Append(ch);
                        if (lineBuffer.Length >= maxLineLength)
                        {
                            FlushStreamingLine(lineBuffer, onLine);
                        }
                    }
                }
            }
            // Keep reading and discarding when truncated so the child process pipe never blocks.
        }

        if (onLine is not null && lineBuffer is not null && lineBuffer.Length > 0)
        {
            FlushStreamingLine(lineBuffer, onLine);
        }

        return (sb.ToString(), truncated);
    }

    private static void FlushStreamingLine(StringBuilder lineBuffer, Action<string> onLine)
    {
        var line = lineBuffer.ToString();
        lineBuffer.Clear();
        try
        {
            onLine(line);
        }
        catch
        {
            // Never allow a faulty subscriber callback to interrupt pipe draining and deadlock the child process.
        }
    }

    private static async Task<(long BytesCaptured, bool Truncated)> ReadBinaryBoundedAsync(
        Stream source,
        Stream destination,
        int maxBytes)
    {
        var buffer = new byte[16 * 1024];
        long captured = 0;
        var truncated = false;

        while (true)
        {
            var read = await source.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            if (!truncated)
            {
                var remaining = maxBytes - captured;
                if (read <= remaining)
                {
                    await destination.WriteAsync(buffer.AsMemory(0, read)).ConfigureAwait(false);
                    captured += read;
                }
                else
                {
                    if (remaining > 0)
                    {
                        await destination.WriteAsync(buffer.AsMemory(0, (int)remaining)).ConfigureAwait(false);
                        captured += remaining;
                    }

                    truncated = true;
                }
            }
            // Keep draining beyond cap so the child process stdout pipe never deadlocks.
        }

        return (captured, truncated);
    }

    private static async Task SafeAwaitTaskAsync(Task task)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort drain completion.
        }
    }

    private static async Task<(string Content, bool Truncated)> SafeAwaitTextStreamAsync(
        Task<(string Content, bool Truncated)> streamTask)
    {
        try
        {
            return await streamTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
            return (string.Empty, false);
        }
    }

    private static async Task<(long BytesCaptured, bool Truncated)> SafeAwaitBinaryStreamAsync(
        Task<(long BytesCaptured, bool Truncated)> streamTask)
    {
        try
        {
            return await streamTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
            return (0, false);
        }
    }
}
