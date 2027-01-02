using System.Text.Json;
using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using DroidForge.Infrastructure.Security;

namespace DroidForge.Cli;

public sealed partial class CliCommandDispatcher
{
    private async Task<int> RunFastbootBatchAsync(string[] args, bool yes, bool jsonMode, CancellationToken cancellationToken)
    {
        if (fastbootBatchService is null)
        {
            return await EmitCommandErrorAsync(
                jsonMode,
                "fastboot-batch",
                nameof(ErrorCode.ToolNotFound),
                "Batch Fastboot profile service is not registered.",
                3,
                "Batch Fastboot service unavailable.").ConfigureAwait(false);
        }

        if (args.Length == 0 || IsHelpFlag(args[0]))
        {
            stdout.WriteLine("Usage:");
            stdout.WriteLine("  droidforge-cli fastboot-batch inspect --dir <DIR> [--out <PROFILE.json>] [--json]");
            stdout.WriteLine("  droidforge-cli fastboot-batch run --serial <SERIAL> (--dir <DIR> | --profile <JSON>) --yes [--json]");
            return 0;
        }

        var sub = args[0].Trim().ToLowerInvariant();
        var subArgs = args.Skip(1).ToArray();
        var subJson = jsonMode || HasFlag(subArgs, "--json");

        switch (sub)
        {
            case "inspect":
            {
                var dir = GetOptionValue(subArgs, "--dir", "-d");
                var outPath = GetOptionValue(subArgs, "--out", "-o");
                if (string.IsNullOrWhiteSpace(dir))
                {
                    return await EmitCommandErrorAsync(
                        subJson,
                        "fastboot-batch inspect",
                        "InvalidUsage",
                        "--dir <DIR> is required.",
                        2,
                        "Usage: droidforge-cli fastboot-batch inspect --dir <DIR> [--out <PROFILE.json>] [--json]").ConfigureAwait(false);
                }

                var res = await fastbootBatchService.InspectDirectoryAsync(dir, cancellationToken).ConfigureAwait(false);
                if (!res.IsSuccess)
                {
                    return await EmitCommandErrorAsync(
                        subJson,
                        "fastboot-batch inspect",
                        res.Error.Code.ToString(),
                        res.Error.Message,
                        MapResultExitCode(res.Error.Code),
                        res.Error.Message).ConfigureAwait(false);
                }

                if (!string.IsNullOrWhiteSpace(outPath))
                {
                    if (!TryValidateHostOutputPath(outPath, out var safeOut, out var outErr))
                    {
                        return await EmitCommandErrorAsync(subJson, "fastboot-batch inspect", "InvalidUsage", outErr!, 2, outErr!).ConfigureAwait(false);
                    }

                    var jsonText = fastbootBatchService.SerializeProfileJson(res.Value);
                    await File.WriteAllTextAsync(safeOut, jsonText, cancellationToken).ConfigureAwait(false);
                }

                if (subJson)
                {
                    stdout.WriteLine(JsonSerializer.Serialize(res.Value, JsonOptions));
                }
                else
                {
                    stdout.WriteLine($"Profile: {res.Value.Name} (Board: {res.Value.TargetBoard ?? "Any"}, Steps: {res.Value.Steps.Count}, Blockers: {res.Value.Issues.Count(i => i.IsBlocking)})");
                    foreach (var step in res.Value.Steps)
                    {
                        stdout.WriteLine($"  #{step.Order} [{(step.IsEnabled ? "ON" : "SKIP")}] {step.Kind} {step.PartitionName} {step.ImageRelativePath}");
                    }
                }

                return 0;
            }

            case "run":
            {
                var serial = GetOptionValue(subArgs, "--serial", "-s");
                var dir = GetOptionValue(subArgs, "--dir", "-d");
                var profilePath = GetOptionValue(subArgs, "--profile", "-p");
                if (string.IsNullOrWhiteSpace(serial) || (string.IsNullOrWhiteSpace(dir) && string.IsNullOrWhiteSpace(profilePath)))
                {
                    return await EmitCommandErrorAsync(
                        subJson,
                        "fastboot-batch run",
                        "InvalidUsage",
                        "--serial and (--dir or --profile) are required.",
                        2,
                        "Usage: droidforge-cli fastboot-batch run --serial <SERIAL> (--dir <DIR> | --profile <JSON>) --yes [--json]",
                        serial).ConfigureAwait(false);
                }

                if (!yes)
                {
                    return await EmitCommandErrorAsync(
                        subJson,
                        "fastboot-batch run",
                        "ConfirmationRequired",
                        "Batch Fastboot execution requires '--yes'.",
                        2,
                        "Re-run 'fastboot-batch run' with '--yes' to authorize.",
                        serial).ConfigureAwait(false);
                }

                FastbootBatchProfile profile;
                if (!string.IsNullOrWhiteSpace(profilePath))
                {
                    if (!File.Exists(profilePath))
                    {
                        return await EmitCommandErrorAsync(subJson, "fastboot-batch run", nameof(ErrorCode.ValidationFailed), "Profile JSON file not found.", 2, "Profile JSON file not found.", serial).ConfigureAwait(false);
                    }

                    var rawJson = await File.ReadAllTextAsync(profilePath, cancellationToken).ConfigureAwait(false);
                    var parsed = fastbootBatchService.DeserializeProfileJson(rawJson);
                    if (!parsed.IsSuccess)
                    {
                        return await EmitCommandErrorAsync(subJson, "fastboot-batch run", parsed.Error.Code.ToString(), parsed.Error.Message, 2, parsed.Error.Message, serial).ConfigureAwait(false);
                    }

                    profile = parsed.Value;
                }
                else
                {
                    var inspected = await fastbootBatchService.InspectDirectoryAsync(dir!, cancellationToken).ConfigureAwait(false);
                    if (!inspected.IsSuccess)
                    {
                        return await EmitCommandErrorAsync(subJson, "fastboot-batch run", inspected.Error.Code.ToString(), inspected.Error.Message, MapResultExitCode(inspected.Error.Code), inspected.Error.Message, serial).ConfigureAwait(false);
                    }

                    profile = inspected.Value;
                }

                await toolRegistry.DetectAsync(cancellationToken).ConfigureAwait(false);
                _ = await deviceRegistry.RefreshAsync(cancellationToken).ConfigureAwait(false);

                var execRes = await fastbootBatchService.ExecuteBatchAsync(serial, profile, isAdvancedMode: true, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                if (!execRes.IsSuccess)
                {
                    return await EmitCommandErrorAsync(
                        subJson,
                        "fastboot-batch run",
                        execRes.Error.Code.ToString(),
                        execRes.Error.Message,
                        MapResultExitCode(execRes.Error.Code),
                        $"Error: {execRes.Error.Message}",
                        serial).ConfigureAwait(false);
                }

                if (subJson)
                {
                    stdout.WriteLine(JsonSerializer.Serialize(execRes.Value, JsonOptions));
                }
                else
                {
                    stdout.WriteLine(execRes.Value.Summary);
                    foreach (var step in execRes.Value.StepResults)
                    {
                        stdout.WriteLine($"  #{step.Order} {(step.Succeeded ? "OK" : "FAIL")} {step.TargetLabel} ({step.Duration.TotalMilliseconds:0} ms)");
                    }
                }

                return 0;
            }

            default:
                return await EmitCommandErrorAsync(
                    subJson,
                    "fastboot-batch",
                    "InvalidUsage",
                    $"Unknown fastboot-batch subcommand '{sub}'.",
                    2,
                    "Expected 'fastboot-batch inspect' or 'fastboot-batch run'.").ConfigureAwait(false);
        }
    }
}
