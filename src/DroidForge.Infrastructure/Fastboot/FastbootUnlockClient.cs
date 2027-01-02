using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using DroidForge.Infrastructure.Security;

namespace DroidForge.Infrastructure.Fastboot;

public sealed class FastbootUnlockClient(
    IToolRegistry toolRegistry,
    IProcessRunner processRunner,
    ISettingsService settingsService) : IFastbootUnlockClient
{
    public async Task<Result<bool?>> QueryUnlockAbilityAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default)
    {
        var exec = await RunAsync(["-s", serial.Value, "flashing", "get_unlock_ability"], "fastboot flashing get_unlock_ability", cancellationToken)
            .ConfigureAwait(false);
        if (!exec.IsSuccess)
        {
            return Result<bool?>.Failure(exec.Error);
        }

        var combined = $"{exec.Value.StandardOutput}\n{exec.Value.StandardError}";
        if (combined.Contains("get_unlock_ability: 1", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("unlock_ability: 1", StringComparison.OrdinalIgnoreCase))
        {
            return Result<bool?>.Success(true);
        }

        if (combined.Contains("get_unlock_ability: 0", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("unlock_ability: 0", StringComparison.OrdinalIgnoreCase))
        {
            return Result<bool?>.Success(false);
        }

        if (exec.Value.ExitCode != 0
            && !combined.Contains("unknown command", StringComparison.OrdinalIgnoreCase)
            && !combined.Contains("unrecognized", StringComparison.OrdinalIgnoreCase)
            && !combined.Contains("not supported", StringComparison.OrdinalIgnoreCase))
        {
            var err = combined.Trim();
            return Result<bool?>.Failure(
                ErrorCode.CommandFailed,
                string.IsNullOrWhiteSpace(err)
                    ? $"fastboot flashing get_unlock_ability failed with exit code {exec.Value.ExitCode}."
                    : $"fastboot flashing get_unlock_ability failed: {err}",
                LogSanitizer.Sanitize(err));
        }

        return Result<bool?>.Success(null);
    }

    public async Task<Result<string>> ExecuteFlashingUnlockAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default)
    {
        var exec = await RunAsync(["-s", serial.Value, "flashing", "unlock"], "fastboot flashing unlock", cancellationToken)
            .ConfigureAwait(false);
        if (!exec.IsSuccess)
        {
            return Result<string>.Failure(exec.Error);
        }

        var combined = $"{exec.Value.StandardOutput}\n{exec.Value.StandardError}".Trim();
        if (exec.Value.ExitCode != 0)
        {
            return Result<string>.Failure(ErrorCode.CommandFailed, $"Fastboot unlock failed: {combined}", LogSanitizer.Sanitize(combined));
        }

        return Result<string>.Success(string.IsNullOrWhiteSpace(combined)
            ? "Sent official 'fastboot flashing unlock'. Complete the on-device confirmation prompt."
            : combined);
    }

    private async Task<Result<ProcessResult>> RunAsync(IReadOnlyList<string> args, string desc, CancellationToken ct)
    {
        var fb = toolRegistry.Get(ToolKind.Fastboot);
        if (!fb.IsAvailable || string.IsNullOrWhiteSpace(fb.Path))
        {
            return Result<ProcessResult>.Failure(ErrorCode.ToolNotFound, fb.Message ?? "Fastboot executable is not available.");
        }

        var timeout = TimeSpan.FromSeconds(Math.Clamp(settingsService.Current.CommandTimeoutSeconds * 2, 30, 180));
        var res = await processRunner.RunAsync(
            new ProcessRequest
            {
                FileName = fb.Path,
                Arguments = args,
                Timeout = timeout,
                MaxOutputChars = 512 * 1024,
                KillEntireProcessTree = false,
                LogDescription = desc,
            },
            ct).ConfigureAwait(false);

        if (res.Cancelled) return Result<ProcessResult>.Failure(ErrorCode.Cancelled, "Fastboot operation cancelled.");
        if (res.TimedOut) return Result<ProcessResult>.Failure(ErrorCode.Timeout, $"Fastboot timed out ({desc}).");
        if (res.StartFailed) return Result<ProcessResult>.Failure(ErrorCode.ToolStartFailed, res.StartError ?? "Failed to start fastboot.");

        return Result<ProcessResult>.Success(res);
    }
}
