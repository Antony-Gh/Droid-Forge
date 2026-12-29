using System.Text.Json;
using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;

namespace DroidForge.Cli;

public sealed partial class CliCommandDispatcher
{
    private async Task<int> RunOdinAsync(string[] args, bool yes, CancellationToken cancellationToken)
    {
        var jsonMode = HasFlag(args, "--json");
        if (args.Length == 0 || IsHelpFlag(args[0]))
        {
            await stdout.WriteLineAsync("Usage: droidforge-cli odin <info|detect|pit|inspect|validate|flash|wrap-boot> [options]").ConfigureAwait(false);
            return 0;
        }

        if (samsungOdinService is null)
        {
            return await EmitCommandErrorAsync(
                jsonMode,
                command: "odin",
                code: "Unavailable",
                message: "Samsung Odin service is not configured in this CLI host.",
                exitCode: 3,
                plainTextMessage: "Samsung Odin service is not configured.").ConfigureAwait(false);
        }

        var sub = args[0].Trim().ToLowerInvariant();
        var subArgs = args.Skip(1).ToArray();

        return sub switch
        {
            "info" => await RunOdinInfoAsync(subArgs, jsonMode, cancellationToken).ConfigureAwait(false),
            "detect" => await RunOdinDetectAsync(subArgs, jsonMode, cancellationToken).ConfigureAwait(false),
            "pit" => await RunOdinPitAsync(subArgs, jsonMode, cancellationToken).ConfigureAwait(false),
            "inspect" => await RunOdinInspectAsync(subArgs, jsonMode, cancellationToken).ConfigureAwait(false),
            "validate" => await RunOdinValidateAsync(subArgs, jsonMode, cancellationToken).ConfigureAwait(false),
            "flash" => await RunOdinFlashAsync(subArgs, yes, jsonMode, cancellationToken).ConfigureAwait(false),
            "wrap-boot" => await RunOdinWrapBootAsync(subArgs, jsonMode, cancellationToken).ConfigureAwait(false),
            _ => await EmitCommandErrorAsync(
                jsonMode,
                command: "odin",
                code: "UnknownCommand",
                message: $"Unknown odin subcommand '{sub}'. Run 'droidforge-cli odin --help' for usage.",
                exitCode: 2,
                plainTextMessage: $"Unknown odin subcommand '{sub}'.").ConfigureAwait(false),
        };
    }

    private async Task<int> RunOdinInfoAsync(string[] args, bool jsonMode, CancellationToken cancellationToken)
    {
        var serial = GetOptionValue(args, "--serial", "-s");
        if (string.IsNullOrWhiteSpace(serial))
        {
            return await EmitMissingSerialAsync("odin info", jsonMode).ConfigureAwait(false);
        }

        await PrepareDeviceListAsync(cancellationToken).ConfigureAwait(false);
        var res = await samsungOdinService!.ReadSamsungDiagnosticsAsync(serial, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "odin info", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}", serial).ConfigureAwait(false);
        }

        var d = res.Value;
        int? swRev = SamsungFirmwareSafetyParser.TryParseSwRevBinaryBit(d.BootloaderVersion ?? d.PdaBuildVersion, out var parsed)
            ? parsed
            : null;
        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(new
            {
                d.DeviceSerial,
                d.Model,
                d.ProductName,
                d.SalesCodeCsc,
                d.BootloaderVersion,
                d.BasebandVersion,
                d.PdaBuildVersion,
                d.KnoxSummary,
                SwRevBinary = swRev,
            }, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync($"Model={d.Model ?? "?"} CSC={d.SalesCodeCsc ?? "?"} BL={d.BootloaderVersion ?? "?"} SW_REV={(swRev.HasValue ? "U" + SamsungFirmwareSafetyParser.FormatSwRevChar(swRev.Value) : "?")} Knox={d.KnoxSummary}").ConfigureAwait(false);
        }

