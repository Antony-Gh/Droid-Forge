using System.Text.Json;
using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Cli;

public sealed partial class CliCommandDispatcher
{
    private async Task<int> RunRootAsync(string[] args, bool yes, CancellationToken cancellationToken)
    {
        var jsonMode = HasFlag(args, "--json");
        if (args.Length == 0 || IsHelpFlag(args[0]))
        {
            await stdout.WriteLineAsync("Usage: droidforge-cli root <probe|verify|modules|module-enable|module-disable|dump-boot|backup-app|app-inspect|dmesg> --serial <SERIAL> [--yes] [--json]").ConfigureAwait(false);
            return 0;
        }

        if (rootAccessService is null)
        {
            return await EmitCommandErrorAsync(
                jsonMode,
                command: "root",
                code: "Unavailable",
                message: "Root access service is not configured in this CLI host.",
                exitCode: 3,
                plainTextMessage: "Root access service is not configured.").ConfigureAwait(false);
        }

        var sub = args[0].Trim().ToLowerInvariant();
        var subArgs = args.Skip(1).ToArray();

        return sub switch
        {
            "probe" => await RunRootProbeAsync(subArgs, jsonMode, cancellationToken).ConfigureAwait(false),
            "verify" => await RunRootVerifyAsync(subArgs, yes, jsonMode, cancellationToken).ConfigureAwait(false),
            "modules" => await RunRootModulesAsync(subArgs, yes, jsonMode, cancellationToken).ConfigureAwait(false),
            "module-enable" => await RunRootModuleToggleAsync(subArgs, enabled: true, yes, jsonMode, cancellationToken).ConfigureAwait(false),
            "module-disable" => await RunRootModuleToggleAsync(subArgs, enabled: false, yes, jsonMode, cancellationToken).ConfigureAwait(false),
            "dump-boot" => await RunRootDumpBootAsync(subArgs, yes, jsonMode, cancellationToken).ConfigureAwait(false),
            "backup-app" => await RunRootBackupAppAsync(subArgs, yes, jsonMode, cancellationToken).ConfigureAwait(false),
            "app-inspect" => await RunRootAppInspectAsync(subArgs, yes, jsonMode, cancellationToken).ConfigureAwait(false),
            "dmesg" => await RunRootDmesgAsync(subArgs, yes, jsonMode, cancellationToken).ConfigureAwait(false),
            _ => await EmitCommandErrorAsync(
                jsonMode,
                command: "root",
                code: "UnknownCommand",
                message: $"Unknown root subcommand '{sub}'. Run 'droidforge-cli root --help' for usage.",
                exitCode: 2,
                plainTextMessage: $"Unknown root subcommand '{sub}'.").ConfigureAwait(false),
        };
    }

    private async Task<int> RunRootProbeAsync(string[] args, bool jsonMode, CancellationToken cancellationToken)
    {
        var serial = GetOptionValue(args, "--serial", "-s");
        if (string.IsNullOrWhiteSpace(serial))
        {
            return await EmitMissingSerialAsync("root probe", jsonMode).ConfigureAwait(false);
        }

        await PrepareDeviceListAsync(cancellationToken).ConfigureAwait(false);
        var res = await rootAccessService!.ProbeCapabilitiesAsync(serial, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "root probe", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}", serial).ConfigureAwait(false);
        }

        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(res.Value, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync($"{res.Value.StatusSummary} (SELinux: {res.Value.SelinuxMode ?? "Unknown"})").ConfigureAwait(false);
        }

