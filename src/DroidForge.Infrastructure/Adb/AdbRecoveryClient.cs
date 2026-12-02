using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using DroidForge.Infrastructure.Security;

namespace DroidForge.Infrastructure.Adb;

public sealed class AdbRecoveryClient(
    IToolRegistry toolRegistry,
    IProcessRunner processRunner,
    ISettingsService settingsService) : IAdbRecoveryClient
{
    public async Task<Result<string>> SideloadPackageAsync(
        DeviceSerial serial,
        string localZipPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(localZipPath) || !File.Exists(localZipPath) || !localZipPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            return Result<string>.Failure(ErrorCode.ValidationFailed, "OTA package (.zip) does not exist.");
        }

        var adb = toolRegistry.Get(ToolKind.Adb);
        if (!adb.IsAvailable || string.IsNullOrWhiteSpace(adb.Path))
        {
            return Result<string>.Failure(ErrorCode.ToolNotFound, adb.Message ?? "ADB executable is not available.");
        }

        var timeout = TimeSpan.FromSeconds(Math.Clamp(settingsService.Current.CommandTimeoutSeconds * 8, 300, 1800));
        var res = await processRunner.RunAsync(
            new ProcessRequest
            {
                FileName = adb.Path,
                Arguments = ["-s", serial.Value, "sideload", localZipPath],
                Timeout = timeout,
                MaxOutputChars = 2 * 1024 * 1024,
                KillEntireProcessTree = false,
                Environment = AdbEnvironmentHelper.BuildOptionalEnvironment(),
                LogDescription = "adb sideload",
            },
            cancellationToken).ConfigureAwait(false);

        if (res.Cancelled) return Result<string>.Failure(ErrorCode.Cancelled, "ADB sideload cancelled.");
        if (res.TimedOut) return Result<string>.Failure(ErrorCode.Timeout, "ADB sideload timed out.");
        if (res.StartFailed) return Result<string>.Failure(ErrorCode.ToolStartFailed, res.StartError ?? "Failed to start ADB.");

        var combined = $"{res.StandardOutput}\n{res.StandardError}".Trim();
        if (res.ExitCode != 0)
        {
            return Result<string>.Failure(ErrorCode.CommandFailed, $"ADB sideload failed: {combined}", LogSanitizer.Sanitize(combined));
        }

        return Result<string>.Success(string.IsNullOrWhiteSpace(combined) ? "ADB sideload transfer completed." : combined);
    }

    public async Task<Result<string>> ReadRecoveryLogAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default)
    {
        var adb = toolRegistry.Get(ToolKind.Adb);
        if (!adb.IsAvailable || string.IsNullOrWhiteSpace(adb.Path))
        {
            return Result<string>.Failure(ErrorCode.ToolNotFound, adb.Message ?? "ADB executable is not available.");
        }

        var timeout = TimeSpan.FromSeconds(Math.Clamp(settingsService.Current.CommandTimeoutSeconds, 5, 120));
        var res = await processRunner.RunAsync(
            new ProcessRequest
            {
                FileName = adb.Path,
                Arguments = ["-s", serial.Value, "shell", "cat", "/tmp/recovery.log"],
                Timeout = timeout,
                MaxOutputChars = 2 * 1024 * 1024,
                KillEntireProcessTree = false,
                Environment = AdbEnvironmentHelper.BuildOptionalEnvironment(),
                LogDescription = "adb shell cat /tmp/recovery.log",
            },
            cancellationToken).ConfigureAwait(false);

        if (res.Cancelled) return Result<string>.Failure(ErrorCode.Cancelled, "Recovery log read cancelled.");
        if (res.TimedOut) return Result<string>.Failure(ErrorCode.Timeout, "Timed out reading recovery log.");
        if (res.StartFailed) return Result<string>.Failure(ErrorCode.ToolStartFailed, res.StartError ?? "Failed to start ADB.");

        if (res.ExitCode != 0 || string.IsNullOrWhiteSpace(res.StandardOutput))
        {
            return Result<string>.Failure(
                ErrorCode.PermissionDenied,
                "Recovery log (/tmp/recovery.log) is not exposed by this recovery environment.");
        }

        return Result<string>.Success(res.StandardOutput);
    }
}
