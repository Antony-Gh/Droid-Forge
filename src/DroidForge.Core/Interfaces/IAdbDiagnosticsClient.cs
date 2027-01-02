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

    /// <summary>Profiles an installed package's PSS heap, CPU share, and network stats over allowlisted ADB dumpsys calls.</summary>
    Task<Result<AppRuntimeProfile>> ProfileAppAsync(
        DeviceSerial serial,
        AndroidPackageName packageName,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<AppRuntimeProfile>.Failure(
            Enums.ErrorCode.CommandFailed,
            "ProfileAppAsync is not implemented by this diagnostics client."));

    /// <summary>Dumps and parses the foreground Android UI Automator view hierarchy safely (with temp-file cleanup).</summary>
    Task<Result<UiHierarchyDumpResult>> DumpUiHierarchyAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<UiHierarchyDumpResult>.Failure(
            Enums.ErrorCode.CommandFailed,
            "DumpUiHierarchyAsync is not implemented by this diagnostics client."));

    /// <summary>Launches an allowlisted deep-link URI (<c>ACTION_VIEW</c>) via ArgumentList-only <c>am start</c>.</summary>
    Task<Result<string>> LaunchDeepLinkAsync(
        DeviceSerial serial,
        string validatedUri,
        AndroidPackageName? targetPackage = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<string>.Failure(
            Enums.ErrorCode.CommandFailed,
            "LaunchDeepLinkAsync is not implemented by this diagnostics client."));

    /// <summary>Injects an explicit touchscreen tap coordinate via allowlisted <c>input tap X Y</c>.</summary>
    Task<Result<string>> InjectTapAsync(
        DeviceSerial serial,
        int x,
        int y,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<string>.Failure(
            Enums.ErrorCode.CommandFailed,
            "InjectTapAsync is not implemented by this diagnostics client."));

    /// <summary>Extracts non-privileged Crash/ANR events from DropBox, exit-info, and crash logcat buffers.</summary>
    Task<Result<CrashAnrDiagnosticsReport>> CaptureCrashAnrDiagnosticsAsync(
        DeviceSerial serial,
        AndroidPackageName? packageName = null,
        bool applyPrivacyRedaction = true,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<CrashAnrDiagnosticsReport>.Failure(
            Enums.ErrorCode.CommandFailed,
            "CaptureCrashAnrDiagnosticsAsync is not implemented by this diagnostics client."));

    /// <summary>Captures per-app rendering &amp; frame-jank percentiles via allowlisted <c>dumpsys gfxinfo &lt;pkg&gt; framestats</c>.</summary>
    Task<Result<FrameJankReport>> CaptureFrameJankAsync(
        DeviceSerial serial,
        AndroidPackageName packageName,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<FrameJankReport>.Failure(
            Enums.ErrorCode.CommandFailed,
            "CaptureFrameJankAsync is not implemented by this diagnostics client."));

    /// <summary>Captures a bounded Android 10+ <c>perfetto</c> trace for an allowlisted preset and pulls it to <paramref name="destinationTracePath"/>.</summary>
    Task<Result<PerfettoTraceResult>> CapturePerfettoTraceAsync(
        DeviceSerial serial,
        PerfettoTracePreset preset,
        int durationSeconds,
        int bufferSizeMb,
        string destinationTracePath,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<PerfettoTraceResult>.Failure(
            Enums.ErrorCode.CommandFailed,
            "CapturePerfettoTraceAsync is not implemented by this diagnostics client."));
}
