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

    private static string MapBufferArgument(LogcatBuffer buffer) => buffer switch
    {
        LogcatBuffer.Crash => "crash",
        LogcatBuffer.Main => "main",
        LogcatBuffer.System => "system",
        LogcatBuffer.Events => "events",
        LogcatBuffer.All => "main,system,crash",
        _ => "crash",
    };

    private async Task<Result<ProcessResult>> RunAdbAsync(
        IReadOnlyList<string> args,
        string description,
        CancellationToken cancellationToken)
    {
        var adb = toolRegistry.Get(ToolKind.Adb);
        if (!adb.IsAvailable || string.IsNullOrWhiteSpace(adb.Path))
        {
            return Result<ProcessResult>.Failure(
                adb.Status is ToolStatus.Invalid or ToolStatus.ConfiguredPathInvalid ? ErrorCode.ToolInvalid : ErrorCode.ToolNotFound,
                adb.Message ?? "ADB executable is not available.");
        }

        var timeoutSeconds = Math.Clamp(settingsService.Current.CommandTimeoutSeconds, 5, 300);
        var result = await processRunner.RunAsync(
            new ProcessRequest
            {
                FileName = adb.Path,
                Arguments = args,
                Timeout = TimeSpan.FromSeconds(timeoutSeconds),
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