        return 0;
    }

    private async Task<int> RunRootVerifyAsync(string[] args, bool yes, bool jsonMode, CancellationToken cancellationToken)
    {
        var serial = GetOptionValue(args, "--serial", "-s");
        if (string.IsNullOrWhiteSpace(serial))
        {
            return await EmitMissingSerialAsync("root verify", jsonMode).ConfigureAwait(false);
        }

        if (!yes)
        {
            return await EmitYesRequiredAsync("root verify", jsonMode, serial).ConfigureAwait(false);
        }

        await PrepareDeviceListAsync(cancellationToken).ConfigureAwait(false);
        var res = await rootAccessService!.VerifyRootAccessAsync(serial, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "root verify", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}", serial).ConfigureAwait(false);
        }

        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(res.Value, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync($"{res.Value.StatusSummary} (SELinux: {res.Value.SelinuxMode ?? "Unknown"})").ConfigureAwait(false);
        }

        return res.Value.IsRootGranted ? 0 : 4;
    }

    private async Task<int> RunRootModulesAsync(string[] args, bool yes, bool jsonMode, CancellationToken cancellationToken)
    {
        var serial = GetOptionValue(args, "--serial", "-s");
        var gateExit = await EnsureCliRootVerifiedAsync("root modules", serial, yes, jsonMode, cancellationToken).ConfigureAwait(false);
        if (gateExit != 0) return gateExit;

        var res = await rootAccessService!.ListModulesAsync(serial!, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "root modules", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}", serial).ConfigureAwait(false);
        }

        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(new { Command = "root modules", Serial = serial, Count = res.Value.Count, Modules = res.Value }, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            foreach (var m in res.Value)
            {
                await stdout.WriteLineAsync($"{m.Id}\t{m.StatusBadge}\t{m.Version ?? "?"}\t{m.Name}").ConfigureAwait(false);
            }
        }

        return 0;
    }

    private async Task<int> RunRootModuleToggleAsync(string[] args, bool enabled, bool yes, bool jsonMode, CancellationToken cancellationToken)
    {
        var command = enabled ? "root module-enable" : "root module-disable";
        var serial = GetOptionValue(args, "--serial", "-s");
        var moduleId = GetOptionValue(args, "--id");
        if (string.IsNullOrWhiteSpace(serial) || string.IsNullOrWhiteSpace(moduleId))
        {
            return await EmitCommandErrorAsync(jsonMode, command, "InvalidUsage", "Both --serial and --id are required.", 2, $"Usage: droidforge-cli {command} --serial <SERIAL> --id <MODULE_ID> --yes [--json]", serial).ConfigureAwait(false);
        }

        var gateExit = await EnsureCliRootVerifiedAsync(command, serial, yes, jsonMode, cancellationToken).ConfigureAwait(false);
        if (gateExit != 0) return gateExit;

        var res = await rootAccessService!.SetModuleEnabledAsync(serial, moduleId, enabled, isAdvancedMode: true, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, command, res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}", serial).ConfigureAwait(false);
        }

        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(new { Command = command, Serial = serial, ModuleId = moduleId, Enabled = enabled, Status = "OK" }, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync($"Module '{moduleId}' {(enabled ? "enabled" : "disabled")} (reboot required).").ConfigureAwait(false);
        }

        return 0;
    }

    private async Task<int> RunRootDumpBootAsync(string[] args, bool yes, bool jsonMode, CancellationToken cancellationToken)
    {
        var serial = GetOptionValue(args, "--serial", "-s");
        var outDir = GetOptionValue(args, "--out", "-o");
        var partRaw = GetOptionValue(args, "--partition") ?? "init_boot";
        if (string.IsNullOrWhiteSpace(serial) || string.IsNullOrWhiteSpace(outDir))
        {
            return await EmitCommandErrorAsync(jsonMode, "root dump-boot", "InvalidUsage", "Both --serial and --out <DIR> are required.", 2, "Usage: droidforge-cli root dump-boot --serial <SERIAL> [--partition init_boot|boot|boot_a|init_boot_a|recovery] --out <DIR> --yes [--json]", serial).ConfigureAwait(false);
        }

        if (!TryParsePartitionTarget(partRaw, out var target))
        {
            return await EmitCommandErrorAsync(jsonMode, "root dump-boot", "InvalidUsage", $"Invalid '--partition' target '{partRaw}'.", 2, $"Invalid '--partition' target '{partRaw}'.", serial).ConfigureAwait(false);
        }

        if (!LocalDestinationGuard.TryValidateRootDirectory(outDir, out var safeOutDir, out var dirErr))
        {
            return await EmitCommandErrorAsync(jsonMode, "root dump-boot", nameof(ErrorCode.ValidationFailed), dirErr ?? "Invalid destination directory.", 2, dirErr ?? "Invalid destination directory.", serial).ConfigureAwait(false);
        }

        var gateExit = await EnsureCliRootVerifiedAsync("root dump-boot", serial, yes, jsonMode, cancellationToken).ConfigureAwait(false);
        if (gateExit != 0) return gateExit;

        var res = await rootAccessService!.ExtractPartitionImageAsync(serial, target, safeOutDir, isAdvancedMode: true, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "root dump-boot", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}", serial).ConfigureAwait(false);
        }

        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(res.Value, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync($"Extracted {res.Value.PartitionName} ({res.Value.SizeBytes} bytes, SHA-256 {res.Value.Sha256}) -> {res.Value.LocalOutputPath}").ConfigureAwait(false);
        }

        return 0;
    }

    private async Task<int> RunRootBackupAppAsync(string[] args, bool yes, bool jsonMode, CancellationToken cancellationToken)
    {
        var serial = GetOptionValue(args, "--serial", "-s");
        var packageName = GetOptionValue(args, "--package", "-p");
        var outDir = GetOptionValue(args, "--out", "-o");
        if (string.IsNullOrWhiteSpace(serial) || string.IsNullOrWhiteSpace(packageName) || string.IsNullOrWhiteSpace(outDir))
        {
            return await EmitCommandErrorAsync(jsonMode, "root backup-app", "InvalidUsage", "--serial, --package, and --out <DIR> are required.", 2, "Usage: droidforge-cli root backup-app --serial <SERIAL> --package <PKG> --out <DIR> --yes [--json]", serial).ConfigureAwait(false);
        }

        if (!LocalDestinationGuard.TryValidateRootDirectory(outDir, out var safeOutDir, out var dirErr))
        {
            return await EmitCommandErrorAsync(jsonMode, "root backup-app", nameof(ErrorCode.ValidationFailed), dirErr ?? "Invalid destination directory.", 2, dirErr ?? "Invalid destination directory.", serial).ConfigureAwait(false);
        }

        var gateExit = await EnsureCliRootVerifiedAsync("root backup-app", serial, yes, jsonMode, cancellationToken).ConfigureAwait(false);
        if (gateExit != 0) return gateExit;

        var res = await rootAccessService!.BackupAppAndPrivateDataAsync(serial, packageName, safeOutDir, isAdvancedMode: true, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "root backup-app", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}", serial).ConfigureAwait(false);
        }

        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(res.Value, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync($"Backed up {res.Value.PackageName} (UID {res.Value.SourceUid}, {res.Value.TotalBytes} bytes) -> {res.Value.OutputDirectory}").ConfigureAwait(false);
        }

        return 0;
    }

    private async Task<int> RunRootAppInspectAsync(string[] args, bool yes, bool jsonMode, CancellationToken cancellationToken)
    {
        var serial = GetOptionValue(args, "--serial", "-s");
        var packageName = GetOptionValue(args, "--package", "-p");
        if (string.IsNullOrWhiteSpace(serial) || string.IsNullOrWhiteSpace(packageName))
        {
            return await EmitCommandErrorAsync(jsonMode, "root app-inspect", "InvalidUsage", "Both --serial and --package are required.", 2, "Usage: droidforge-cli root app-inspect --serial <SERIAL> --package <PKG> --yes [--json]", serial).ConfigureAwait(false);
        }

        var gateExit = await EnsureCliRootVerifiedAsync("root app-inspect", serial, yes, jsonMode, cancellationToken).ConfigureAwait(false);
        if (gateExit != 0) return gateExit;

        var res = await rootAccessService!.InspectAppPrivateFilesAsync(serial, packageName, isAdvancedMode: true, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "root app-inspect", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}", serial).ConfigureAwait(false);
        }

        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(res.Value, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync($"{res.Value.RootPath}: {res.Value.SharedPrefFiles.Count} shared_prefs, {res.Value.DatabaseFiles.Count} databases").ConfigureAwait(false);
        }

        return 0;
    }

    private async Task<int> RunRootDmesgAsync(string[] args, bool yes, bool jsonMode, CancellationToken cancellationToken)
    {
        var serial = GetOptionValue(args, "--serial", "-s");
        var gateExit = await EnsureCliRootVerifiedAsync("root dmesg", serial, yes, jsonMode, cancellationToken).ConfigureAwait(false);
        if (gateExit != 0) return gateExit;

        var redact = !HasFlag(args, "--raw");
        var res = await rootAccessService!.CaptureKernelDmesgAsync(serial!, redact, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "root dmesg", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}", serial).ConfigureAwait(false);
        }

        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(res.Value, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync(res.Value.Content).ConfigureAwait(false);
        }

        return 0;
    }

    private async Task<int> EnsureCliRootVerifiedAsync(
        string command,
        string? serial,
        bool yes,
        bool jsonMode,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(serial))
        {
            return await EmitMissingSerialAsync(command, jsonMode).ConfigureAwait(false);
        }

        if (!yes)
        {
            return await EmitYesRequiredAsync(command, jsonMode, serial).ConfigureAwait(false);
        }

        await PrepareDeviceListAsync(cancellationToken).ConfigureAwait(false);
        var cached = rootAccessService!.GetCachedCapabilities(serial);
        if (cached is not { IsRootGranted: true })
        {
            var verifyRes = await rootAccessService.VerifyRootAccessAsync(serial, cancellationToken).ConfigureAwait(false);
            if (!verifyRes.IsSuccess)
            {
                return await EmitCommandErrorAsync(jsonMode, command, verifyRes.Error.Code.ToString(), verifyRes.Error.Message, MapResultExitCode(verifyRes.Error.Code), $"Error: {verifyRes.Error.Message}", serial).ConfigureAwait(false);
            }
        }

        return 0;
    }

    private Task PrepareDeviceListAsync(CancellationToken cancellationToken) =>
        Task.WhenAll(toolRegistry.DetectAsync(cancellationToken), deviceRegistry.RefreshAsync(cancellationToken));

    private Task<int> EmitMissingSerialAsync(string command, bool jsonMode) =>
        EmitCommandErrorAsync(jsonMode, command, "InvalidUsage", "Missing required '--serial' argument.", 2, $"Usage: droidforge-cli {command} --serial <SERIAL>", null);

    private Task<int> EmitYesRequiredAsync(string command, bool jsonMode, string? serial) =>
        EmitCommandErrorAsync(jsonMode, command, "ConfirmationRequired", "Privileged root actions in CLI mode require explicit '--yes' approval.", 2, $"Re-run '{command}' with '--yes' to explicitly authorize privileged root execution.", serial);

    private static bool TryParsePartitionTarget(string raw, out RootPartitionTarget target)
    {
        var normalized = raw.Trim().Replace("_", string.Empty, StringComparison.Ordinal);
        return Enum.TryParse(normalized, ignoreCase: true, out target);
    }
}
