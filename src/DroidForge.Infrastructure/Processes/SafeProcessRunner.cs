using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using Microsoft.Extensions.Logging;

namespace DroidForge.Infrastructure.Processes;

/// <summary>
/// Executes external binaries safely using <see cref="ProcessStartInfo.ArgumentList"/> without shell interpolation,
/// drains stdout/stderr asynchronously with bounded buffers to prevent deadlocks, and enforces timeouts/cancellation.
/// </summary>
public sealed class SafeProcessRunner(ILogger<SafeProcessRunner> logger) : IProcessRunner
{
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

    public async Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.FileName)
            || request.FileName.Contains('\0', StringComparison.Ordinal)
            || !Path.IsPathFullyQualified(request.FileName))
        {
            return new ProcessResult
            {
                StartFailed = true,
                StartError = "Executable path must be a non-empty, fully qualified path.",
            };
        }

        var executableBaseName = Path.GetFileName(request.FileName);
        if (DisallowedShells.Contains(executableBaseName))
        {
            return new ProcessResult
            {
                StartFailed = true,
                StartError = $"Executing shell intermediary '{executableBaseName}' is prohibited by security policy.",
            };
        }

        foreach (var arg in request.Arguments)
        {
            if (arg is null || arg.Contains('\0', StringComparison.Ordinal))
            {
                return new ProcessResult
                {
                    StartFailed = true,
                    StartError = "Process arguments must not be null or contain NUL characters.",
                };
            }
        }

        var workingDir = request.WorkingDirectory;
        if (string.IsNullOrWhiteSpace(workingDir))
        {
            workingDir = Path.GetDirectoryName(request.FileName);
        }

        if (string.IsNullOrWhiteSpace(workingDir) || !Directory.Exists(workingDir))
        {
            workingDir = AppContext.BaseDirectory;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = request.FileName,
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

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

        using var process = new Process { StartInfo = startInfo };
        var stopwatch = Stopwatch.StartNew();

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

        var maxChars = Math.Max(1024, request.MaxOutputChars);
        var stdoutTask = ReadBoundedAsync(process.StandardOutput, maxChars);
        var stderrTask = ReadBoundedAsync(process.StandardError, maxChars);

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

        var (stdout, stdoutTruncated) = await SafeAwaitStreamAsync(stdoutTask).ConfigureAwait(false);
        var (stderr, stderrTruncated) = await SafeAwaitStreamAsync(stderrTask).ConfigureAwait(false);
        stopwatch.Stop();

        int? exitCode = null;
        if (!timedOut && !cancelled)
        {
            try
            {
                exitCode = process.ExitCode;
            }
            catch (InvalidOperationException)
            {
                exitCode = null;
            }
        }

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

    private static async Task<(string Content, bool Truncated)> ReadBoundedAsync(StreamReader reader, int maxChars)
    {
        var sb = new StringBuilder(Math.Min(maxChars, 4096));
        var buffer = new char[4096];
        var truncated = false;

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
            // Keep reading and discarding when truncated so the child process pipe never blocks.
        }

        return (sb.ToString(), truncated);
    }

    private static async Task<(string Content, bool Truncated)> SafeAwaitStreamAsync(Task<(string Content, bool Truncated)> streamTask)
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
}
