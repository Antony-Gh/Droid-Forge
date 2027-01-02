using System.Text.Json;
using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Cli;

public sealed partial class CliCommandDispatcher
{
    private async Task<int> RunPayloadAsync(string[] args, bool yes, CancellationToken cancellationToken)
    {
        var jsonMode = HasFlag(args, "--json");
        if (args.Length == 0 || IsHelpFlag(args[0]))
        {
            await stdout.WriteLineAsync("Usage: droidforge-cli payload <inspect|extract> --file <OTA.zip|payload.bin> [options] [--yes] [--json]").ConfigureAwait(false);
            return 0;
        }

        var sub = args[0].Trim().ToLowerInvariant();
        var subArgs = args.Skip(1).ToArray();

        return sub switch
        {
            "inspect" => await RunPayloadInspectAsync(subArgs, jsonMode, cancellationToken).ConfigureAwait(false),
            "extract" => await RunPayloadExtractAsync(subArgs, yes, jsonMode, cancellationToken).ConfigureAwait(false),
            _ => await EmitCommandErrorAsync(
                jsonMode,
                command: "payload",
                code: "UnknownCommand",
                message: $"Unknown payload subcommand '{sub}'. Run 'droidforge-cli payload --help' for usage.",
                exitCode: 2,
                plainTextMessage: $"Unknown payload subcommand '{sub}'.").ConfigureAwait(false),
        };
    }

    private async Task<int> RunPayloadInspectAsync(string[] args, bool jsonMode, CancellationToken cancellationToken)
    {
        var file = GetOptionValue(args, "--file", "-f");
        if (string.IsNullOrWhiteSpace(file))
        {
            return await EmitCommandErrorAsync(jsonMode, "payload inspect", "InvalidUsage", "Missing '--file <OTA.zip|payload.bin>'.", 2, "Usage: droidforge-cli payload inspect --file <PATH> [--json]").ConfigureAwait(false);
        }

        if (!File.Exists(file))
        {
            return await EmitCommandErrorAsync(jsonMode, "payload inspect", nameof(ErrorCode.ValidationFailed), $"File not found: '{file}'.", 2, $"File not found: '{file}'.").ConfigureAwait(false);
        }

        try
        {
            var manifest = await PayloadBinExtractor.InspectManifestAsync(Path.GetFullPath(file), cancellationToken).ConfigureAwait(false);
            if (jsonMode)
            {
                var summary = new
                {
                    manifest.FormatVersion,
                    manifest.MinorVersion,
                    manifest.BlockSize,
                    UsesZstd = manifest.Partitions.SelectMany(p => p.Operations).Any(o => o.RawType == (int)Core.Models.PayloadInstallOpType.Zstd),
                    UsesDeltaOps = manifest.Partitions.SelectMany(p => p.Operations).Any(o => o.RawType is (int)Core.Models.PayloadInstallOpType.SourceCopy or (int)Core.Models.PayloadInstallOpType.SourceBsdiff or (int)Core.Models.PayloadInstallOpType.Puffdiff or (int)Core.Models.PayloadInstallOpType.BrotliBsdiff),
                    Partitions = manifest.Partitions.Select(p => new
                    {
                        p.PartitionName,
                        SizeBytes = p.NewSizeBytes,
                        OperationCount = p.Operations.Count,
                        NewPartitionSha256Hex = p.NewSha256Hash is null ? null : Convert.ToHexStringLower(p.NewSha256Hash),
                    }).ToArray(),
                };
                await stdout.WriteLineAsync(JsonSerializer.Serialize(summary, JsonOptions)).ConfigureAwait(false);
            }
            else
            {
                await stdout.WriteLineAsync($"CrAU v{manifest.FormatVersion} (minor={manifest.MinorVersion}), blockSize={manifest.BlockSize}, {manifest.Partitions.Count} partition(s):").ConfigureAwait(false);
                foreach (var p in manifest.Partitions)
                {
                    await stdout.WriteLineAsync($"  {p.PartitionName,-16} {p.NewSizeBytes,12:N0} B  ({p.Operations.Count} ops)").ConfigureAwait(false);
                }
            }

            return 0;
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or FileNotFoundException)
        {
            return await EmitCommandErrorAsync(jsonMode, "payload inspect", nameof(ErrorCode.MalformedOutput), ex.Message, 4, $"Error: {ex.Message}").ConfigureAwait(false);
        }
    }

