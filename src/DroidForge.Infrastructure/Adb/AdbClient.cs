using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using DroidForge.Infrastructure.Security;

namespace DroidForge.Infrastructure.Adb;

/// <summary>
/// Production <see cref="IAdbClient"/> implementation. Every device-targeted command binds explicitly via <c>-s &lt;serial&gt;</c>
/// using <see cref="System.Diagnostics.ProcessStartInfo.ArgumentList"/>.
/// </summary>
public sealed class AdbClient(
    IToolRegistry toolRegistry,
    IProcessRunner processRunner,
    ISettingsService settingsService) : IAdbClient
{
    public async Task<Result<IReadOnlyList<DeviceListEntry>>> ListDevicesAsync(CancellationToken cancellationToken = default)
    {
        var exec = await ExecuteAdbAsync(["devices", "-l"], "adb devices -l", cancellationToken).ConfigureAwait(false);
        if (!exec.IsSuccess)
        {
            return Result<IReadOnlyList<DeviceListEntry>>.Failure(exec.Error);
        }

        return AdbParsers.ParseDeviceList(exec.Value.StandardOutput);
    }

    public async Task<Result<IReadOnlyList<DeviceProperty>>> GetPropertiesAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default)
    {
        var exec = await ExecuteDeviceAdbAsync(serial, ["shell", "getprop"], "adb shell getprop", cancellationToken)
            .ConfigureAwait(false);
        if (!exec.IsSuccess)
        {
            return Result<IReadOnlyList<DeviceProperty>>.Failure(exec.Error);
        }

        var props = AdbParsers.ParseProperties(exec.Value.StandardOutput);
        return Result<IReadOnlyList<DeviceProperty>>.Success(props);
    }

    public async Task<Result<BatteryInfo>> GetBatteryAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default)
    {
        var exec = await ExecuteDeviceAdbAsync(serial, ["shell", "dumpsys", "battery"], "adb shell dumpsys battery", cancellationToken)
            .ConfigureAwait(false);
        if (!exec.IsSuccess)
        {
            return Result<BatteryInfo>.Failure(exec.Error);
        }

        return AdbParsers.ParseBattery(exec.Value.StandardOutput);
    }

    public async Task<Result<StorageInfo>> GetStorageAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default)
    {
        var exec = await ExecuteDeviceAdbAsync(serial, ["shell", "df", "-k", "/data"], "adb shell df -k /data", cancellationToken)
            .ConfigureAwait(false);
        if (!exec.IsSuccess)
        {
            return Result<StorageInfo>.Failure(exec.Error);
        }

        return AdbParsers.ParseStorage(exec.Value.StandardOutput, "/data");
    }

    public async Task<Result<StorageInfo>> GetSharedStorageAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default)
    {
        var exec = await ExecuteDeviceAdbAsync(serial, ["shell", "df", "-k", "/storage/emulated"], "adb shell df -k /storage/emulated", cancellationToken)
            .ConfigureAwait(false);
        if (!exec.IsSuccess)
        {
            exec = await ExecuteDeviceAdbAsync(serial, ["shell", "df", "-k", "/sdcard"], "adb shell df -k /sdcard", cancellationToken)
                .ConfigureAwait(false);
        }

        if (!exec.IsSuccess)
        {
            return Result<StorageInfo>.Failure(exec.Error);
        }

        return AdbParsers.ParseStorage(exec.Value.StandardOutput, "/storage/emulated");
    }

    public async Task<Result<string?>> GetUserDeviceNameAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default)
    {
        var exec = await ExecuteDeviceAdbAsync(
            serial,
            ["shell", "settings", "get", "global", "device_name"],
            "adb shell settings get global device_name",
            cancellationToken).ConfigureAwait(false);
        if (!exec.IsSuccess)
        {
            return Result<string?>.Failure(exec.Error);
        }

        var trimmed = exec.Value.StandardOutput.Trim();
        var value = string.IsNullOrWhiteSpace(trimmed) || string.Equals(trimmed, "null", StringComparison.OrdinalIgnoreCase)
            ? null
            : trimmed;
        return Result<string?>.Success(value);
    }

    public async Task<Result<string?>> GetKernelVersionAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default)
    {
        var exec = await ExecuteDeviceAdbAsync(serial, ["shell", "uname", "-r"], "adb shell uname -r", cancellationToken)
            .ConfigureAwait(false);
        if (!exec.IsSuccess)
        {
            return Result<string?>.Failure(exec.Error);
        }

        var trimmed = exec.Value.StandardOutput.Trim();
        return Result<string?>.Success(string.IsNullOrWhiteSpace(trimmed) ? null : trimmed);
    }

    public async Task<Result<TimeSpan>> GetUptimeAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default)
    {
        var exec = await ExecuteDeviceAdbAsync(serial, ["shell", "cat", "/proc/uptime"], "adb shell cat /proc/uptime", cancellationToken)
            .ConfigureAwait(false);
        if (!exec.IsSuccess)
        {
            return Result<TimeSpan>.Failure(exec.Error);
        }

        return AdbParsers.ParseUptime(exec.Value.StandardOutput);
    }

    public async Task<Result> RebootAsync(
        DeviceSerial serial,
        RebootMode mode,
        CancellationToken cancellationToken = default)
    {
        string[] args = mode switch
        {
            RebootMode.System => ["reboot"],
            RebootMode.Bootloader => ["reboot", "bootloader"],
            RebootMode.Recovery => ["reboot", "recovery"],
            RebootMode.Sideload => ["reboot", "sideload"],
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported reboot target."),
        };

        var exec = await ExecuteDeviceAdbAsync(serial, args, $"adb reboot ({mode})", cancellationToken).ConfigureAwait(false);
        return exec.ToResult();
    }

    public async Task<Result<string>> CheckMdnsAsync(CancellationToken cancellationToken = default)
    {
        var exec = await ExecuteAdbAsync(["mdns", "check"], "adb mdns check", cancellationToken).ConfigureAwait(false);
        if (!exec.IsSuccess)
        {
            return Result<string>.Failure(exec.Error);
        }

        return AdbParsers.ParseMdnsCheck(CombineStreams(exec.Value));
    }

    public async Task<Result<IReadOnlyList<MdnsWirelessService>>> ListMdnsServicesAsync(CancellationToken cancellationToken = default)
    {
        var exec = await ExecuteAdbAsync(["mdns", "services"], "adb mdns services", cancellationToken).ConfigureAwait(false);
        if (!exec.IsSuccess)
        {
            return Result<IReadOnlyList<MdnsWirelessService>>.Failure(exec.Error);
        }

        return AdbParsers.ParseMdnsServices(exec.Value.StandardOutput);
    }

    public async Task<Result<string>> PairWirelessAsync(
        NetworkEndpoint endpoint,
        PairingCode code,
        CancellationToken cancellationToken = default)
    {
        // Deliver the ephemeral pairing code exclusively over stdin (never CLI argv) so it never appears
        // in OS process command-line listings, log streams, or diagnostic dumps.
        var secret = code.ExposeSecret();
        var result = await ExecuteAdbRawAsync(
            ["pair", endpoint.Value],
            $"adb pair {endpoint.Value}",
            cancellationToken,
            standardInputText: $"{secret}\n").ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return Result<string>.Failure(result.Error);
        }

        var combined = LogSanitizer.Sanitize(CombineStreams(result.Value).Replace(secret, "••••••", StringComparison.Ordinal));
        return AdbParsers.EvaluateWirelessPairOutput(combined);
    }

    public async Task<Result<string>> ConnectWirelessAsync(
        NetworkEndpoint endpoint,
        CancellationToken cancellationToken = default)
    {
        var result = await ExecuteAdbRawAsync(
            ["connect", endpoint.Value],
            $"adb connect {endpoint.Value}",
            cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return Result<string>.Failure(result.Error);
        }

        return AdbParsers.EvaluateWirelessConnectOutput(LogSanitizer.Sanitize(CombineStreams(result.Value)));
    }

    public async Task<Result<string>> DisconnectWirelessAsync(
        NetworkEndpoint endpoint,
        CancellationToken cancellationToken = default)
    {
        var exec = await ExecuteAdbAsync(
            ["disconnect", endpoint.Value],
            $"adb disconnect {endpoint.Value}",
            cancellationToken).ConfigureAwait(false);
        if (!exec.IsSuccess)
        {
            return Result<string>.Failure(exec.Error);
        }

        var summary = CombineStreams(exec.Value).Trim();
        return Result<string>.Success(string.IsNullOrWhiteSpace(summary) ? $"Disconnected {endpoint.Value}." : summary);
    }

    public async Task<Result> StartServerAsync(CancellationToken cancellationToken = default)
    {
        var exec = await ExecuteAdbAsync(["start-server"], "adb start-server", cancellationToken).ConfigureAwait(false);
        return exec.ToResult();
    }

    public async Task<Result> KillServerAsync(CancellationToken cancellationToken = default)
    {
        var exec = await ExecuteAdbAsync(["kill-server"], "adb kill-server", cancellationToken).ConfigureAwait(false);
        return exec.ToResult();
    }

    public async Task<Result<byte[]>> CaptureScreenshotAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default)
    {
        var adbInfo = toolRegistry.Get(ToolKind.Adb);
        if (!adbInfo.IsAvailable || string.IsNullOrWhiteSpace(adbInfo.Path))
        {
            return Result<byte[]>.Failure(
                adbInfo.Status is ToolStatus.Invalid or ToolStatus.ConfiguredPathInvalid ? ErrorCode.ToolInvalid : ErrorCode.ToolNotFound,
                adbInfo.Message ?? "ADB executable is not available.",
                adbInfo.TechnicalDetails);
        }

        var binaryResult = await processRunner.RunBinaryAsync(
            new ProcessRequest
            {
                FileName = adbInfo.Path,
                Arguments = ["-s", serial.Value, "exec-out", "screencap", "-p"],
                Timeout = TimeSpan.FromSeconds(30),
                MaxOutputBytes = 64 * 1024 * 1024,
                MaxOutputChars = 64 * 1024,
                KillEntireProcessTree = false,
                Environment = AdbEnvironmentHelper.BuildOptionalEnvironment(),
                LogDescription = "adb exec-out screencap -p",
            },
            cancellationToken).ConfigureAwait(false);

        if (binaryResult.Cancelled)
        {
            return Result<byte[]>.Failure(ErrorCode.Cancelled, "Screenshot capture was cancelled.");
        }

        if (binaryResult.TimedOut)
        {
            return Result<byte[]>.Failure(ErrorCode.Timeout, "Screenshot capture timed out.");
        }

        if (binaryResult.StartFailed)
        {
            return Result<byte[]>.Failure(ErrorCode.ToolStartFailed, binaryResult.StartError ?? "Failed to start ADB for screenshot.");
        }

        var png = binaryResult.StandardOutputBytes;
        ReadOnlySpan<byte> pngMagic = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (binaryResult.ExitCode != 0 || png.Length < pngMagic.Length || !png.AsSpan(0, pngMagic.Length).SequenceEqual(pngMagic))
        {
            var err = string.IsNullOrWhiteSpace(binaryResult.StandardError)
                ? "Device did not return a valid PNG screenshot (screen may be locked/secure or ADB returned non-PNG output)."
                : LogSanitizer.Sanitize(binaryResult.StandardError.Trim());
            return Result<byte[]>.Failure(ErrorCode.CommandFailed, err);
        }

        return Result<byte[]>.Success(png);
    }

    public async Task<Result<string>> CaptureBugreportAsync(
        DeviceSerial serial,
        string hostDestinationZipPath,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(hostDestinationZipPath) || !Path.IsPathFullyQualified(hostDestinationZipPath))
        {
            return Result<string>.Failure(ErrorCode.ValidationFailed, "Choose an absolute destination .zip path for the bugreport.");
        }

        var adbInfo = toolRegistry.Get(ToolKind.Adb);
        if (!adbInfo.IsAvailable || string.IsNullOrWhiteSpace(adbInfo.Path))
        {
            return Result<string>.Failure(
                adbInfo.Status is ToolStatus.Invalid or ToolStatus.ConfiguredPathInvalid ? ErrorCode.ToolInvalid : ErrorCode.ToolNotFound,
                adbInfo.Message ?? "ADB executable is not available.",
                adbInfo.TechnicalDetails);
        }

        var dir = Path.GetDirectoryName(hostDestinationZipPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var exec = await processRunner.RunStreamingAsync(
            new ProcessRequest
            {
                FileName = adbInfo.Path,
                Arguments = ["-s", serial.Value, "bugreport", hostDestinationZipPath],
                Timeout = TimeSpan.FromMinutes(10),
                MaxOutputChars = 1024 * 1024,
                KillEntireProcessTree = false,
                Environment = AdbEnvironmentHelper.BuildOptionalEnvironment(),
                LogDescription = "adb bugreport",
            },
            new ProcessStreamHandlers
            {
                SplitOnCarriageReturn = true,
                OnStdoutLine = line => progress?.Report(line),
                OnStderrLine = line => progress?.Report(line),
            },
            cancellationToken).ConfigureAwait(false);

        if (exec.Cancelled)
        {
            return Result<string>.Failure(ErrorCode.Cancelled, "Bugreport collection was cancelled.");
        }

        if (exec.TimedOut)
        {
            return Result<string>.Failure(ErrorCode.Timeout, "Bugreport collection timed out after 10 minutes.");
        }

        if (exec.StartFailed)
        {
            return Result<string>.Failure(ErrorCode.ToolStartFailed, exec.StartError ?? "Failed to start ADB for bugreport.");
        }

        if (exec.ExitCode != 0)
        {
            return Result<string>.Failure(ClassifyCommandFailure(exec, "adb bugreport"));
        }

        var expectedZip = hostDestinationZipPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            ? hostDestinationZipPath
            : hostDestinationZipPath + ".zip";
        var actualPath = File.Exists(hostDestinationZipPath)
            ? hostDestinationZipPath
            : (File.Exists(expectedZip) ? expectedZip : null);

        if (actualPath is null || new FileInfo(actualPath).Length <= 0)
        {
            return Result<string>.Failure(ErrorCode.VerificationFailed, "ADB exited cleanly, but no non-empty bugreport archive was created.");
        }

        return Result<string>.Success(actualPath);
    }

    private Task<Result<ProcessResult>> ExecuteDeviceAdbAsync(
        DeviceSerial serial,
        IReadOnlyList<string> deviceArgs,
        string description,
        CancellationToken cancellationToken)
    {
        var fullArgs = new string[deviceArgs.Count + 2];
        fullArgs[0] = "-s";
        fullArgs[1] = serial.Value;
        for (var i = 0; i < deviceArgs.Count; i++)
        {
            fullArgs[i + 2] = deviceArgs[i];
        }

        return ExecuteAdbAsync(fullArgs, description, cancellationToken);
    }

    private async Task<Result<ProcessResult>> ExecuteAdbAsync(
        IReadOnlyList<string> arguments,
        string description,
        CancellationToken cancellationToken)
    {
        var raw = await ExecuteAdbRawAsync(arguments, description, cancellationToken).ConfigureAwait(false);
        if (!raw.IsSuccess)
        {
            return raw;
        }

        if (raw.Value.ExitCode != 0)
        {
            return Result<ProcessResult>.Failure(ClassifyCommandFailure(raw.Value, description));
        }

        return raw;
    }

    private async Task<Result<ProcessResult>> ExecuteAdbRawAsync(
        IReadOnlyList<string> arguments,
        string description,
        CancellationToken cancellationToken,
        string? standardInputText = null)
    {
        var adbInfo = toolRegistry.Get(ToolKind.Adb);
        if (!adbInfo.IsAvailable || string.IsNullOrWhiteSpace(adbInfo.Path))
        {
            return Result<ProcessResult>.Failure(
                adbInfo.Status is ToolStatus.Invalid or ToolStatus.ConfiguredPathInvalid
                    ? ErrorCode.ToolInvalid
                    : ErrorCode.ToolNotFound,
                adbInfo.Message ?? "ADB executable is not available.",
                adbInfo.TechnicalDetails);
        }

        var timeoutSeconds = Math.Clamp(settingsService.Current.CommandTimeoutSeconds, 3, 300);
        var processResult = await processRunner.RunAsync(
            new ProcessRequest
            {
                FileName = adbInfo.Path,
                Arguments = arguments,
                StandardInputText = standardInputText,
                Timeout = TimeSpan.FromSeconds(timeoutSeconds),
                MaxOutputChars = 2 * 1024 * 1024,
                KillEntireProcessTree = false,
                Environment = AdbEnvironmentHelper.BuildOptionalEnvironment(),
                LogDescription = description,
            },
            cancellationToken).ConfigureAwait(false);

        if (processResult.Cancelled)
        {
            return Result<ProcessResult>.Failure(ErrorCode.Cancelled, "ADB command was cancelled.");
        }

        if (processResult.TimedOut)
        {
            return Result<ProcessResult>.Failure(
                ErrorCode.Timeout,
                $"ADB command timed out after {timeoutSeconds} seconds ({description}).");
        }

        if (processResult.StartFailed)
        {
            return Result<ProcessResult>.Failure(
                processResult.AccessDenied ? ErrorCode.PermissionDenied : ErrorCode.ToolStartFailed,
                processResult.AccessDenied ? "Permission denied while starting ADB." : "Failed to start ADB executable.",
                LogSanitizer.Sanitize(processResult.StartError));
        }

        return Result<ProcessResult>.Success(processResult);
    }

    private static string CombineStreams(ProcessResult result) =>
        string.IsNullOrWhiteSpace(result.StandardError)
            ? result.StandardOutput
            : string.IsNullOrWhiteSpace(result.StandardOutput)
                ? result.StandardError
                : $"{result.StandardOutput}\n{result.StandardError}";

    private static ErrorInfo ClassifyCommandFailure(ProcessResult result, string description)
    {
        var raw = string.IsNullOrWhiteSpace(result.StandardError)
            ? result.StandardOutput
            : result.StandardError;
        var details = LogSanitizer.Sanitize($"ExitCode={result.ExitCode}; {raw.Trim()}");

        if (raw.Contains("device unauthorized", StringComparison.OrdinalIgnoreCase))
        {
            return new ErrorInfo(
                ErrorCode.DeviceUnauthorized,
                "USB debugging is not authorized on this device. Accept the RSA prompt on the phone screen.",
                details);
        }

        if (raw.Contains("device offline", StringComparison.OrdinalIgnoreCase))
        {
            return new ErrorInfo(
                ErrorCode.DeviceOffline,
                "The target device is currently offline.",
                details);
        }

        if (raw.Contains("not found", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("no devices/emulators found", StringComparison.OrdinalIgnoreCase))
        {
            return new ErrorInfo(
                ErrorCode.DeviceNotFound,
                "The target device disconnected or could not be found.",
                details);
        }

        if (raw.Contains("insufficient permissions", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("Permission denied", StringComparison.OrdinalIgnoreCase))
        {
            return new ErrorInfo(
                ErrorCode.PermissionDenied,
                "Host or device denied permission for the requested ADB operation.",
                details);
        }

        return new ErrorInfo(
            ErrorCode.CommandFailed,
            $"ADB command failed ({description}).",
            details);
    }
}
