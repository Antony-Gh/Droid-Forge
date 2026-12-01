using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using DroidForge.Infrastructure.Security;

namespace DroidForge.Infrastructure.Fastboot;

/// <summary>
/// Production <see cref="IFastbootClient"/> implementation. Executes only read-only enumeration/variable queries
/// and documented reboot transitions using explicit <c>-s &lt;serial&gt;</c> argument lists.
/// </summary>
public sealed class FastbootClient(
    IToolRegistry toolRegistry,
    IProcessRunner processRunner,
    ISettingsService settingsService,
    TimeProvider? timeProvider = null) : IFastbootClient
{
    private static readonly string[] FallbackVariables =
    [
        "product",
        "variant",
        "version-bootloader",
        "version-baseband",
        "unlocked",
        "secure",
        "current-slot",
        "slot-count",
        "is-userspace",
        "serialno",
    ];

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public async Task<Result<IReadOnlyList<FastbootDeviceEntry>>> ListDevicesAsync(CancellationToken cancellationToken = default)
    {
        var exec = await ExecuteFastbootAsync(["devices", "-l"], "fastboot devices -l", cancellationToken).ConfigureAwait(false);
        if (!exec.IsSuccess)
        {
            return Result<IReadOnlyList<FastbootDeviceEntry>>.Failure(exec.Error);
        }

        return FastbootParsers.ParseDeviceList(exec.Value.StandardOutput);
    }

    public async Task<Result<FastbootDeviceInfo>> GetBootloaderInfoAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default)
    {
        var allResult = await ExecuteFastbootAsync(
            ["-s", serial.Value, "getvar", "all"],
            "fastboot getvar all",
            cancellationToken,
            timeoutOverrideSeconds: 8).ConfigureAwait(false);

        List<DeviceProperty> vars = [];
        if (allResult.IsSuccess)
        {
            vars.AddRange(FastbootParsers.ParseGetVarAll(CombineStreams(allResult.Value)));
        }

        // Some OEM bootloaders reject 'getvar all' while supporting individual documented variables.
        if (vars.Count == 0)
        {
            foreach (var varName in FallbackVariables)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var single = await ExecuteFastbootAsync(
                    ["-s", serial.Value, "getvar", varName],
                    $"fastboot getvar {varName}",
                    cancellationToken,
                    timeoutOverrideSeconds: 4).ConfigureAwait(false);

                if (single.IsSuccess)
                {
                    var parsed = FastbootParsers.ParseSingleGetVar(CombineStreams(single.Value), varName);
                    if (parsed is not null)
                    {
                        vars.Add(new DeviceProperty(varName, parsed));
                    }
                }
            }
        }

        return Result<FastbootDeviceInfo>.Success(
            FastbootParsers.MapBootloaderInfo(vars, _timeProvider.GetUtcNow()));
    }

    public async Task<Result> RebootAsync(
        DeviceSerial serial,
        RebootMode mode,
        CancellationToken cancellationToken = default)
    {
        string[] args = mode switch
        {
            RebootMode.System => ["-s", serial.Value, "reboot"],
            RebootMode.Bootloader => ["-s", serial.Value, "reboot", "bootloader"],
            _ => [],
        };

        if (args.Length == 0)
        {
            return Result.Failure(
                ErrorCode.ValidationFailed,
                $"Fastboot transport supports rebooting to System or Bootloader only (requested: {mode}).");
        }

        var exec = await ExecuteFastbootAsync(args, $"fastboot reboot ({mode})", cancellationToken).ConfigureAwait(false);
        return exec.ToResult();
    }

    private async Task<Result<ProcessResult>> ExecuteFastbootAsync(
        IReadOnlyList<string> arguments,
        string description,
        CancellationToken cancellationToken,
        int? timeoutOverrideSeconds = null)
    {
        var fbInfo = toolRegistry.Get(ToolKind.Fastboot);
        if (!fbInfo.IsAvailable || string.IsNullOrWhiteSpace(fbInfo.Path))
        {
            return Result<ProcessResult>.Failure(
                fbInfo.Status is ToolStatus.Invalid or ToolStatus.ConfiguredPathInvalid
                    ? ErrorCode.ToolInvalid
                    : ErrorCode.ToolNotFound,
                fbInfo.Message ?? "Fastboot executable is not available.",
                fbInfo.TechnicalDetails);
        }

        var timeoutSeconds = timeoutOverrideSeconds ?? Math.Clamp(settingsService.Current.CommandTimeoutSeconds, 3, 300);
        var result = await processRunner.RunAsync(
            new ProcessRequest
            {
                FileName = fbInfo.Path,
                Arguments = arguments,
                Timeout = TimeSpan.FromSeconds(timeoutSeconds),
                MaxOutputChars = 512 * 1024,
                KillEntireProcessTree = true,
                LogDescription = description,
            },
            cancellationToken).ConfigureAwait(false);

        if (result.Cancelled)
        {
            return Result<ProcessResult>.Failure(ErrorCode.Cancelled, "Fastboot command was cancelled.");
        }

        if (result.TimedOut)
        {
            return Result<ProcessResult>.Failure(
                ErrorCode.Timeout,
                $"Fastboot command timed out after {timeoutSeconds} seconds ({description}).");
        }

        if (result.StartFailed)
        {
            return Result<ProcessResult>.Failure(
                result.AccessDenied ? ErrorCode.PermissionDenied : ErrorCode.ToolStartFailed,
                "Failed to start Fastboot executable.",
                LogSanitizer.Sanitize(result.StartError));
        }

        if (result.ExitCode != 0)
        {
            var raw = CombineStreams(result);
            if (raw.Contains("no permissions", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("Permission denied", StringComparison.OrdinalIgnoreCase))
            {
                return Result<ProcessResult>.Failure(
                    ErrorCode.PermissionDenied,
                    "Host USB permission denied when communicating with Fastboot device.",
                    LogSanitizer.Sanitize(raw));
            }

            return Result<ProcessResult>.Failure(
                ErrorCode.CommandFailed,
                $"Fastboot command failed ({description}).",
                LogSanitizer.Sanitize($"ExitCode={result.ExitCode}; {raw.Trim()}"));
        }

        return Result<ProcessResult>.Success(result);
    }

    private static string CombineStreams(ProcessResult result) =>
        string.IsNullOrWhiteSpace(result.StandardError)
            ? result.StandardOutput
            : string.IsNullOrWhiteSpace(result.StandardOutput)
                ? result.StandardError
                : $"{result.StandardError}\n{result.StandardOutput}";
}
