using System.Text.Json;
using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;

namespace DroidForge.Cli;

public sealed partial class CliCommandDispatcher
{
    private async Task<int> RunFastbootLayoutAsync(string[] args, bool jsonMode, CancellationToken cancellationToken)
    {
        var serial = GetOptionValue(args, "--serial", "-s");
        if (string.IsNullOrWhiteSpace(serial))
        {
            return await EmitMissingSerialAsync("fastboot-layout", jsonMode).ConfigureAwait(false);
        }

        await toolRegistry.DetectAsync(cancellationToken).ConfigureAwait(false);
        _ = await deviceRegistry.RefreshAsync(cancellationToken).ConfigureAwait(false);
        var device = deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, serial, StringComparison.Ordinal));
        if (device is null)
        {
            return await EmitCommandErrorAsync(jsonMode, "fastboot-layout", nameof(ErrorCode.DeviceNotFound), $"Device '{serial}' not found.", 3, $"Device '{serial}' not found.", serial).ConfigureAwait(false);
        }

        var vars = device.FastbootInfo?.Variables ?? [];
        var report = DynamicPartitionAndHashAdvisor.ParseFromFastbootVariables(serial, vars);
        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(report, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync(report.Summary).ConfigureAwait(false);
            foreach (var p in report.Partitions)
            {
                await stdout.WriteLineAsync($"  {p.PartitionName,-18} {(p.IsLogical ? "logical " : "physical")} {p.SizeBytes?.ToString() ?? "?"} B  {p.FilesystemType ?? string.Empty}").ConfigureAwait(false);
            }
        }

        return 0;
    }

    private async Task<int> RunFirmwareHashAsync(string[] args, bool jsonMode, CancellationToken cancellationToken)
    {
        var file = GetOptionValue(args, "--file", "-f");
        var checksumArg = GetOptionValue(args, "--checksum", "--hash", "-c");
        if (string.IsNullOrWhiteSpace(file) || string.IsNullOrWhiteSpace(checksumArg))
        {
            return await EmitCommandErrorAsync(jsonMode, "firmware-hash", "InvalidUsage", "Both --file <ARCHIVE> and --checksum <HEX_OR_FILE> are required.", 2, "Usage: droidforge-cli firmware-hash --file <ARCHIVE> --checksum <HEX_OR_SHA256_FILE> [--json]").ConfigureAwait(false);
        }

        if (!File.Exists(file))
        {
            return await EmitCommandErrorAsync(jsonMode, "firmware-hash", nameof(ErrorCode.ValidationFailed), $"Firmware file not found: '{file}'.", 2, $"Firmware file not found: '{file}'.").ConfigureAwait(false);
        }

        var checksumText = File.Exists(checksumArg)
            ? await File.ReadAllTextAsync(checksumArg, cancellationToken).ConfigureAwait(false)
            : checksumArg;

        try
        {
            var res = await DynamicPartitionAndHashAdvisor.VerifyFileAgainstChecksumTextAsync(Path.GetFullPath(file), checksumText, cancellationToken).ConfigureAwait(false);
            if (jsonMode)
            {
                await stdout.WriteLineAsync(JsonSerializer.Serialize(res, JsonOptions)).ConfigureAwait(false);
            }
            else
            {
                await stdout.WriteLineAsync(res.Summary).ConfigureAwait(false);
            }

            return res.IsMatch ? 0 : 4;
        }
        catch (InvalidDataException ex)
        {
            return await EmitCommandErrorAsync(jsonMode, "firmware-hash", nameof(ErrorCode.ValidationFailed), ex.Message, 2, $"Error: {ex.Message}").ConfigureAwait(false);
        }
    }

    private async Task<int> RunProfileAppAsync(string[] args, bool jsonMode, CancellationToken cancellationToken)
    {
        if (repairCenterService is null)
        {
            return await EmitCommandErrorAsync(jsonMode, "profile", "Unavailable", "Repair center service is not configured.", 3, "Repair center service is not configured.").ConfigureAwait(false);
        }

        var serial = GetOptionValue(args, "--serial", "-s");
        var package = GetOptionValue(args, "--package", "-p");
        var includeJank = HasFlag(args, "--jank");
        if (string.IsNullOrWhiteSpace(serial) || string.IsNullOrWhiteSpace(package))
        {
            return await EmitCommandErrorAsync(jsonMode, "profile", "InvalidUsage", "Both --serial and --package are required.", 2, "Usage: droidforge-cli profile --serial <SERIAL> --package <PKG> [--jank] [--json]", serial).ConfigureAwait(false);
        }

        await PrepareDeviceListAsync(cancellationToken).ConfigureAwait(false);
        if (includeJank)
        {
            var jankRes = await repairCenterService.CaptureFrameJankAsync(serial, package, cancellationToken).ConfigureAwait(false);
            if (!jankRes.IsSuccess)
            {
                return await EmitCommandErrorAsync(jsonMode, "profile", jankRes.Error.Code.ToString(), jankRes.Error.Message, MapResultExitCode(jankRes.Error.Code), $"Error: {jankRes.Error.Message}", serial).ConfigureAwait(false);
            }

            if (jsonMode)
            {
                await stdout.WriteLineAsync(JsonSerializer.Serialize(jankRes.Value, JsonOptions)).ConfigureAwait(false);
            }
            else
            {
                await stdout.WriteLineAsync(jankRes.Value.Summary).ConfigureAwait(false);
            }

            return 0;
        }

        var res = await repairCenterService.ProfileAppAsync(serial, package, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "profile", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}", serial).ConfigureAwait(false);
        }

        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(res.Value, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync(res.Value.Summary).ConfigureAwait(false);
        }

        return 0;
    }

    private async Task<int> RunPerfettoTraceAsync(string[] args, bool jsonMode, CancellationToken cancellationToken)
    {
        if (repairCenterService is null)
        {
            return await EmitCommandErrorAsync(jsonMode, "perfetto", "Unavailable", "Repair center service is not configured.", 3, "Repair center service is not configured.").ConfigureAwait(false);
        }

        var serial = GetOptionValue(args, "--serial", "-s");
        var outPath = GetOptionValue(args, "--out", "-o");
        if (string.IsNullOrWhiteSpace(serial) || string.IsNullOrWhiteSpace(outPath))
        {
            return await EmitCommandErrorAsync(jsonMode, "perfetto", "InvalidUsage", "--serial and --out <PATH.pftrace> are required.", 2, "Usage: droidforge-cli perfetto --serial <SERIAL> --out <PATH.pftrace> [--preset ui|cpu|startup|memory] [--duration 10] [--buffer-mb 16] [--json]", serial).ConfigureAwait(false);
        }

        if (!TryValidateHostOutputPath(outPath, out var validatedOutPath, out var pathError))
        {
            return await EmitCommandErrorAsync(jsonMode, "perfetto", nameof(ErrorCode.ValidationFailed), pathError ?? "Invalid trace destination.", 2, $"Error: {pathError}", serial).ConfigureAwait(false);
        }

        var presetRaw = (GetOptionValue(args, "--preset") ?? "ui").Trim().ToLowerInvariant();
        var preset = presetRaw switch
        {
            "ui" or "uirendering" => PerfettoTracePreset.UiRendering,
            "cpu" or "cpuscheduling" => PerfettoTracePreset.CpuScheduling,
            "startup" or "appstartup" => PerfettoTracePreset.AppStartup,
            "memory" or "binder" or "memoryandbinder" => PerfettoTracePreset.MemoryAndBinder,
            _ => (PerfettoTracePreset)(-1),
        };
        if (!Enum.IsDefined(preset))
        {
            return await EmitCommandErrorAsync(jsonMode, "perfetto", "InvalidUsage", $"Invalid preset '{presetRaw}'. Expected ui|cpu|startup|memory.", 2, $"Invalid preset '{presetRaw}'.", serial).ConfigureAwait(false);
        }

        var durRaw = GetOptionValue(args, "--duration", "-d");
        var duration = int.TryParse(durRaw, out var parsedDur) ? Math.Clamp(parsedDur, 5, 30) : 10;
        var bufRaw = GetOptionValue(args, "--buffer-mb", "-b");
        var bufferMb = int.TryParse(bufRaw, out var parsedBuf) ? Math.Clamp(parsedBuf, 4, 64) : 16;

        await PrepareDeviceListAsync(cancellationToken).ConfigureAwait(false);
        var res = await repairCenterService.CapturePerfettoTraceAsync(serial, preset, duration, bufferMb, validatedOutPath, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "perfetto", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}", serial).ConfigureAwait(false);
        }

        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(res.Value, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync(res.Value.Summary).ConfigureAwait(false);
        }

        return 0;
    }

    private async Task<int> RunUiDumpAsync(string[] args, bool jsonMode, CancellationToken cancellationToken)
    {
        if (repairCenterService is null)
        {
            return await EmitCommandErrorAsync(jsonMode, "ui-dump", "Unavailable", "Repair center service is not configured.", 3, "Repair center service is not configured.").ConfigureAwait(false);
        }

        var serial = GetOptionValue(args, "--serial", "-s");
        if (string.IsNullOrWhiteSpace(serial))
        {
            return await EmitMissingSerialAsync("ui-dump", jsonMode).ConfigureAwait(false);
        }

        await PrepareDeviceListAsync(cancellationToken).ConfigureAwait(false);
        var res = await repairCenterService.DumpUiHierarchyAsync(serial, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "ui-dump", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}", serial).ConfigureAwait(false);
        }

        var clickableOnly = HasFlag(args, "--clickable-only");
        if (jsonMode)
        {
            if (clickableOnly)
            {
                var filtered = res.Value with { Nodes = res.Value.Nodes.Where(n => n.Clickable).ToList() };
                await stdout.WriteLineAsync(JsonSerializer.Serialize(filtered, JsonOptions)).ConfigureAwait(false);
            }
            else
            {
                await stdout.WriteLineAsync(JsonSerializer.Serialize(res.Value, JsonOptions)).ConfigureAwait(false);
            }
        }
        else
        {
            await stdout.WriteLineAsync(res.Value.Summary).ConfigureAwait(false);
            foreach (var n in res.Value.Nodes.Where(n => !clickableOnly || n.Clickable))
            {
                await stdout.WriteLineAsync($"  {n.DisplaySummary}").ConfigureAwait(false);
            }
        }

        return 0;
    }

    private async Task<int> RunDeepLinkAsync(string[] args, bool yes, bool jsonMode, CancellationToken cancellationToken)
    {
        if (repairCenterService is null)
        {
            return await EmitCommandErrorAsync(jsonMode, "deep-link", "Unavailable", "Repair center service is not configured.", 3, "Repair center service is not configured.").ConfigureAwait(false);
        }

        var serial = GetOptionValue(args, "--serial", "-s");
        var uri = GetOptionValue(args, "--uri", "-u");
        var pkg = GetOptionValue(args, "--package", "-p");
        if (string.IsNullOrWhiteSpace(serial) || string.IsNullOrWhiteSpace(uri))
        {
            return await EmitCommandErrorAsync(jsonMode, "deep-link", "InvalidUsage", "Both --serial and --uri are required.", 2, "Usage: droidforge-cli deep-link --serial <SERIAL> --uri <URI> [--package <PKG>] --yes [--json]", serial).ConfigureAwait(false);
        }

        if (!yes)
        {
            return await EmitCommandErrorAsync(jsonMode, "deep-link", "ConfirmationRequired", "Launching intents via CLI requires '--yes'.", 2, "Re-run 'deep-link' with '--yes' to authorize.", serial).ConfigureAwait(false);
        }

        await PrepareDeviceListAsync(cancellationToken).ConfigureAwait(false);
        var res = await repairCenterService.LaunchDeepLinkAsync(serial, uri, pkg, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "deep-link", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}", serial).ConfigureAwait(false);
        }

        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(new { Serial = serial, Uri = uri, Package = pkg, Output = res.Value }, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync(res.Value).ConfigureAwait(false);
        }

        return 0;
    }

    private async Task<int> RunFirmwareAvbAsync(string[] args, bool jsonMode, CancellationToken cancellationToken)
    {
        var file = GetOptionValue(args, "--file", "-f");
        if (string.IsNullOrWhiteSpace(file))
        {
            return await EmitCommandErrorAsync(jsonMode, "firmware-avb", "InvalidUsage", "--file <IMG> is required.", 2, "Usage: droidforge-cli firmware-avb --file <vbmeta.img|boot.img> [--json]").ConfigureAwait(false);
        }

        if (!File.Exists(file))
        {
            return await EmitCommandErrorAsync(jsonMode, "firmware-avb", nameof(ErrorCode.ValidationFailed), $"Image file not found: '{file}'.", 2, $"Image file not found: '{file}'.").ConfigureAwait(false);
        }

        try
        {
            var report = await AvbVBMetaInspector.InspectFileAsync(Path.GetFullPath(file), cancellationToken).ConfigureAwait(false);
            if (jsonMode)
            {
                await stdout.WriteLineAsync(JsonSerializer.Serialize(report, JsonOptions)).ConfigureAwait(false);
            }
            else
            {
                await stdout.WriteLineAsync(report.Summary).ConfigureAwait(false);
                foreach (var d in report.Descriptors)
                {
                    await stdout.WriteLineAsync($"  [{d.Kind}] {d.Detail}").ConfigureAwait(false);
                }
                foreach (var w in report.SecurityWarnings)
                {
                    await stdout.WriteLineAsync($"  WARNING: {w}").ConfigureAwait(false);
                }
            }

            return 0;
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        {
            return await EmitCommandErrorAsync(jsonMode, "firmware-avb", nameof(ErrorCode.MalformedOutput), ex.Message, 4, $"Error: {ex.Message}").ConfigureAwait(false);
        }
    }

    private async Task<int> RunUiTapAsync(string[] args, bool yes, bool jsonMode, CancellationToken cancellationToken)
    {
        if (repairCenterService is null)
        {
            return await EmitCommandErrorAsync(jsonMode, "ui-tap", "Unavailable", "Repair center service is not configured.", 3, "Repair center service is not configured.").ConfigureAwait(false);
        }

        var serial = GetOptionValue(args, "--serial", "-s");
        var xRaw = GetOptionValue(args, "--x");
        var yRaw = GetOptionValue(args, "--y");
        if (string.IsNullOrWhiteSpace(serial)
            || !int.TryParse(xRaw, out var x)
            || !int.TryParse(yRaw, out var y))
        {
            return await EmitCommandErrorAsync(jsonMode, "ui-tap", "InvalidUsage", "--serial, --x <INT>, and --y <INT> are required.", 2, "Usage: droidforge-cli ui-tap --serial <SERIAL> --x <INT> --y <INT> --yes [--json]", serial).ConfigureAwait(false);
        }

        if (!yes)
        {
            return await EmitCommandErrorAsync(jsonMode, "ui-tap", "ConfirmationRequired", "Injecting touch coordinates via CLI requires '--yes'.", 2, "Re-run 'ui-tap' with '--yes' to authorize.", serial).ConfigureAwait(false);
        }

        await PrepareDeviceListAsync(cancellationToken).ConfigureAwait(false);
        var res = await repairCenterService.TapUiCoordinateAsync(serial, x, y, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "ui-tap", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}", serial).ConfigureAwait(false);
        }

        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(new { Serial = serial, X = x, Y = y, Output = res.Value }, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync(res.Value).ConfigureAwait(false);
        }

        return 0;
    }
}
