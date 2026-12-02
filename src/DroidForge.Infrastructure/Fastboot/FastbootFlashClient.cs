using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using DroidForge.Infrastructure.Security;

namespace DroidForge.Infrastructure.Fastboot;

public sealed class FastbootFlashClient(
    IToolRegistry toolRegistry,
    IProcessRunner processRunner,
    ISettingsService settingsService) : IFastbootFlashClient
{
    public static readonly IReadOnlySet<string> AllowlistedPartitions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "boot", "init_boot", "vendor_boot", "dtbo", "recovery", "vbmeta", "super", "system", "vendor", "product"
    };

    public async Task<Result<string>> FlashPartitionAsync(
        DeviceSerial serial,
        string partitionName,
        string localImagePath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(partitionName) || !AllowlistedPartitions.Contains(partitionName.Trim()))
        {
            return Result<string>.Failure(
                ErrorCode.ValidationFailed,
                $"Partition '{partitionName}' is not in the safe allowlist ({string.Join(", ", AllowlistedPartitions)}).");
        }

        if (string.IsNullOrWhiteSpace(localImagePath) || !File.Exists(localImagePath) || !localImagePath.EndsWith(".img", StringComparison.OrdinalIgnoreCase))
        {
            return Result<string>.Failure(ErrorCode.ValidationFailed, "Partition image file (.img) does not exist.");
        }

        return await RunFastbootAsync(
            ["-s", serial.Value, "flash", partitionName.Trim().ToLowerInvariant(), localImagePath],
            $"fastboot flash {partitionName}",
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<string>> FlashUpdateZipAsync(
        DeviceSerial serial,
        string localZipPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(localZipPath) || !File.Exists(localZipPath) || !localZipPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            return Result<string>.Failure(ErrorCode.ValidationFailed, "Fastboot update archive (.zip) does not exist.");
        }

        return await RunFastbootAsync(
            ["-s", serial.Value, "update", localZipPath],
            "fastboot update",
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<Result<string>> RunFastbootAsync(IReadOnlyList<string> args, string description, CancellationToken ct)
    {
        var fb = toolRegistry.Get(ToolKind.Fastboot);
        if (!fb.IsAvailable || string.IsNullOrWhiteSpace(fb.Path))
        {
            return Result<string>.Failure(
                fb.Status is ToolStatus.Invalid or ToolStatus.ConfiguredPathInvalid ? ErrorCode.ToolInvalid : ErrorCode.ToolNotFound,
                fb.Message ?? "Fastboot executable is not available.");
        }

        var timeout = TimeSpan.FromSeconds(Math.Clamp(settingsService.Current.CommandTimeoutSeconds * 4, 120, 900));
        var res = await processRunner.RunAsync(
            new ProcessRequest
            {
                FileName = fb.Path,
                Arguments = args,
                Timeout = timeout,
                MaxOutputChars = 2 * 1024 * 1024,
                KillEntireProcessTree = false,
                LogDescription = description,
            },
            ct).ConfigureAwait(false);

        if (res.Cancelled) return Result<string>.Failure(ErrorCode.Cancelled, "Fastboot flash cancelled.");
        if (res.TimedOut) return Result<string>.Failure(ErrorCode.Timeout, $"Fastboot operation timed out ({description}).");
        if (res.StartFailed) return Result<string>.Failure(ErrorCode.ToolStartFailed, res.StartError ?? "Failed to start fastboot.");

        var combined = string.IsNullOrWhiteSpace(res.StandardError)
            ? res.StandardOutput
            : $"{res.StandardOutput}\n{res.StandardError}".Trim();

        if (res.ExitCode != 0)
        {
            return Result<string>.Failure(ErrorCode.CommandFailed, $"Fastboot failed ({description}): {combined}", LogSanitizer.Sanitize(combined));
        }

        return Result<string>.Success(combined);
    }
}