        return 0;
    }

    private async Task<int> RunOdinDetectAsync(string[] args, bool jsonMode, CancellationToken cancellationToken)
    {
        if (!TryParseTransportMode(GetOptionValue(args, "--transport"), out var transport))
        {
            return await EmitCommandErrorAsync(jsonMode, "odin detect", "InvalidUsage", "Invalid --transport value (expected auto, heimdall, or loke).", 2, "Invalid --transport value.").ConfigureAwait(false);
        }

        await toolRegistry.DetectAsync(cancellationToken).ConfigureAwait(false);
        var res = await samsungOdinService!.DetectDownloadModeDeviceAsync(transport, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "odin detect", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}").ConfigureAwait(false);
        }

        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(res.Value, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync($"{res.Value.Description} (Detected={res.Value.IsDownloadDeviceDetected}, Method={res.Value.DetectionMethod})").ConfigureAwait(false);
        }

        return res.Value.IsDownloadDeviceDetected ? 0 : 3;
    }

    private async Task<int> RunOdinPitAsync(string[] args, bool jsonMode, CancellationToken cancellationToken)
    {
        if (!TryParseTransportMode(GetOptionValue(args, "--transport"), out var transport))
        {
            return await EmitCommandErrorAsync(jsonMode, "odin pit", "InvalidUsage", "Invalid --transport value (expected auto, heimdall, or loke).", 2, "Invalid --transport value.").ConfigureAwait(false);
        }

        var outPath = GetOptionValue(args, "--out", "-o");
        string? validatedOut = null;
        if (!string.IsNullOrWhiteSpace(outPath) && !TryValidateHostOutputPath(outPath, out validatedOut, out var outErr))
        {
            return await EmitCommandErrorAsync(jsonMode, "odin pit", nameof(ErrorCode.ValidationFailed), outErr ?? "Invalid PIT output path.", 2, outErr ?? "Invalid PIT output path.").ConfigureAwait(false);
        }

        await toolRegistry.DetectAsync(cancellationToken).ConfigureAwait(false);
        var res = await samsungOdinService!.ReadPitAsync(validatedOut, transport, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "odin pit", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}").ConfigureAwait(false);
        }

        var entries = SamsungFirmwareSafetyParser.ParsePitEntries(res.Value);
        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(new { Command = "odin pit", EntryCount = entries.Count, Entries = entries, RawOutput = res.Value }, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync(res.Value).ConfigureAwait(false);
        }

        return 0;
    }

    private async Task<int> RunOdinInspectAsync(string[] args, bool jsonMode, CancellationToken cancellationToken)
    {
        var filePath = GetOptionValue(args, "--file", "-f");
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return await EmitCommandErrorAsync(jsonMode, "odin inspect", "InvalidUsage", "Missing required '--file <PATH>' argument.", 2, "Usage: droidforge-cli odin inspect --file <PATH> [--slot bl|ap|cp|csc|userdata|pit] [--json]").ConfigureAwait(false);
        }

        var slotRaw = GetOptionValue(args, "--slot");
        var slot = SamsungOdinSlot.Unknown;
        if (!string.IsNullOrWhiteSpace(slotRaw) && !Enum.TryParse(slotRaw, ignoreCase: true, out slot))
        {
            return await EmitCommandErrorAsync(jsonMode, "odin inspect", "InvalidUsage", $"Invalid '--slot' value '{slotRaw}'.", 2, $"Invalid '--slot' value '{slotRaw}'.").ConfigureAwait(false);
        }

        var res = await samsungOdinService!.InspectSlotPackageAsync(slot, filePath, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "odin inspect", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}").ConfigureAwait(false);
        }

        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(res.Value, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync($"Slot={res.Value.Slot} Entries={res.Value.Entries.Count} MD5Verified={res.Value.Md5Verified?.ToString() ?? "N/A"} SwRev={(res.Value.SwRevBinary.HasValue ? "U" + SamsungFirmwareSafetyParser.FormatSwRevChar(res.Value.SwRevBinary.Value) : "N/A")}").ConfigureAwait(false);
        }

        return res.Value.HasUnsafeEntries || res.Value.Md5Verified == false ? 4 : 0;
    }

    private async Task<int> RunOdinValidateAsync(string[] args, bool jsonMode, CancellationToken cancellationToken)
    {
        var (exitCode, slots, diag, downloadInfo, transport) = await PrepareOdinPlanInputsAsync("odin validate", args, jsonMode, cancellationToken).ConfigureAwait(false);
        if (exitCode != 0) return exitCode;

        var res = await samsungOdinService!.ValidateOdinPlanAsync(slots, diag, downloadInfo, capturedPitOutput: null, transport, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "odin validate", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}").ConfigureAwait(false);
        }

        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(res.Value, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync($"CanFlash={res.Value.CanFlash} Pass={res.Value.PassCount} Warn={res.Value.WarningCount} Block={res.Value.BlockCount}").ConfigureAwait(false);
            foreach (var c in res.Value.Checks)
            {
                await stdout.WriteLineAsync($"  [{c.Status}] #{c.Index}: {c.Name} — {c.Detail}").ConfigureAwait(false);
            }
        }

        return res.Value.CanFlash ? 0 : 4;
    }

    private async Task<int> RunOdinFlashAsync(string[] args, bool yes, bool jsonMode, CancellationToken cancellationToken)
    {
        if (!yes)
        {
            return await EmitCommandErrorAsync(jsonMode, "odin flash", "ConfirmationRequired", "Samsung Odin firmware flashing requires explicit '--yes' approval.", 2, "Re-run 'odin flash' with '--yes' to authorize Download Mode flashing.").ConfigureAwait(false);
        }

        var (exitCode, slots, diag, _, transport) = await PrepareOdinPlanInputsAsync("odin flash", args, jsonMode, cancellationToken).ConfigureAwait(false);
        if (exitCode != 0) return exitCode;

        var noReboot = HasFlag(args, "--no-reboot");
        var res = await samsungOdinService!.FlashOdinPackagesAsync(slots, diag, noReboot, isAdvancedMode: true, transport, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "odin flash", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}").ConfigureAwait(false);
        }

        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(new { Command = "odin flash", Transport = transport.ToString(), NoReboot = noReboot, Output = res.Value }, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync(res.Value).ConfigureAwait(false);
        }

        return 0;
    }

    private async Task<int> RunOdinWrapBootAsync(string[] args, bool jsonMode, CancellationToken cancellationToken)
    {
        var imgPath = GetOptionValue(args, "--img", "--image");
        var outDir = GetOptionValue(args, "--out", "-o");
        if (string.IsNullOrWhiteSpace(imgPath) || string.IsNullOrWhiteSpace(outDir))
        {
            return await EmitCommandErrorAsync(jsonMode, "odin wrap-boot", "InvalidUsage", "Both --img <FILE.img> and --out <DIR> are required.", 2, "Usage: droidforge-cli odin wrap-boot --img <FILE.img> --out <DIR> [--no-md5] [--json]").ConfigureAwait(false);
        }

        if (bootPatchStagingService is null)
        {
            return await EmitCommandErrorAsync(jsonMode, "odin wrap-boot", "Unavailable", "Boot patch staging service is not configured.", 3, "Boot patch staging service is unavailable.").ConfigureAwait(false);
        }

        var appendMd5 = !HasFlag(args, "--no-md5");
        var res = await bootPatchStagingService.PackageForSamsungOdinTarAsync(imgPath, outDir, appendMd5, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "odin wrap-boot", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}").ConfigureAwait(false);
        }

        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(res.Value, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync($"Created Odin package: {res.Value.OutputTarPath} (MD5 {res.Value.Md5Hex})").ConfigureAwait(false);
        }

        return 0;
    }

    private async Task<(int ExitCode, IReadOnlyList<SamsungOdinSlotPackage> Slots, SamsungDeviceDiagnostics? Diag, SamsungDownloadDeviceInfo? DownloadInfo, SamsungOdinTransportMode Transport)> PrepareOdinPlanInputsAsync(
        string command,
        string[] args,
        bool jsonMode,
        CancellationToken cancellationToken)
    {
        if (!TryParseTransportMode(GetOptionValue(args, "--transport"), out var transport))
        {
            var err = await EmitCommandErrorAsync(jsonMode, command, "InvalidUsage", "Invalid --transport value (expected auto, heimdall, or loke).", 2, "Invalid --transport value.").ConfigureAwait(false);
            return (err, [], null, null, SamsungOdinTransportMode.Auto);
        }

        var slotInputs = new List<(SamsungOdinSlot Slot, string? Path)>
        {
            (SamsungOdinSlot.BL, GetOptionValue(args, "--bl")),
            (SamsungOdinSlot.AP, GetOptionValue(args, "--ap")),
            (SamsungOdinSlot.CP, GetOptionValue(args, "--cp")),
            (SamsungOdinSlot.CSC, GetOptionValue(args, "--csc")),
            (SamsungOdinSlot.Userdata, GetOptionValue(args, "--userdata")),
            (SamsungOdinSlot.Pit, GetOptionValue(args, "--pit")),
        };

        var loadedSlots = new List<SamsungOdinSlotPackage>();
        foreach (var (slot, path) in slotInputs)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            var inspectRes = await samsungOdinService!.InspectSlotPackageAsync(slot, path, cancellationToken).ConfigureAwait(false);
            if (!inspectRes.IsSuccess)
            {
                var err = await EmitCommandErrorAsync(jsonMode, command, inspectRes.Error.Code.ToString(), inspectRes.Error.Message, MapResultExitCode(inspectRes.Error.Code), $"Error inspecting {slot}: {inspectRes.Error.Message}").ConfigureAwait(false);
                return (err, [], null, null, transport);
            }
            loadedSlots.Add(inspectRes.Value);
        }

        if (loadedSlots.Count == 0)
        {
            var err = await EmitCommandErrorAsync(jsonMode, command, "InvalidUsage", "Specify at least one Odin slot (--bl, --ap, --cp, --csc, --userdata, --pit).", 2, "Specify at least one Odin slot.").ConfigureAwait(false);
            return (err, [], null, null, transport);
        }

        await PrepareDeviceListAsync(cancellationToken).ConfigureAwait(false);
        SamsungDeviceDiagnostics? diag = null;
        var serial = GetOptionValue(args, "--serial", "-s");
        if (!string.IsNullOrWhiteSpace(serial))
        {
            var diagRes = await samsungOdinService!.ReadSamsungDiagnosticsAsync(serial, cancellationToken).ConfigureAwait(false);
            if (diagRes.IsSuccess) diag = diagRes.Value;
        }

        var dlRes = await samsungOdinService!.DetectDownloadModeDeviceAsync(transport, cancellationToken).ConfigureAwait(false);
        return (0, loadedSlots, diag, dlRes.IsSuccess ? dlRes.Value : null, transport);
    }

    private static bool TryParseTransportMode(string? raw, out SamsungOdinTransportMode mode)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            mode = SamsungOdinTransportMode.Auto;
            return true;
        }

        switch (raw.Trim().ToLowerInvariant())
        {
            case "auto":
                mode = SamsungOdinTransportMode.Auto;
                return true;
            case "heimdall":
            case "heimdallcli":
                mode = SamsungOdinTransportMode.HeimdallCli;
                return true;
            case "loke":
            case "nativeloke":
            case "nativelokeusb":
                mode = SamsungOdinTransportMode.NativeLokeUsb;
                return true;
            default:
                mode = SamsungOdinTransportMode.Auto;
                return false;
        }
    }
}
