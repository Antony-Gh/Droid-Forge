using System.Text.RegularExpressions;
using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using DroidForge.Infrastructure.Adb;
using DroidForge.Infrastructure.Security;
using Microsoft.Win32;

namespace DroidForge.Infrastructure.Samsung;

/// <summary>
/// Legitimate Samsung diagnostics &amp; Download-Mode (Odin / Heimdall) flashing client.
/// Strictly excludes any FRP bypass, lock-screen removal, or security circumvention logic.
/// </summary>
public sealed partial class SamsungDownloadFlashClient(
    IAdbClient adbClient,
    IToolRegistry toolRegistry,
    IProcessRunner processRunner,
    ISettingsService settingsService,
    TimeProvider timeProvider,
    ILokeUsbChannelFactory? lokeChannelFactory = null) : ISamsungDownloadFlashClient
{
    public async Task<Result<SamsungDeviceDiagnostics>> ReadSamsungAdbDiagnosticsAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default)
    {
        var propsRes = await adbClient.GetPropertiesAsync(serial, cancellationToken).ConfigureAwait(false);
        if (!propsRes.IsSuccess)
        {
            return Result<SamsungDeviceDiagnostics>.Failure(propsRes.Error);
        }

        var map = propsRes.Value.ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);

        static string? Pick(IReadOnlyDictionary<string, string> m, params string[] keys)
        {
            foreach (var k in keys)
            {
                if (m.TryGetValue(k, out var val) && !string.IsNullOrWhiteSpace(val))
                {
                    return val.Trim();
                }
            }
            return null;
        }

        var model = Pick(map, "ro.product.model", "ro.product.odm.model", "ro.product.system.model");
        var productName = Pick(map, "ro.product.name", "ro.product.device", "ro.product.system.device");
        var salesCode = Pick(map, "ro.csc.sales_code", "persist.sys.csc.sales_code", "mdc.sys.omc_sales_code", "ro.boot.sales_code");
        var bootloader = Pick(map, "ro.boot.bootloader", "ro.bootloader");
        var baseband = Pick(map, "gsm.version.baseband", "ril.sw_ver");
        var pda = Pick(map, "ro.build.PDA", "ro.build.version.incremental", "ro.build.display.id");
        var knoxRaw = Pick(map, "ro.boot.warranty_bit", "ro.warranty_bit");
        var carrierId = Pick(map, "ro.boot.carrierid", "persist.radio.sib16_support");

        int? knoxBit = null;
        if (!string.IsNullOrWhiteSpace(knoxRaw))
        {
            var trimmed = knoxRaw.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? knoxRaw[2..] : knoxRaw;
            if (int.TryParse(trimmed, System.Globalization.NumberStyles.HexNumber, null, out var parsedHex))
            {
                knoxBit = parsedHex;
            }
        }

        return Result<SamsungDeviceDiagnostics>.Success(new SamsungDeviceDiagnostics(
            DeviceSerial: serial.Value,
            Model: model,
            ProductName: productName,
            SalesCodeCsc: salesCode,
            BootloaderVersion: bootloader,
            BasebandVersion: baseband,
            PdaBuildVersion: pda,
            KnoxWarrantyBit: knoxBit,
            CarrierId: carrierId,
            SupportsDownloadModeReboot: true,
            CapturedAt: timeProvider.GetUtcNow()));
    }

    public async Task<Result> RebootToDownloadModeAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default)
    {
        var adb = toolRegistry.Get(ToolKind.Adb);
        if (!adb.IsAvailable || string.IsNullOrWhiteSpace(adb.Path))
        {
            return Result.Failure(
                adb.Status is ToolStatus.Invalid or ToolStatus.ConfiguredPathInvalid ? ErrorCode.ToolInvalid : ErrorCode.ToolNotFound,
                adb.Message ?? "ADB executable is not available.");
        }

        var timeout = TimeSpan.FromSeconds(Math.Clamp(settingsService.Current.CommandTimeoutSeconds, 5, 60));
        var res = await processRunner.RunAsync(
            new ProcessRequest
            {
                FileName = adb.Path,
                Arguments = ["-s", serial.Value, "reboot", "download"],
                Timeout = timeout,
                MaxOutputChars = 64 * 1024,
                Environment = AdbEnvironmentHelper.BuildOptionalEnvironment(),
                LogDescription = "adb reboot download",
            },
            cancellationToken).ConfigureAwait(false);

        if (res.Cancelled) return Result.Failure(ErrorCode.Cancelled, "Reboot to Download Mode cancelled.");
        if (res.TimedOut) return Result.Failure(ErrorCode.Timeout, "Timed out executing adb reboot download.");
        if (res.StartFailed) return Result.Failure(ErrorCode.ToolStartFailed, res.StartError ?? "Failed to start ADB.");
        if (res.ExitCode != 0)
        {
            var err = string.IsNullOrWhiteSpace(res.StandardError) ? res.StandardOutput : res.StandardError;
            return Result.Failure(ErrorCode.CommandFailed, $"Failed to reboot into Samsung Download Mode: {err.Trim()}", LogSanitizer.Sanitize(err));
        }

        return Result.Success();
    }

    public Task<Result<SamsungDownloadDeviceInfo>> DetectDownloadModeDeviceAsync(
        CancellationToken cancellationToken = default) =>
        DetectDownloadModeDeviceAsync(SamsungOdinTransportMode.Auto, cancellationToken);

    public async Task<Result<SamsungDownloadDeviceInfo>> DetectDownloadModeDeviceAsync(
        SamsungOdinTransportMode transportMode,
        CancellationToken cancellationToken = default)
    {
        var heimdall = toolRegistry.Get(ToolKind.Heimdall);
        if (transportMode != SamsungOdinTransportMode.NativeLokeUsb &&
            heimdall.IsAvailable && !string.IsNullOrWhiteSpace(heimdall.Path))
        {
            var detectRes = await processRunner.RunAsync(
                new ProcessRequest
                {
                    FileName = heimdall.Path,
                    Arguments = ["detect"],
                    Timeout = TimeSpan.FromSeconds(10),
                    MaxOutputChars = 32 * 1024,
                    Environment = AdbEnvironmentHelper.BuildOptionalEnvironment(),
                    LogDescription = "heimdall detect",
                },
                cancellationToken).ConfigureAwait(false);

            if (!detectRes.Cancelled && !detectRes.TimedOut && !detectRes.StartFailed && detectRes.ExitCode == 0)
            {
                return Result<SamsungDownloadDeviceInfo>.Success(new SamsungDownloadDeviceInfo(
                    IsDownloadDeviceDetected: true,
                    DetectionMethod: "Heimdall (Loke/Odin USB)",
                    UsbVidPid: "VID_04E8",
                    Description: "Samsung device detected in Download Mode via Heimdall.",
                    HeimdallAvailable: true,
                    HeimdallVersion: heimdall.Version,
                    HeimdallPath: heimdall.Path,
                    CheckedAt: timeProvider.GetUtcNow()));
            }
        }

        if (transportMode != SamsungOdinTransportMode.HeimdallCli && lokeChannelFactory is not null)
        {
            var openRes = await lokeChannelFactory.TryOpenChannelAsync(cancellationToken).ConfigureAwait(false);
            if (openRes.IsSuccess)
            {
                await using var channel = openRes.Value;
                var sessionRes = await LokeNativeSessionRunner.PerformHandshakeAndBeginSessionAsync(channel, cancellationToken)
                    .ConfigureAwait(false);
                if (sessionRes.IsSuccess)
                {
                    return Result<SamsungDownloadDeviceInfo>.Success(new SamsungDownloadDeviceInfo(
                        IsDownloadDeviceDetected: true,
                        DetectionMethod: OperatingSystem.IsWindows()
                            ? "Native Loke USB (WinUSB ODIN/LOKE)"
                            : "Native Loke USB (libusb-1.0 ODIN/LOKE)",
                        UsbVidPid: "VID_04E8",
                        Description: OperatingSystem.IsWindows()
                            ? "Samsung Download Mode handshake ('ODIN' -> 'LOKE') succeeded over Native WinUSB channel."
                            : "Samsung Download Mode handshake ('ODIN' -> 'LOKE') succeeded over Native libusb-1.0 channel.",
                        HeimdallAvailable: heimdall.IsAvailable,
                        HeimdallVersion: heimdall.Version,
                        HeimdallPath: heimdall.Path,
                        CheckedAt: timeProvider.GetUtcNow()));
                }
            }
        }

        if (OperatingSystem.IsWindows())
        {
            var usbMatch = ProbeWindowsSamsungDownloadUsbRegistry();
            if (usbMatch is not null)
            {
                return Result<SamsungDownloadDeviceInfo>.Success(new SamsungDownloadDeviceInfo(
                    IsDownloadDeviceDetected: true,
                    DetectionMethod: "Windows USB Enum (VID_04E8)",
                    UsbVidPid: usbMatch,
                    Description: "Samsung USB composite/download interface detected on host.",
                    HeimdallAvailable: heimdall.IsAvailable,
                    HeimdallVersion: heimdall.Version,
                    HeimdallPath: heimdall.Path,
                    CheckedAt: timeProvider.GetUtcNow()));
            }
        }

        var nativeSetupHint = OperatingSystem.IsWindows()
            ? "Bind WinUSB via Zadig or switch transport to Auto/Heimdall."
            : OperatingSystem.IsMacOS()
                ? "Install libusb ('brew install libusb') and allow USB accessory access, or switch transport to Heimdall."
                : "Install libusb-1.0 and add udev rule SUBSYSTEM==\"usb\", ATTR{idVendor}==\"04e8\", MODE=\"0666\", or switch transport to Heimdall.";

        return Result<SamsungDownloadDeviceInfo>.Success(new SamsungDownloadDeviceInfo(
            IsDownloadDeviceDetected: false,
            DetectionMethod: transportMode == SamsungOdinTransportMode.NativeLokeUsb
                ? (OperatingSystem.IsWindows() ? "Native Loke WinUSB Probe" : "Native Loke libusb-1.0 Probe")
                : heimdall.IsAvailable ? "Heimdall Detect" : "Passive USB Probe",
            UsbVidPid: null,
            Description: transportMode == SamsungOdinTransportMode.NativeLokeUsb
                ? $"No Samsung Download Mode interface detected over native USB. {nativeSetupHint}"
                : heimdall.IsAvailable
                    ? "No Samsung Download Mode device detected. Boot the device into Download Mode and verify USB driver / permissions."
                    : $"Heimdall executable not found and no Native Loke USB target detected. {nativeSetupHint}",
            HeimdallAvailable: heimdall.IsAvailable,
            HeimdallVersion: heimdall.Version,
            HeimdallPath: heimdall.Path,
            CheckedAt: timeProvider.GetUtcNow()));
    }

    public Task<Result<string>> ReadPitAsync(
        string? outputPitPath = null,
        CancellationToken cancellationToken = default) =>
        ReadPitAsync(outputPitPath, SamsungOdinTransportMode.Auto, cancellationToken);

    public async Task<Result<string>> ReadPitAsync(
        string? outputPitPath,
        SamsungOdinTransportMode transportMode,
        CancellationToken cancellationToken = default)
    {
        var heimdall = toolRegistry.Get(ToolKind.Heimdall);
        if (transportMode == SamsungOdinTransportMode.NativeLokeUsb ||
            (transportMode == SamsungOdinTransportMode.Auto && !heimdall.IsAvailable && lokeChannelFactory is not null))
        {
            if (lokeChannelFactory is null)
            {
                return Result<string>.Failure(ErrorCode.ToolNotFound, "Native Loke USB transport factory is not configured.");
            }

            var openRes = await lokeChannelFactory.TryOpenChannelAsync(cancellationToken).ConfigureAwait(false);
            if (!openRes.IsSuccess)
            {
                return Result<string>.Failure(openRes.Error);
            }

            await using var channel = openRes.Value;
            var pitRes = await LokeNativeSessionRunner.ReadAndParsePitAsync(channel, outputPitPath, cancellationToken)
                .ConfigureAwait(false);
            return pitRes.IsSuccess
                ? Result<string>.Success(SamsungBinaryPitParser.FormatAsText(pitRes.Value))
                : Result<string>.Failure(pitRes.Error);
        }

        var args = new List<string> { "print-pit", "--no-reboot" };
        if (!string.IsNullOrWhiteSpace(outputPitPath))
        {
            args.Add("--output");
            args.Add(outputPitPath);
        }

        return await RunHeimdallAsync(args, "heimdall print-pit", TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
    }

    public Task<Result<string>> FlashOdinPartitionsAsync(
        IReadOnlyDictionary<string, string> partitionImagePaths,
        string? pitPath = null,
        bool noReboot = false,
        CancellationToken cancellationToken = default) =>
        FlashOdinPartitionsAsync(partitionImagePaths, pitPath, noReboot, SamsungOdinTransportMode.Auto, cancellationToken);

    public Task<Result<string>> FlashOdinPartitionsAsync(
        IReadOnlyDictionary<string, string> partitionImagePaths,
        string? pitPath,
        bool noReboot,
        SamsungOdinTransportMode transportMode,
        CancellationToken cancellationToken = default) =>
        FlashOdinPartitionsAsync(partitionImagePaths, pitPath, noReboot, transportMode, progress: null, cancellationToken);

    public async Task<Result<string>> FlashOdinPartitionsAsync(
        IReadOnlyDictionary<string, string> partitionImagePaths,
        string? pitPath,
        bool noReboot,
        SamsungOdinTransportMode transportMode,
        IProgress<SamsungFlashProgress>? progress,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(partitionImagePaths);
        if (partitionImagePaths.Count == 0)
        {
            return Result<string>.Failure(ErrorCode.ValidationFailed, "No partition images provided for Samsung Download Mode flash.");
        }

        var heimdall = toolRegistry.Get(ToolKind.Heimdall);
        if (transportMode == SamsungOdinTransportMode.NativeLokeUsb ||
            (transportMode == SamsungOdinTransportMode.Auto && !heimdall.IsAvailable && lokeChannelFactory is not null))
        {
            if (lokeChannelFactory is null)
            {
                return Result<string>.Failure(ErrorCode.ToolNotFound, "Native Loke USB transport factory is not configured.");
            }

            var openRes = await lokeChannelFactory.TryOpenChannelAsync(cancellationToken).ConfigureAwait(false);
            if (!openRes.IsSuccess)
            {
                return Result<string>.Failure(openRes.Error);
            }

            await using var channel = openRes.Value;
            return await LokeNativeSessionRunner.FlashPartitionsAsync(channel, partitionImagePaths, pitPath, noReboot, progress, cancellationToken)
                .ConfigureAwait(false);
        }

        var args = new List<string> { "flash" };
        if (!string.IsNullOrWhiteSpace(pitPath))
        {
            if (!File.Exists(pitPath))
            {
                return Result<string>.Failure(ErrorCode.ValidationFailed, $"Selected PIT file does not exist: '{pitPath}'.");
            }

            args.Add("--pit");
            args.Add(pitPath);
        }

        long totalBytes = 0;
        var ordered = partitionImagePaths.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var (part, file) in ordered)
        {
            var cleanPart = part.Trim().ToUpperInvariant();
            if (!ValidPartitionFlag().IsMatch(cleanPart))
            {
                return Result<string>.Failure(ErrorCode.ValidationFailed, $"Invalid Samsung partition name: '{part}'.");
            }

            if (string.IsNullOrWhiteSpace(file) || !File.Exists(file))
            {
                return Result<string>.Failure(ErrorCode.ValidationFailed, $"Partition image missing on disk for '{cleanPart}': '{file}'.");
            }

            totalBytes += new FileInfo(file).Length;
            args.Add($"--{cleanPart}");
            args.Add(file);
        }

        if (noReboot)
        {
            args.Add("--no-reboot");
        }

        progress?.Report(new SamsungFlashProgress(
            0,
            totalBytes,
            ordered[0].Key.ToUpperInvariant(),
            15.0,
            $"Uploading {ordered.Count} partition(s) ({totalBytes:N0} B) via Heimdall..."));
        var res = await RunHeimdallAsync(args, $"heimdall flash ({partitionImagePaths.Count} partition(s))", TimeSpan.FromMinutes(20), cancellationToken)
            .ConfigureAwait(false);
        if (res.IsSuccess)
        {
            progress?.Report(new SamsungFlashProgress(
                totalBytes,
                totalBytes,
                ordered[^1].Key.ToUpperInvariant(),
                100.0,
                $"Completed {ordered.Count} partition(s) ({totalBytes:N0} B) via Heimdall."));
        }

        return res;
    }

    private async Task<Result<string>> RunHeimdallAsync(
        IReadOnlyList<string> args,
        string description,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var heimdall = toolRegistry.Get(ToolKind.Heimdall);
        if (!heimdall.IsAvailable || string.IsNullOrWhiteSpace(heimdall.Path))
        {
            return Result<string>.Failure(
                heimdall.Status is ToolStatus.Invalid or ToolStatus.ConfiguredPathInvalid ? ErrorCode.ToolInvalid : ErrorCode.ToolNotFound,
                heimdall.Message ?? "Heimdall executable was not found. Configure Heimdall path in Settings or install Heimdall.");
        }

        var res = await processRunner.RunAsync(
            new ProcessRequest
            {
                FileName = heimdall.Path,
                Arguments = args,
                Timeout = timeout,
                MaxOutputChars = 2 * 1024 * 1024,
                KillEntireProcessTree = false,
                Environment = AdbEnvironmentHelper.BuildOptionalEnvironment(),
                LogDescription = description,
            },
            cancellationToken).ConfigureAwait(false);

        if (res.Cancelled) return Result<string>.Failure(ErrorCode.Cancelled, "Samsung Download Mode operation cancelled.");
        if (res.TimedOut) return Result<string>.Failure(ErrorCode.Timeout, $"Heimdall operation timed out ({description}).");
        if (res.StartFailed) return Result<string>.Failure(ErrorCode.ToolStartFailed, res.StartError ?? "Failed to start Heimdall.");

        var combined = string.IsNullOrWhiteSpace(res.StandardError)
            ? res.StandardOutput
            : $"{res.StandardOutput}\n{res.StandardError}".Trim();

        if (res.ExitCode != 0)
        {
            return Result<string>.Failure(ErrorCode.CommandFailed, $"Heimdall failed ({description}): {combined}", LogSanitizer.Sanitize(combined));
        }

        return Result<string>.Success(combined);
    }

    private static string? ProbeWindowsSamsungDownloadUsbRegistry()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            using var usbRoot = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB");
            if (usbRoot is null)
            {
                return null;
            }

            foreach (var subName in usbRoot.GetSubKeyNames())
            {
                if (!subName.StartsWith("VID_04E8", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (subName.Contains("PID_685D", StringComparison.OrdinalIgnoreCase)
                    || subName.Contains("PID_6601", StringComparison.OrdinalIgnoreCase)
                    || subName.Contains("PID_68C3", StringComparison.OrdinalIgnoreCase))
                {
                    return subName;
                }
            }
        }
        catch
        {
            // Passive best-effort check.
        }

        return null;
    }

    [GeneratedRegex(@"^[A-Z0-9._-]{1,32}$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidPartitionFlag();
}
