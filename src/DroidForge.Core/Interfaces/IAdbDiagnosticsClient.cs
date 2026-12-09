using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Core.Interfaces;

/// <summary>
/// Allowlisted ADB diagnostics and non-destructive maintenance commands.
/// Uses strict ArgumentList invocations only — never shell intermediaries or arbitrary commands.
/// </summary>
public interface IAdbDiagnosticsClient
{
    /// <summary>Runs <c>adb -s SERIAL logcat -b &lt;buffer&gt; -d -t &lt;maxLines&gt; -v threadtime</c>.</summary>
    Task<Result<string>> CaptureLogcatAsync(
        DeviceSerial serial,
        LogcatBuffer buffer,
        int maxLines = 400,
        CancellationToken cancellationToken = default);

    /// <summary>Runs <c>adb -s SERIAL shell pm trim-caches &lt;sizeToken&gt;</c> (non-destructive app cache trim).</summary>
    Task<Result<string>> TrimAppCachesAsync(
        DeviceSerial serial,
        string targetSizeToken = "256M",
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Continuously streams <c>adb -s SERIAL logcat -b &lt;buffer&gt; -T &lt;tailLines&gt; -v threadtime</c>
    /// until <paramref name="cancellationToken"/> is cancelled or the device disconnects.
    /// </summary>
    Task<Result> StreamLogcatAsync(
        DeviceSerial serial,
        LogcatBuffer buffer,
        int tailLines,
        Action<string> onLine,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result.Failure(Enums.ErrorCode.CommandFailed, "StreamLogcatAsync is not implemented by this diagnostics client."));

    /// <summary>Runs read-only <c>adb -s SERIAL shell dumpsys meminfo</c> and parses RAM &amp; top process PSS metrics.</summary>
    Task<Result<MemoryDiagnosticsSummary>> GetMemoryDiagnosticsAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<MemoryDiagnosticsSummary>.Failure(
            Enums.ErrorCode.CommandFailed,
            "GetMemoryDiagnosticsAsync is not implemented by this diagnostics client."));
}
