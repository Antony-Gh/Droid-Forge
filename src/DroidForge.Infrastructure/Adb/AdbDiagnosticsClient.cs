using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using DroidForge.Infrastructure.Security;

namespace DroidForge.Infrastructure.Adb;

public sealed class AdbDiagnosticsClient(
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
}
