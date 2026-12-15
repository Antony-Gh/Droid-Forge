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

    public async Task<Result<DeveloperQuickState>> GetDeveloperQuickStateAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default)
    {
        var stayAwakeTask = ExecuteDeviceAdbAsync(serial, ["shell", "settings", "get", "global", "stay_on_while_plugged_in"], "adb shell settings get stay_on_while_plugged_in", cancellationToken);
        var animTask = ExecuteDeviceAdbAsync(serial, ["shell", "settings", "get", "global", "window_animation_scale"], "adb shell settings get window_animation_scale", cancellationToken);
        var layoutTask = ExecuteDeviceAdbAsync(serial, ["shell", "getprop", "debug.layout"], "adb shell getprop debug.layout", cancellationToken);
        var activityTask = ExecuteDeviceAdbAsync(serial, ["shell", "dumpsys", "activity", "activities"], "adb shell dumpsys activity activities", cancellationToken);
        var wmSizeTask = ExecuteDeviceAdbAsync(serial, ["shell", "wm", "size"], "adb shell wm size", cancellationToken);
        var wmDensityTask = ExecuteDeviceAdbAsync(serial, ["shell", "wm", "density"], "adb shell wm density", cancellationToken);

        await Task.WhenAll(stayAwakeTask, animTask, layoutTask, activityTask, wmSizeTask, wmDensityTask).ConfigureAwait(false);

        var stayRes = await stayAwakeTask.ConfigureAwait(false);
        var animRes = await animTask.ConfigureAwait(false);
        var layoutRes = await layoutTask.ConfigureAwait(false);
        var actRes = await activityTask.ConfigureAwait(false);
        var sizeRes = await wmSizeTask.ConfigureAwait(false);
        var densityRes = await wmDensityTask.ConfigureAwait(false);

        if (!stayRes.IsSuccess && !animRes.IsSuccess && !actRes.IsSuccess)
        {
            return Result<DeveloperQuickState>.Failure(stayRes.Error);
        }

        bool? stayAwake = stayRes.IsSuccess
            ? stayRes.Value.StandardOutput.Trim() switch
            {
                "0" => false,
                "1" or "2" or "3" or "4" or "7" => true,
                _ => null,
            }
            : null;

        var animRaw = animRes.IsSuccess ? animRes.Value.StandardOutput.Trim() : null;
        var animDisplay = string.IsNullOrWhiteSpace(animRaw) || string.Equals(animRaw, "null", StringComparison.OrdinalIgnoreCase)
            ? "1.0x (default)"
            : $"{animRaw}x";

        bool? showLayout = layoutRes.IsSuccess
            ? layoutRes.Value.StandardOutput.Trim() switch
            {
                "true" or "1" => true,
                "false" or "0" or "" => false,
                _ => null,
            }
            : null;

        var topActivity = actRes.IsSuccess ? AdbParsers.ParseTopResumedActivity(actRes.Value.StandardOutput) : null;
        var displayGeo = AdbParsers.ParseDisplayGeometry(
            sizeRes.IsSuccess ? sizeRes.Value.StandardOutput : null,
            densityRes.IsSuccess ? densityRes.Value.StandardOutput : null);

        return Result<DeveloperQuickState>.Success(new DeveloperQuickState(
            stayAwake,
            animDisplay,
            showLayout,
            topActivity,
            displayGeo));
    }

    public async Task<Result> SetStayAwakeWhilePluggedAsync(
        DeviceSerial serial,
        bool stayAwake,
        CancellationToken cancellationToken = default)
    {
        var value = stayAwake ? "3" : "0";
        var exec = await ExecuteDeviceAdbAsync(
            serial,
            ["shell", "settings", "put", "global", "stay_on_while_plugged_in", value],
            $"adb shell settings put global stay_on_while_plugged_in {value}",
            cancellationToken).ConfigureAwait(false);
        return exec.IsSuccess ? Result.Success() : Result.Failure(exec.Error);
    }

    public async Task<Result> SetAnimationScalesAsync(
        DeviceSerial serial,
        DeveloperAnimationScale scale,
        CancellationToken cancellationToken = default)
    {
        var scaleText = scale switch
        {
            DeveloperAnimationScale.Off => "0.0",
            DeveloperAnimationScale.Half => "0.5",
            DeveloperAnimationScale.Normal => "1.0",
            _ => "1.0",
        };

        string[] keys = ["window_animation_scale", "transition_animation_scale", "animator_duration_scale"];
        foreach (var key in keys)
        {
            var exec = await ExecuteDeviceAdbAsync(
                serial,
                ["shell", "settings", "put", "global", key, scaleText],
                $"adb shell settings put global {key} {scaleText}",
                cancellationToken).ConfigureAwait(false);
            if (!exec.IsSuccess)
            {
                return Result.Failure(exec.Error);
            }
        }

        return Result.Success();
    }

    public async Task<Result> SetLayoutBoundsAsync(
        DeviceSerial serial,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        var value = enabled ? "true" : "false";
        var exec = await ExecuteDeviceAdbAsync(
            serial,
            ["shell", "setprop", "debug.layout", value],
            $"adb shell setprop debug.layout {value}",
            cancellationToken).ConfigureAwait(false);
        if (!exec.IsSuccess)
        {
            return Result.Failure(exec.Error);
        }

        // Notify SurfaceFlinger / ActivityManager sysprops watcher so layout bounds redraw immediately.
        _ = await ExecuteDeviceAdbAsync(
            serial,
            ["shell", "service", "call", "activity", "1599295570"],
            "adb shell service call activity SYSPROPS_TRANSACTION",
            cancellationToken).ConfigureAwait(false);

        return Result.Success();
    }

    public async Task<Result> ResetDisplaySizeAndDensityAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default)
    {
        var sizeRes = await ExecuteDeviceAdbAsync(serial, ["shell", "wm", "size", "reset"], "adb shell wm size reset", cancellationToken)
            .ConfigureAwait(false);
        if (!sizeRes.IsSuccess)
        {
            return Result.Failure(sizeRes.Error);
        }

        var densityRes = await ExecuteDeviceAdbAsync(serial, ["shell", "wm", "density", "reset"], "adb shell wm density reset", cancellationToken)
            .ConfigureAwait(false);
        return densityRes.IsSuccess ? Result.Success() : Result.Failure(densityRes.Error);
    }

    public async Task<Result<string>> QueryContentProviderAsync(
        DeviceSerial serial,
        PimDataKind kind,
        CancellationToken cancellationToken = default)
    {
        var uri = kind switch
        {
            PimDataKind.Contacts => "content://contacts/phones/",
            PimDataKind.SmsMessages => "content://sms/",
            PimDataKind.CallLogs => "content://call_log/calls/",
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported PIM content provider."),
        };

        var exec = await ExecuteDeviceAdbAsync(
            serial,
            ["shell", "content", "query", "--uri", uri],
            $"adb shell content query --uri {uri}",
            cancellationToken).ConfigureAwait(false);

        return exec.IsSuccess
            ? Result<string>.Success(exec.Value.StandardOutput)
            : Result<string>.Failure(exec.Error);
    }

    public async Task<Result<IReadOnlyList<AdbPortForwardRule>>> ListPortForwardsAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default)
    {
        var rules = new List<AdbPortForwardRule>();

        var forwardRes = await ExecuteDeviceAdbAsync(
            serial,
            ["forward", "--list"],
            "adb forward --list",
            cancellationToken).ConfigureAwait(false);
        if (!forwardRes.IsSuccess)
        {
            return Result<IReadOnlyList<AdbPortForwardRule>>.Failure(forwardRes.Error);
        }

        rules.AddRange(ParsePortForwardOutput(forwardRes.Value.StandardOutput, AdbForwardDirection.Forward, serial.Value));

        var reverseRes = await ExecuteDeviceAdbAsync(
            serial,
            ["reverse", "--list"],
            "adb reverse --list",
            cancellationToken).ConfigureAwait(false);
        if (reverseRes.IsSuccess)
        {
            rules.AddRange(ParsePortForwardOutput(reverseRes.Value.StandardOutput, AdbForwardDirection.Reverse, serial.Value));
        }

        return Result<IReadOnlyList<AdbPortForwardRule>>.Success(rules);
    }

    public async Task<Result> AddPortForwardAsync(
        DeviceSerial serial,
        AdbForwardDirection direction,
        int hostPort,
        int devicePort,
        CancellationToken cancellationToken = default)
    {
        if (hostPort is < 1 or > 65535 || devicePort is < 1 or > 65535)
        {
            return Result.Failure(ErrorCode.ValidationFailed, "TCP port numbers must be between 1 and 65535.");
        }

        IReadOnlyList<string> args = direction == AdbForwardDirection.Forward
            ? ["forward", $"tcp:{hostPort}", $"tcp:{devicePort}"]
            : ["reverse", $"tcp:{devicePort}", $"tcp:{hostPort}"];
        var desc = direction == AdbForwardDirection.Forward ? "adb forward" : "adb reverse";

        var exec = await ExecuteDeviceAdbAsync(serial, args, desc, cancellationToken).ConfigureAwait(false);
        return exec.IsSuccess ? Result.Success() : Result.Failure(exec.Error);
    }

    public async Task<Result<string>> EnableTcpIpModeAsync(
        DeviceSerial serial,
        int port = 5555,
        CancellationToken cancellationToken = default)
    {
        if (port is < 1024 or > 65535)
        {
            return Result<string>.Failure(
                ErrorCode.ValidationFailed,
                "ADB TCP/IP port must be between 1024 and 65535 (default: 5555).");
        }

        var portText = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var exec = await ExecuteDeviceAdbAsync(serial, ["tcpip", portText], $"adb tcpip {portText}", cancellationToken)
            .ConfigureAwait(false);
        return InterpretTransportModeResult(exec, $"restarting in TCP mode port: {portText}");
    }

    public Task<Result<string>> SwitchToUsbModeAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default) =>
        SwitchToUsbModeCoreAsync(serial, cancellationToken);

    public async Task<Result<int>> ForwardLocalAbstractAsync(
        DeviceSerial serial,
        string abstractSocketName,
        CancellationToken cancellationToken = default)
    {
        if (!IsSafeIdentifier(abstractSocketName))
        {
            return Result<int>.Failure(
                ErrorCode.ValidationFailed,
                "Abstract socket name may contain only ASCII letters, digits, '_', '-', and '.'.");
        }

        var exec = await ExecuteDeviceAdbAsync(
            serial,
            ["forward", "tcp:0", $"localabstract:{abstractSocketName}"],
            $"adb forward tcp:0 localabstract:{abstractSocketName}",
            cancellationToken).ConfigureAwait(false);

        if (!exec.IsSuccess)
        {
            return Result<int>.Failure(exec.Error);
        }

        var portText = exec.Value.StandardOutput.Trim();
        if (!int.TryParse(portText, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var assignedPort)
            || assignedPort is < 1 or > 65535)
        {
            return Result<int>.Failure(
                ErrorCode.MalformedOutput,
                $"ADB forward did not return a valid loopback TCP port (received '{portText}').");
        }

        return Result<int>.Success(assignedPort);
    }

    public async Task<Result> LaunchCompanionServiceAsync(
        DeviceSerial serial,
        AndroidPackageName packageName,
        string serviceClassName,
        CompanionToken sessionToken,
        CancellationToken cancellationToken = default)
    {
        if (!IsSafeIdentifier(serviceClassName))
        {
            return Result.Failure(
                ErrorCode.ValidationFailed,
                "Invalid companion service component name.");
        }

        var secret = sessionToken.ExposeSecret();
        if (string.IsNullOrEmpty(secret))
        {
            return Result.Failure(ErrorCode.ValidationFailed, "Companion session token cannot be empty.");
        }

        var component = $"{packageName.Value}/{serviceClassName}";
        var exec = await ExecuteDeviceAdbAsync(
            serial,
            ["shell", "am", "start-foreground-service", "-n", component, "--es", "df_token", secret],
            $"adb shell am start-foreground-service -n {component} (token redacted)",
            cancellationToken).ConfigureAwait(false);

        if (!exec.IsSuccess)
        {
            return Result.Failure(exec.Error);
        }

        var combined = CombineStreams(exec.Value);
        if (combined.Contains("Error:", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("Exception", StringComparison.OrdinalIgnoreCase))
        {
            return Result.Failure(ErrorCode.CommandFailed, combined.Trim());
        }

        return Result.Success();
    }

    private static bool IsSafeIdentifier(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 160 || value[0] == '-')
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch is '_' or '.' or '-')
            {
                continue;
            }

            return false;
        }

        return true;
    }

    private async Task<Result<string>> SwitchToUsbModeCoreAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken)
    {
        var exec = await ExecuteDeviceAdbAsync(serial, ["usb"], "adb usb", cancellationToken)
            .ConfigureAwait(false);
        return InterpretTransportModeResult(exec, "restarting in USB mode");
    }

    private static Result<string> InterpretTransportModeResult(Result<ProcessResult> exec, string defaultSummary)
    {
        if (!exec.IsSuccess)
        {
            return Result<string>.Failure(exec.Error);
        }

        var summary = CombineStreams(exec.Value).Trim();
        if (summary.Contains("error:", StringComparison.OrdinalIgnoreCase))
        {
            return Result<string>.Failure(ErrorCode.CommandFailed, summary);
        }

        return Result<string>.Success(string.IsNullOrWhiteSpace(summary) ? defaultSummary : summary);
    }

    public async Task<Result> RemovePortForwardAsync(
        DeviceSerial serial,
        AdbPortForwardRule rule,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rule);

        if (!rule.CanRemoveByPort)
        {
            return Result.Failure(
                ErrorCode.ValidationFailed,
                "Only numeric TCP port forwarding rules (1–65535) can be removed safely.");
        }

        IReadOnlyList<string> args = rule.Direction == AdbForwardDirection.Forward
            ? ["forward", "--remove", $"tcp:{rule.HostPort}"]
            : ["reverse", "--remove", $"tcp:{rule.DevicePort}"];
        var desc = rule.Direction == AdbForwardDirection.Forward ? "adb forward --remove" : "adb reverse --remove";

        var exec = await ExecuteDeviceAdbAsync(serial, args, desc, cancellationToken).ConfigureAwait(false);
        return exec.IsSuccess ? Result.Success() : Result.Failure(exec.Error);
    }

    public static IReadOnlyList<AdbPortForwardRule> ParsePortForwardOutput(
        string? output,
        AdbForwardDirection direction,
        string? expectedSerial = null)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return [];
        }

        var rules = new List<AdbPortForwardRule>();
        var lines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var line in lines)
        {
            var tokens = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            string specA;
            string specB;
            if (tokens.Length == 2)
            {
                specA = tokens[0];
                specB = tokens[1];
            }
            else if (tokens.Length >= 3)
            {
                if (direction == AdbForwardDirection.Forward
                    && !string.IsNullOrWhiteSpace(expectedSerial)
                    && !string.Equals(tokens[0], expectedSerial, StringComparison.Ordinal))
                {
                    continue;
                }

                specA = tokens[1];
                specB = tokens[2];
            }
            else
            {
                continue;
            }

            if (direction == AdbForwardDirection.Forward)
            {
                rules.Add(new AdbPortForwardRule(
                    Direction: AdbForwardDirection.Forward,
                    HostPort: TryParseTcpPort(specA),
                    DevicePort: TryParseTcpPort(specB),
                    RawLocalSpec: specA,
                    RawRemoteSpec: specB));
            }
            else
            {
                // adb reverse --list format: <transport> <remote-on-device> <local-on-host>
                rules.Add(new AdbPortForwardRule(
                    Direction: AdbForwardDirection.Reverse,
                    HostPort: TryParseTcpPort(specB),
                    DevicePort: TryParseTcpPort(specA),
                    RawLocalSpec: specB,
                    RawRemoteSpec: specA));
            }
        }

        return rules;
    }

    private static int TryParseTcpPort(string spec)
    {
        if (spec.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(spec.AsSpan(4), out var port)
            && port is >= 1 and <= 65535)
        {
            return port;
        }

        return 0;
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
