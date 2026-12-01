using System.Text;
using DroidForge.Core.Models;

namespace DroidForge.Core.Interfaces;

/// <summary>
/// Runs external executables safely (argument lists, timeouts, bounded output, cancellation,
/// real-time line streaming, sensitive stdin delivery, and raw binary stdout capture).
/// </summary>
public interface IProcessRunner
{
    /// <summary>
    /// Runs the process to completion with buffered UTF-8 stdout/stderr capture.
    /// Never throws for process-level failures; they are reported in the result.
    /// </summary>
    Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs the process while streaming stdout and stderr lines/chunks in real time via <paramref name="handlers"/>.
    /// </summary>
    async Task<ProcessResult> RunStreamingAsync(
        ProcessRequest request,
        ProcessStreamHandlers handlers,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handlers);
        var result = await RunAsync(request, cancellationToken).ConfigureAwait(false);
        EmitBufferedLines(result.StandardOutput, handlers.OnStdoutLine, handlers.SplitOnCarriageReturn);
        EmitBufferedLines(result.StandardError, handlers.OnStderrLine, handlers.SplitOnCarriageReturn);
        return result;
    }

    /// <summary>
    /// Runs the process and captures raw binary stdout bytes into memory up to <see cref="ProcessRequest.MaxOutputBytes"/>.
    /// </summary>
    async Task<BinaryProcessResult> RunBinaryAsync(
        ProcessRequest request,
        CancellationToken cancellationToken = default)
    {
        using var ms = new MemoryStream();
        var streamed = await RunBinaryToStreamAsync(request, ms, cancellationToken).ConfigureAwait(false);
        return streamed with { StandardOutputBytes = ms.ToArray() };
    }

    /// <summary>
    /// Runs the process and streams raw binary stdout directly into <paramref name="destination"/>
    /// up to <see cref="ProcessRequest.MaxOutputBytes"/>.
    /// </summary>
    async Task<BinaryProcessResult> RunBinaryToStreamAsync(
        ProcessRequest request,
        Stream destination,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        var textResult = await RunAsync(request, cancellationToken).ConfigureAwait(false);
        var bytes = Encoding.UTF8.GetBytes(textResult.StandardOutput);
        var cap = Math.Max(1024, request.MaxOutputBytes);
        var toWrite = Math.Min(bytes.Length, cap);
        if (toWrite > 0)
        {
            await destination.WriteAsync(bytes.AsMemory(0, toWrite), cancellationToken).ConfigureAwait(false);
        }

        return new BinaryProcessResult
        {
            ExitCode = textResult.ExitCode,
            BytesCaptured = toWrite,
            StandardOutputTruncated = bytes.Length > cap || textResult.StandardOutputTruncated,
            StandardError = textResult.StandardError,
            StandardErrorTruncated = textResult.StandardErrorTruncated,
            Duration = textResult.Duration,
            TimedOut = textResult.TimedOut,
            Cancelled = textResult.Cancelled,
            StartFailed = textResult.StartFailed,
            StartError = textResult.StartError,
            AccessDenied = textResult.AccessDenied,
        };
    }

    private static void EmitBufferedLines(string content, Action<string>? callback, bool splitOnCr)
    {
        if (callback is null || string.IsNullOrEmpty(content))
        {
            return;
        }

        var separators = splitOnCr ? new[] { "\r\n", "\n", "\r" } : new[] { "\r\n", "\n" };
        foreach (var line in content.Split(separators, StringSplitOptions.None))
        {
            if (line.Length > 0)
            {
                callback(line);
            }
        }
    }
}
