using System.Globalization;
using System.Text.RegularExpressions;
using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using DroidForge.Infrastructure.Security;

namespace DroidForge.Infrastructure.Adb;

public sealed partial class AdbDiagnosticsClient(
    IToolRegistry toolRegistry,
    IProcessRunner processRunner,
    ISettingsService settingsService) : IAdbDiagnosticsClient
{
    private static readonly HashSet<string> AllowedCacheTokens = new(StringComparer.Ordinal)
    {
        "128M", "256M", "512M", "1G"
    };

    public async Task<Result<string>> CaptureLogcatAsync(
        DeviceSerial serial,
        LogcatBuffer buffer,
        int maxLines = 400,
        CancellationToken cancellationToken = default)
    {
        var clampedLines = Math.Clamp(maxLines, 25, 5000);
        var bufferName = MapBufferArgument(buffer);

        var exec = await RunAdbAsync(
            ["-s", serial.Value, "logcat", "-b", bufferName, "-d", "-t", clampedLines.ToString(), "-v", "threadtime"],
            $"adb logcat -b {bufferName}",
            cancellationToken).ConfigureAwait(false);

        if (!exec.IsSuccess)
        {
            return Result<string>.Failure(exec.Error);
        }

        if (exec.Value.ExitCode != 0)
        {
            var err = string.IsNullOrWhiteSpace(exec.Value.StandardError) ? exec.Value.StandardOutput : exec.Value.StandardError;
            return Result<string>.Failure(ErrorCode.CommandFailed, $"Logcat capture failed: {err.Trim()}", LogSanitizer.Sanitize(err));
        }

        return Result<string>.Success(exec.Value.StandardOutput);
    }

    public async Task<Result<string>> TrimAppCachesAsync(
        DeviceSerial serial,
        string targetSizeToken = "256M",
        CancellationToken cancellationToken = default)
    {
        var token = AllowedCacheTokens.Contains(targetSizeToken) ? targetSizeToken : "256M";
        var exec = await RunAdbAsync(
            ["-s", serial.Value, "shell", "pm", "trim-caches", token],
            $"adb shell pm trim-caches {token}",
            cancellationToken).ConfigureAwait(false);

        if (!exec.IsSuccess)
        {
            return Result<string>.Failure(exec.Error);
        }

        if (exec.Value.ExitCode != 0)
        {
            var err = string.IsNullOrWhiteSpace(exec.Value.StandardError) ? exec.Value.StandardOutput : exec.Value.StandardError;
            return Result<string>.Failure(ErrorCode.CommandFailed, $"App cache trim failed: {err.Trim()}", LogSanitizer.Sanitize(err));
        }

        return Result<string>.Success(string.IsNullOrWhiteSpace(exec.Value.StandardOutput)
            ? $"Requested Android Package Manager to trim up to {token} of temporary app caches."
            : exec.Value.StandardOutput.Trim());
    }

    public async Task<Result> StreamLogcatAsync(
        DeviceSerial serial,
        LogcatBuffer buffer,
        int tailLines,
        Action<string> onLine,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onLine);

        var adb = toolRegistry.Get(ToolKind.Adb);
        if (!adb.IsAvailable || string.IsNullOrWhiteSpace(adb.Path))
        {
            return Result.Failure(
                adb.Status is ToolStatus.Invalid or ToolStatus.ConfiguredPathInvalid ? ErrorCode.ToolInvalid : ErrorCode.ToolNotFound,
                adb.Message ?? "ADB executable is not available.");
        }

        var bufferName = MapBufferArgument(buffer);
        var tail = Math.Clamp(tailLines, 0, 2000);

        var exec = await processRunner.RunStreamingAsync(
            new ProcessRequest
            {
                FileName = adb.Path,
                Arguments = ["-s", serial.Value, "logcat", "-b", bufferName, "-T", tail.ToString(), "-v", "threadtime"],
                Timeout = Timeout.InfiniteTimeSpan,
                MaxOutputChars = 64 * 1024,
                KillEntireProcessTree = false,
                Environment = AdbEnvironmentHelper.BuildOptionalEnvironment(),
                LogDescription = $"adb logcat stream (-b {bufferName})",
            },
            new ProcessStreamHandlers
            {
                OnStdoutLine = onLine,
            },
            cancellationToken).ConfigureAwait(false);

        if (exec.Cancelled || cancellationToken.IsCancellationRequested)
        {
            return Result.Success();
        }

        if (exec.StartFailed)
        {
            return Result.Failure(ErrorCode.ToolStartFailed, exec.StartError ?? "Failed to start ADB logcat stream.");
        }

        if (exec.ExitCode != 0)
        {
            var err = string.IsNullOrWhiteSpace(exec.StandardError) ? exec.StandardOutput : exec.StandardError;
            return Result.Failure(ErrorCode.CommandFailed, $"Live logcat stream ended: {err.Trim()}", LogSanitizer.Sanitize(err));
        }

        return Result.Success();
    }

    public async Task<Result<AppRuntimeProfile>> ProfileAppAsync(
        DeviceSerial serial,
        AndroidPackageName packageName,
        CancellationToken cancellationToken = default)
    {
        var memExec = await RunAdbAsync(
            ["-s", serial.Value, "shell", "dumpsys", "meminfo", packageName.Value],
            $"adb shell dumpsys meminfo {packageName.Value}",
            cancellationToken).ConfigureAwait(false);
        if (!memExec.IsSuccess)
        {
            return Result<AppRuntimeProfile>.Failure(memExec.Error);
        }

        if (memExec.Value.ExitCode != 0)
        {
            var err = string.IsNullOrWhiteSpace(memExec.Value.StandardError) ? memExec.Value.StandardOutput : memExec.Value.StandardError;
            return Result<AppRuntimeProfile>.Failure(ErrorCode.CommandFailed, $"App profiling failed: {err.Trim()}", LogSanitizer.Sanitize(err));
        }

        var cpuExec = await RunAdbAsync(
            ["-s", serial.Value, "shell", "dumpsys", "cpuinfo"],
            "adb shell dumpsys cpuinfo",
            cancellationToken).ConfigureAwait(false);
        var netExec = await RunAdbAsync(
            ["-s", serial.Value, "shell", "dumpsys", "netstats", "--detail"],
            "adb shell dumpsys netstats --detail",
            cancellationToken).ConfigureAwait(false);

        return Result<AppRuntimeProfile>.Success(AppProfilerAndUiParser.ParseAppRuntimeProfile(
            packageName.Value,
            memExec.Value.StandardOutput,
            cpuExec.IsSuccess && cpuExec.Value.ExitCode == 0 ? cpuExec.Value.StandardOutput : null,
            netExec.IsSuccess && netExec.Value.ExitCode == 0 ? netExec.Value.StandardOutput : null,
            DateTimeOffset.UtcNow));
    }

    public async Task<Result<UiHierarchyDumpResult>> DumpUiHierarchyAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default)
    {
        const string tempRemoteXml = "/data/local/tmp/droidforge_ui_hierarchy.xml";
        var dumpExec = await RunAdbAsync(
            ["-s", serial.Value, "shell", "uiautomator", "dump", tempRemoteXml],
            "adb shell uiautomator dump",
            cancellationToken).ConfigureAwait(false);
        if (!dumpExec.IsSuccess)
        {
            return Result<UiHierarchyDumpResult>.Failure(dumpExec.Error);
        }

        if (dumpExec.Value.ExitCode != 0)
        {
            var err = string.IsNullOrWhiteSpace(dumpExec.Value.StandardError) ? dumpExec.Value.StandardOutput : dumpExec.Value.StandardError;
            return Result<UiHierarchyDumpResult>.Failure(ErrorCode.CommandFailed, $"UI hierarchy dump failed: {err.Trim()}", LogSanitizer.Sanitize(err));
        }

        try
        {
            var catExec = await RunAdbAsync(
                ["-s", serial.Value, "exec-out", "cat", tempRemoteXml],
                "adb exec-out cat ui hierarchy xml",
                cancellationToken).ConfigureAwait(false);
            if (!catExec.IsSuccess || catExec.Value.ExitCode != 0)
            {
                var err = catExec.IsSuccess ? catExec.Value.StandardError : catExec.Error.Message;
                return Result<UiHierarchyDumpResult>.Failure(ErrorCode.CommandFailed, $"Failed reading UI hierarchy XML: {err}");
            }

            return Result<UiHierarchyDumpResult>.Success(AppProfilerAndUiParser.ParseUiHierarchyXml(
                serial.Value,
                catExec.Value.StandardOutput,
                DateTimeOffset.UtcNow));
        }
        finally
        {
            _ = await RunAdbAsync(
                ["-s", serial.Value, "shell", "rm", "-f", tempRemoteXml],
                "cleanup temp ui xml",
                CancellationToken.None).ConfigureAwait(false);
        }
    }

    public async Task<Result<string>> LaunchDeepLinkAsync(
        DeviceSerial serial,
        string validatedUri,
        AndroidPackageName? targetPackage = null,
        CancellationToken cancellationToken = default)
    {
        if (!AppProfilerAndUiParser.ValidateDeepLinkUri(validatedUri, out var parsed, out var err) || parsed is null)
        {
            return Result<string>.Failure(ErrorCode.ValidationFailed, err ?? "Invalid deep-link URI.");
        }

        var args = new List<string> { "-s", serial.Value, "shell", "am", "start", "-a", "android.intent.action.VIEW", "-d", parsed.OriginalString };
        if (targetPackage is { } pkg)
        {
            args.Add("-p");
            args.Add(pkg.Value);
        }

        var exec = await RunAdbAsync(args, $"adb shell am start deep-link ({parsed.Scheme})", cancellationToken).ConfigureAwait(false);
        if (!exec.IsSuccess)
        {
            return Result<string>.Failure(exec.Error);
        }

        if (exec.Value.ExitCode != 0 || exec.Value.StandardOutput.Contains("Error:", StringComparison.OrdinalIgnoreCase))
        {
            var errText = string.IsNullOrWhiteSpace(exec.Value.StandardError) ? exec.Value.StandardOutput : exec.Value.StandardError;
            return Result<string>.Failure(ErrorCode.CommandFailed, $"Deep-link launch failed: {errText.Trim()}", LogSanitizer.Sanitize(errText));
        }

        return Result<string>.Success(string.IsNullOrWhiteSpace(exec.Value.StandardOutput)
            ? $"Launched {parsed.OriginalString}"
            : exec.Value.StandardOutput.Trim());
    }

    public async Task<Result<string>> InjectTapAsync(
        DeviceSerial serial,
        int x,
        int y,
        CancellationToken cancellationToken = default)
    {
        if (x is < 0 or > 10_000 || y is < 0 or > 10_000)
        {
            return Result<string>.Failure(ErrorCode.ValidationFailed, $"Tap coordinates ({x}, {y}) are outside supported bounds [0..10000].");
        }

        var exec = await RunAdbAsync(
            ["-s", serial.Value, "shell", "input", "tap", x.ToString(), y.ToString()],
            $"adb shell input tap {x} {y}",
            cancellationToken).ConfigureAwait(false);
        if (!exec.IsSuccess)
        {
            return Result<string>.Failure(exec.Error);
        }

        if (exec.Value.ExitCode != 0)
        {
            var errText = string.IsNullOrWhiteSpace(exec.Value.StandardError) ? exec.Value.StandardOutput : exec.Value.StandardError;
            return Result<string>.Failure(ErrorCode.CommandFailed, $"Touch tap failed: {errText.Trim()}", LogSanitizer.Sanitize(errText));
        }

        return Result<string>.Success($"Injected tap at ({x}, {y}).");
    }

    public async Task<Result<CrashAnrDiagnosticsReport>> CaptureCrashAnrDiagnosticsAsync(
        DeviceSerial serial,
        AndroidPackageName? packageName = null,
        bool applyPrivacyRedaction = true,
        CancellationToken cancellationToken = default)
    {
        var dropboxExec = await RunAdbAsync(
            ["-s", serial.Value, "shell", "dumpsys", "dropbox", "--print", "data_app_crash", "data_app_anr", "system_app_crash", "system_app_anr"],
            "adb shell dumpsys dropbox --print",
            cancellationToken).ConfigureAwait(false);
        if (!dropboxExec.IsSuccess)
        {
            return Result<CrashAnrDiagnosticsReport>.Failure(dropboxExec.Error);
        }

        IReadOnlyList<string> exitArgs = packageName is { } pkg
            ? ["-s", serial.Value, "shell", "dumpsys", "activity", "exit-info", pkg.Value]
            : ["-s", serial.Value, "shell", "dumpsys", "activity", "exit-info"];
        var exitExec = await RunAdbAsync(exitArgs, "adb shell dumpsys activity exit-info", cancellationToken).ConfigureAwait(false);

        var crashLogRes = await CaptureLogcatAsync(serial, LogcatBuffer.Crash, 500, cancellationToken).ConfigureAwait(false);

        return Result<CrashAnrDiagnosticsReport>.Success(AppProfilerAndUiParser.ParseCrashAnrDiagnostics(
            serial.Value,
            packageName?.Value,
            dropboxExec.Value.ExitCode == 0 ? dropboxExec.Value.StandardOutput : null,
            exitExec.IsSuccess && exitExec.Value.ExitCode == 0 ? exitExec.Value.StandardOutput : null,
            crashLogRes.IsSuccess ? crashLogRes.Value : null,
            applyPrivacyRedaction,
            DateTimeOffset.UtcNow));
    }

    public async Task<Result<FrameJankReport>> CaptureFrameJankAsync(
        DeviceSerial serial,
        AndroidPackageName packageName,
        CancellationToken cancellationToken = default)
    {
        var exec = await RunAdbAsync(
            ["-s", serial.Value, "shell", "dumpsys", "gfxinfo", packageName.Value, "framestats"],
            $"adb shell dumpsys gfxinfo {packageName.Value} framestats",
            cancellationToken).ConfigureAwait(false);
        if (!exec.IsSuccess)
        {
            return Result<FrameJankReport>.Failure(exec.Error);
        }

        if (exec.Value.ExitCode != 0)
        {
            var err = string.IsNullOrWhiteSpace(exec.Value.StandardError) ? exec.Value.StandardOutput : exec.Value.StandardError;
            return Result<FrameJankReport>.Failure(ErrorCode.CommandFailed, $"Frame-jank capture failed: {err.Trim()}", LogSanitizer.Sanitize(err));
        }

        return Result<FrameJankReport>.Success(AppProfilerAndUiParser.ParseFrameJankReport(
            packageName.Value,
            exec.Value.StandardOutput,
            DateTimeOffset.UtcNow));
    }

    public async Task<Result<PerfettoTraceResult>> CapturePerfettoTraceAsync(
        DeviceSerial serial,
        PerfettoTracePreset preset,
        int durationSeconds,
        int bufferSizeMb,
        string destinationTracePath,
        CancellationToken cancellationToken = default)
    {
        var safeDuration = Math.Clamp(durationSeconds, 5, 30);
        var safeBufferMb = Math.Clamp(bufferSizeMb, 4, 64);

        if (!AppProfilerAndUiParser.ValidateLocalTraceDestination(destinationTracePath, out var prePath, out var pathErr)
            || string.IsNullOrWhiteSpace(prePath))
        {
            return Result<PerfettoTraceResult>.Failure(ErrorCode.ValidationFailed, pathErr ?? "Invalid Perfetto trace destination path.");
        }

        var preDir = Path.GetDirectoryName(prePath)!;
        var preFile = Path.GetFileName(prePath);
        if (!LocalDestinationGuard.TryResolveContainedPath(preDir, [preFile], out var validatedOutPath, out var guardErr)
            || string.IsNullOrWhiteSpace(validatedOutPath))
        {
            return Result<PerfettoTraceResult>.Failure(ErrorCode.ValidationFailed, guardErr ?? "Invalid Perfetto trace destination path.");
        }

        if (!LocalDestinationGuard.TryEnsureNoReparsePointEscape(preDir, validatedOutPath, out var reparseErr))
        {
            return Result<PerfettoTraceResult>.Failure(ErrorCode.ValidationFailed, reparseErr ?? "Unsafe reparse point in trace destination directory.");
        }

        var parentDir = Path.GetDirectoryName(validatedOutPath);
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        var remotePath = $"/data/misc/perfetto-traces/droidforge_{Guid.NewGuid():N}.pftrace";
        var categories = AppProfilerAndUiParser.GetAllowlistedPerfettoCategories(preset);
        var perfettoArgs = new List<string>
        {
            "-s", serial.Value, "shell", "perfetto",
            "-t", $"{safeDuration}s",
            "-b", $"{safeBufferMb}mb",
            "-o", remotePath,
        };
        perfettoArgs.AddRange(categories);

        try
        {
            var traceTimeout = TimeSpan.FromSeconds(safeDuration + 45);
            var traceExec = await RunAdbWithTimeoutAsync(
                perfettoArgs,
                $"adb shell perfetto ({preset}, {safeDuration}s)",
                traceTimeout,
                cancellationToken).ConfigureAwait(false);
            if (!traceExec.IsSuccess)
            {
                return Result<PerfettoTraceResult>.Failure(traceExec.Error);
            }

            if (traceExec.Value.ExitCode != 0)
            {
                var err = string.IsNullOrWhiteSpace(traceExec.Value.StandardError) ? traceExec.Value.StandardOutput : traceExec.Value.StandardError;
                return Result<PerfettoTraceResult>.Failure(
                    ErrorCode.CommandFailed,
                    $"Perfetto trace capture failed (ensure Android 10+ and Tracing enabled): {err.Trim()}",
                    LogSanitizer.Sanitize(err));
            }

            var pullExec = await RunAdbWithTimeoutAsync(
                ["-s", serial.Value, "pull", remotePath, validatedOutPath],
                "adb pull perfetto trace",
                TimeSpan.FromSeconds(90),
                cancellationToken).ConfigureAwait(false);
            if (!pullExec.IsSuccess)
            {
                return Result<PerfettoTraceResult>.Failure(pullExec.Error);
            }

            if (pullExec.Value.ExitCode != 0 || !File.Exists(validatedOutPath))
            {
                var err = string.IsNullOrWhiteSpace(pullExec.Value.StandardError) ? pullExec.Value.StandardOutput : pullExec.Value.StandardError;
                return Result<PerfettoTraceResult>.Failure(
                    ErrorCode.CommandFailed,
                    $"Failed pulling Perfetto trace to host: {err.Trim()}",
                    LogSanitizer.Sanitize(err));
            }

            var bytes = new FileInfo(validatedOutPath).Length;
            var summary = $"Captured {preset} Perfetto trace ({safeDuration}s, {safeBufferMb} MB buffer, {bytes / 1024.0:F1} KB) -> {validatedOutPath}";
            return Result<PerfettoTraceResult>.Success(new PerfettoTraceResult(
                serial.Value,
                preset,
                safeDuration,
                safeBufferMb,
                validatedOutPath,
                bytes,
                DateTimeOffset.UtcNow,
                summary));
        }
        finally
        {
            _ = await RunAdbWithTimeoutAsync(
                ["-s", serial.Value, "shell", "rm", "-f", remotePath],
                "cleanup remote perfetto trace",
                TimeSpan.FromSeconds(15),
                CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static string MapBufferArgument(LogcatBuffer buffer) => buffer switch
    {
        LogcatBuffer.Crash => "crash",
        LogcatBuffer.Main => "main",
        LogcatBuffer.System => "system",
        LogcatBuffer.Events => "events",
        LogcatBuffer.All => "main,system,crash",
        _ => "crash",
    };

    private Task<Result<ProcessResult>> RunAdbAsync(
        IReadOnlyList<string> args,
        string description,
        CancellationToken cancellationToken)
    {
        var timeoutSeconds = Math.Clamp(settingsService.Current.CommandTimeoutSeconds, 5, 300);
        return RunAdbWithTimeoutAsync(args, description, TimeSpan.FromSeconds(timeoutSeconds), cancellationToken);
    }

    private async Task<Result<ProcessResult>> RunAdbWithTimeoutAsync(
        IReadOnlyList<string> args,
        string description,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var adb = toolRegistry.Get(ToolKind.Adb);
        if (!adb.IsAvailable || string.IsNullOrWhiteSpace(adb.Path))
        {
            return Result<ProcessResult>.Failure(
                adb.Status is ToolStatus.Invalid or ToolStatus.ConfiguredPathInvalid ? ErrorCode.ToolInvalid : ErrorCode.ToolNotFound,
                adb.Message ?? "ADB executable is not available.");
        }

        var result = await processRunner.RunAsync(
            new ProcessRequest
            {
                FileName = adb.Path,
                Arguments = args,
                Timeout = timeout,
                MaxOutputChars = 4 * 1024 * 1024,
                KillEntireProcessTree = false,
                Environment = AdbEnvironmentHelper.BuildOptionalEnvironment(),
                LogDescription = description,
            },
            cancellationToken).ConfigureAwait(false);

        if (result.Cancelled) return Result<ProcessResult>.Failure(ErrorCode.Cancelled, "Diagnostics command cancelled.");
        if (result.TimedOut) return Result<ProcessResult>.Failure(ErrorCode.Timeout, $"Diagnostics command timed out ({description}).");
        if (result.StartFailed) return Result<ProcessResult>.Failure(ErrorCode.ToolStartFailed, result.StartError ?? "Failed to start ADB.");

        return Result<ProcessResult>.Success(result);
    }

    public async Task<Result<MemoryDiagnosticsSummary>> GetMemoryDiagnosticsAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default)
    {
        var exec = await RunAdbAsync(
            ["-s", serial.Value, "shell", "dumpsys", "meminfo"],
            "adb shell dumpsys meminfo",
            cancellationToken).ConfigureAwait(false);

        if (!exec.IsSuccess)
        {
            return Result<MemoryDiagnosticsSummary>.Failure(exec.Error);
        }

        if (exec.Value.ExitCode != 0)
        {
            var err = string.IsNullOrWhiteSpace(exec.Value.StandardError) ? exec.Value.StandardOutput : exec.Value.StandardError;
            return Result<MemoryDiagnosticsSummary>.Failure(
                ErrorCode.CommandFailed,
                $"Memory diagnostics failed: {err.Trim()}",
                LogSanitizer.Sanitize(err));
        }

        return Result<MemoryDiagnosticsSummary>.Success(ParseMemoryDiagnostics(exec.Value.StandardOutput));
    }

    public static MemoryDiagnosticsSummary ParseMemoryDiagnostics(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return new MemoryDiagnosticsSummary(null, null, null, [], string.Empty);
        }

        long? totalRam = null;
        long? freeRam = null;
        long? usedPss = null;
        var processes = new List<MemoryProcessUsage>();
        var inTotalPssByProcess = false;
        var summaryLines = new List<string>();

        var lines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var rawLine in lines)
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (trimmed.StartsWith("Total RAM:", StringComparison.OrdinalIgnoreCase))
            {
                totalRam ??= ParseLeadingKbValue(trimmed["Total RAM:".Length..]);
                summaryLines.Add(trimmed);
                inTotalPssByProcess = false;
                continue;
            }

            if (trimmed.StartsWith("Free RAM:", StringComparison.OrdinalIgnoreCase))
            {
                freeRam ??= ParseLeadingKbValue(trimmed["Free RAM:".Length..]);
                summaryLines.Add(trimmed);
                inTotalPssByProcess = false;
                continue;
            }

            if (trimmed.StartsWith("Used RAM:", StringComparison.OrdinalIgnoreCase))
            {
                usedPss ??= ParseLeadingKbValue(trimmed["Used RAM:".Length..]);
                summaryLines.Add(trimmed);
                inTotalPssByProcess = false;
                continue;
            }

            if (trimmed.StartsWith("Total PSS by process:", StringComparison.OrdinalIgnoreCase))
            {
                inTotalPssByProcess = true;
                continue;
            }

            if (trimmed.StartsWith("Total PSS by OOM adjustment:", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("Total PSS by category:", StringComparison.OrdinalIgnoreCase))
            {
                inTotalPssByProcess = false;
                continue;
            }

            if (inTotalPssByProcess)
            {
                var match = ProcessPssRegex().Match(trimmed);
                if (match.Success
                    && TryParseKilobytes(match.Groups[1].Value, out var pssKb))
                {
                    processes.Add(new MemoryProcessUsage(match.Groups[2].Value.Trim(), pssKb));
                }
            }
        }

        var topProcesses = processes
            .OrderByDescending(p => p.TotalPssKilobytes)
            .Take(10)
            .ToArray();

        return new MemoryDiagnosticsSummary(
            TotalRamKilobytes: totalRam,
            FreeRamKilobytes: freeRam,
            UsedPssKilobytes: usedPss,
            TopProcesses: topProcesses,
            RawExcerpt: string.Join('\n', summaryLines));
    }

    private static long? ParseLeadingKbValue(string text)
    {
        var match = LeadingKbRegex().Match(text);
        return match.Success && TryParseKilobytes(match.Groups[1].Value, out var kb) ? kb : null;
    }

    private static bool TryParseKilobytes(string rawNumber, out long value)
    {
        var cleaned = rawNumber.Replace(",", string.Empty, StringComparison.Ordinal).Trim();
        return long.TryParse(cleaned, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    [GeneratedRegex(@"^\s*([\d,]+)\s*[kK][bB]?\b", RegexOptions.CultureInvariant)]
    private static partial Regex LeadingKbRegex();

    [GeneratedRegex(@"^\s*([\d,]+)\s*[kK][bB]?\s*:\s*([^\(\s]+)", RegexOptions.CultureInvariant)]
    private static partial Regex ProcessPssRegex();
}