    private async Task<int> RunPayloadExtractAsync(string[] args, bool yes, bool jsonMode, CancellationToken cancellationToken)
    {
        var file = GetOptionValue(args, "--file", "-f");
        var outDir = GetOptionValue(args, "--out", "-o");
        var partitions = GetAllOptionValues(args, "--partition", "-p");
        if (string.IsNullOrWhiteSpace(file) || string.IsNullOrWhiteSpace(outDir) || partitions.Count == 0)
        {
            return await EmitCommandErrorAsync(jsonMode, "payload extract", "InvalidUsage", "--file, --out <DIR>, and at least one --partition <NAME> are required.", 2, "Usage: droidforge-cli payload extract --file <PATH> --out <DIR> --partition <init_boot> [--partition <boot> ...] --yes [--json]").ConfigureAwait(false);
        }

        if (!yes)
        {
            return await EmitCommandErrorAsync(jsonMode, "payload extract", "ConfirmationRequired", "Extracting firmware partition images in CLI mode requires '--yes'.", 2, "Re-run 'payload extract' with '--yes' to authorize.").ConfigureAwait(false);
        }

        if (!LocalDestinationGuard.TryValidateRootDirectory(outDir, out var safeOutDir, out var dirErr))
        {
            return await EmitCommandErrorAsync(jsonMode, "payload extract", nameof(ErrorCode.ValidationFailed), dirErr ?? "Invalid destination directory.", 2, dirErr ?? "Invalid destination directory.").ConfigureAwait(false);
        }

        var baseDir = GetOptionValue(args, "--base-dir");
        var res = await PayloadBinExtractor.ExtractPartitionsAsync(Path.GetFullPath(file), partitions, safeOutDir, baseDir, progress: null, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "payload extract", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}").ConfigureAwait(false);
        }

        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(res.Value, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            foreach (var kv in res.Value.ExtractedImagePaths)
            {
                await stdout.WriteLineAsync($"Extracted {kv.Key} -> {kv.Value}").ConfigureAwait(false);
            }
        }

        return 0;
    }

    private async Task<int> RunCompanionAsync(string[] args, bool yes, CancellationToken cancellationToken)
    {
        var jsonMode = HasFlag(args, "--json");
        if (args.Length == 0 || IsHelpFlag(args[0]))
        {
            await stdout.WriteLineAsync("Usage: droidforge-cli companion <telemetry|clipboard-get|clipboard-set> --serial <SERIAL> [options] [--yes] [--json]").ConfigureAwait(false);
            return 0;
        }

        if (companionSessionService is null)
        {
            return await EmitCommandErrorAsync(jsonMode, "companion", "Unavailable", "Companion session service is not configured.", 3, "Companion session service is not configured.").ConfigureAwait(false);
        }

        var sub = args[0].Trim().ToLowerInvariant();
        var subArgs = args.Skip(1).ToArray();

        return sub switch
        {
            "telemetry" => await RunCompanionTelemetryAsync(subArgs, jsonMode, cancellationToken).ConfigureAwait(false),
            "clipboard-get" => await RunCompanionClipboardGetAsync(subArgs, jsonMode, cancellationToken).ConfigureAwait(false),
            "clipboard-set" => await RunCompanionClipboardSetAsync(subArgs, yes, jsonMode, cancellationToken).ConfigureAwait(false),
            _ => await EmitCommandErrorAsync(
                jsonMode,
                command: "companion",
                code: "UnknownCommand",
                message: $"Unknown companion subcommand '{sub}'. Run 'droidforge-cli companion --help' for usage.",
                exitCode: 2,
                plainTextMessage: $"Unknown companion subcommand '{sub}'.").ConfigureAwait(false),
        };
    }

    private async Task<int> RunCompanionTelemetryAsync(string[] args, bool jsonMode, CancellationToken cancellationToken)
    {
        var serial = GetOptionValue(args, "--serial", "-s");
        if (string.IsNullOrWhiteSpace(serial))
        {
            return await EmitMissingSerialAsync("companion telemetry", jsonMode).ConfigureAwait(false);
        }

        await PrepareDeviceListAsync(cancellationToken).ConfigureAwait(false);
        var sessRes = await companionSessionService!.OpenVerifiedSessionAsync(serial, profileOverride: null, cancellationToken).ConfigureAwait(false);
        if (!sessRes.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "companion telemetry", sessRes.Error.Code.ToString(), sessRes.Error.Message, MapResultExitCode(sessRes.Error.Code), $"Error: {sessRes.Error.Message}", serial).ConfigureAwait(false);
        }

        await using var session = sessRes.Value;
        var telRes = await session.GetTelemetryAsync(cancellationToken).ConfigureAwait(false);
        if (!telRes.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "companion telemetry", telRes.Error.Code.ToString(), telRes.Error.Message, MapResultExitCode(telRes.Error.Code), $"Error: {telRes.Error.Message}", serial).ConfigureAwait(false);
        }

        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(telRes.Value, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            var t = telRes.Value;
            await stdout.WriteLineAsync($"Battery={t.BatteryLevelPercent}% ({t.BatteryStatus}, {t.PluggedSource}) Thermal={t.ThermalStatusLabel} Free={t.StorageAvailableBytes} B").ConfigureAwait(false);
        }

        return 0;
    }

    private async Task<int> RunCompanionClipboardGetAsync(string[] args, bool jsonMode, CancellationToken cancellationToken)
    {
        var serial = GetOptionValue(args, "--serial", "-s");
        if (string.IsNullOrWhiteSpace(serial))
        {
            return await EmitMissingSerialAsync("companion clipboard-get", jsonMode).ConfigureAwait(false);
        }

        await PrepareDeviceListAsync(cancellationToken).ConfigureAwait(false);
        var sessRes = await companionSessionService!.OpenVerifiedSessionAsync(serial, profileOverride: null, cancellationToken).ConfigureAwait(false);
        if (!sessRes.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "companion clipboard-get", sessRes.Error.Code.ToString(), sessRes.Error.Message, MapResultExitCode(sessRes.Error.Code), $"Error: {sessRes.Error.Message}", serial).ConfigureAwait(false);
        }

        await using var session = sessRes.Value;
        var clipRes = await session.GetClipboardAsync(cancellationToken).ConfigureAwait(false);
        if (!clipRes.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "companion clipboard-get", clipRes.Error.Code.ToString(), clipRes.Error.Message, MapResultExitCode(clipRes.Error.Code), $"Error: {clipRes.Error.Message}", serial).ConfigureAwait(false);
        }

        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(clipRes.Value, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync(clipRes.Value.HasText ? clipRes.Value.Text : "(empty)").ConfigureAwait(false);
        }

        return 0;
    }

    private async Task<int> RunCompanionClipboardSetAsync(string[] args, bool yes, bool jsonMode, CancellationToken cancellationToken)
    {
        var serial = GetOptionValue(args, "--serial", "-s");
        var text = GetOptionValue(args, "--text", "-t");
        if (string.IsNullOrWhiteSpace(serial) || text is null)
        {
            return await EmitCommandErrorAsync(jsonMode, "companion clipboard-set", "InvalidUsage", "Both --serial and --text <TEXT> are required.", 2, "Usage: droidforge-cli companion clipboard-set --serial <SERIAL> --text <VALUE> --yes [--json]", serial).ConfigureAwait(false);
        }

        if (!yes)
        {
            return await EmitCommandErrorAsync(jsonMode, "companion clipboard-set", "ConfirmationRequired", "Updating the phone clipboard in CLI mode requires '--yes'.", 2, "Re-run 'companion clipboard-set' with '--yes' to authorize.", serial).ConfigureAwait(false);
        }

        await PrepareDeviceListAsync(cancellationToken).ConfigureAwait(false);
        var sessRes = await companionSessionService!.OpenVerifiedSessionAsync(serial, profileOverride: null, cancellationToken).ConfigureAwait(false);
        if (!sessRes.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "companion clipboard-set", sessRes.Error.Code.ToString(), sessRes.Error.Message, MapResultExitCode(sessRes.Error.Code), $"Error: {sessRes.Error.Message}", serial).ConfigureAwait(false);
        }

        await using var session = sessRes.Value;
        var setRes = await session.SetClipboardAsync(text, cancellationToken).ConfigureAwait(false);
        if (!setRes.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "companion clipboard-set", setRes.Error.Code.ToString(), setRes.Error.Message, MapResultExitCode(setRes.Error.Code), $"Error: {setRes.Error.Message}", serial).ConfigureAwait(false);
        }

        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(new { Serial = serial, Updated = true, Length = text.Length }, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync($"Updated phone clipboard ({text.Length} char(s)).").ConfigureAwait(false);
        }

        return 0;
    }
}
