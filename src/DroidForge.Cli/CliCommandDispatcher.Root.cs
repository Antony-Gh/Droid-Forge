using System.Text.Json;
using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Cli;

public sealed partial class CliCommandDispatcher
{
    private async Task<int> RunRootAsync(string[] args, bool yes, bool confirmDestructive, CancellationToken cancellationToken)
    {
        var jsonMode = HasFlag(args, "--json");
        if (args.Length == 0 || IsHelpFlag(args[0]))
        {
            await stdout.WriteLineAsync("Usage: droidforge-cli root <probe|verify|security|modules|module-enable|module-disable|dump-boot|backup-app|restore-app|app-inspect|read-pref|sqlite-schema|ls|dmesg> --serial <SERIAL> [--yes] [--confirm-destructive] [--json]").ConfigureAwait(false);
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
            "security" => await RunRootSecurityAsync(subArgs, yes, jsonMode, cancellationToken).ConfigureAwait(false),
            "modules" => await RunRootModulesAsync(subArgs, yes, jsonMode, cancellationToken).ConfigureAwait(false),
            "module-enable" => await RunRootModuleToggleAsync(subArgs, enabled: true, yes, jsonMode, cancellationToken).ConfigureAwait(false),
            "module-disable" => await RunRootModuleToggleAsync(subArgs, enabled: false, yes, jsonMode, cancellationToken).ConfigureAwait(false),
            "dump-boot" => await RunRootDumpBootAsync(subArgs, yes, jsonMode, cancellationToken).ConfigureAwait(false),
            "backup-app" => await RunRootBackupAppAsync(subArgs, yes, jsonMode, cancellationToken).ConfigureAwait(false),
            "restore-app" => await RunRootRestoreAppAsync(subArgs, yes, confirmDestructive, jsonMode, cancellationToken).ConfigureAwait(false),
            "app-inspect" => await RunRootAppInspectAsync(subArgs, yes, jsonMode, cancellationToken).ConfigureAwait(false),
            "read-pref" => await RunRootReadPrefAsync(subArgs, yes, jsonMode, cancellationToken).ConfigureAwait(false),
            "sqlite-schema" => await RunRootSqliteSchemaAsync(subArgs, yes, jsonMode, cancellationToken).ConfigureAwait(false),
            "ls" => await RunRootLsAsync(subArgs, yes, jsonMode, cancellationToken).ConfigureAwait(false),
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

    private async Task<int> RunRootSecurityAsync(string[] args, bool yes, bool jsonMode, CancellationToken cancellationToken)
    {
        var serial = GetOptionValue(args, "--serial", "-s");
        if (string.IsNullOrWhiteSpace(serial))
        {
            return await EmitMissingSerialAsync("root security", jsonMode).ConfigureAwait(false);
        }

        await PrepareDeviceListAsync(cancellationToken).ConfigureAwait(false);
        if (yes && rootAccessService!.GetCachedCapabilities(serial) is not { IsRootGranted: true })
        {
            var verifyRes = await rootAccessService.VerifyRootAccessAsync(serial, cancellationToken).ConfigureAwait(false);
            if (!verifyRes.IsSuccess)
            {
                return await EmitCommandErrorAsync(jsonMode, "root security", verifyRes.Error.Code.ToString(), verifyRes.Error.Message, MapResultExitCode(verifyRes.Error.Code), $"Error: {verifyRes.Error.Message}", serial).ConfigureAwait(false);
            }
        }

        var res = await rootAccessService!.InspectSecurityAndBootDiagnosticsAsync(serial, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "root security", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}", serial).ConfigureAwait(false);
        }

        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(res.Value, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync(res.Value.Summary).ConfigureAwait(false);
            foreach (var entry in res.Value.DenyListEntries)
            {
                await stdout.WriteLineAsync($"  denylist: {entry}").ConfigureAwait(false);
            }
        }

        return 0;
    }

    private async Task<int> RunRootRestoreAppAsync(string[] args, bool yes, bool confirmDestructive, bool jsonMode, CancellationToken cancellationToken)
    {
        var serial = GetOptionValue(args, "--serial", "-s");
        var backupDir = GetOptionValue(args, "--backup-dir", "--dir");
        if (string.IsNullOrWhiteSpace(serial) || string.IsNullOrWhiteSpace(backupDir))
        {
            return await EmitCommandErrorAsync(jsonMode, "root restore-app", "InvalidUsage", "Both --serial and --backup-dir <DIR> are required.", 2, "Usage: droidforge-cli root restore-app --serial <SERIAL> --backup-dir <DIR> [--restore-apk] --yes --confirm-destructive [--json]", serial).ConfigureAwait(false);
        }

        if (await EnsureCriticalDestructiveApprovalAsync("root restore-app", yes, confirmDestructive, jsonMode, serial).ConfigureAwait(false) is { } destructiveExit)
        {
            return destructiveExit;
        }

        if (!LocalDestinationGuard.TryValidateRootDirectory(backupDir, out var safeDir, out var dirErr) || !Directory.Exists(safeDir))
        {
            return await EmitCommandErrorAsync(jsonMode, "root restore-app", nameof(ErrorCode.ValidationFailed), dirErr ?? $"Backup directory does not exist: '{backupDir}'.", 2, dirErr ?? $"Backup directory does not exist: '{backupDir}'.", serial).ConfigureAwait(false);
        }

        var gateExit = await EnsureCliRootVerifiedAsync("root restore-app", serial, yes, jsonMode, cancellationToken).ConfigureAwait(false);
        if (gateExit != 0) return gateExit;

        var restoreApk = HasFlag(args, "--restore-apk");
        var res = await rootAccessService!.RestoreAppAndPrivateDataAsync(serial, safeDir, restoreApk, isAdvancedMode: true, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "root restore-app", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}", serial).ConfigureAwait(false);
        }

        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(res.Value, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync($"Restored {res.Value.PackageName} ({res.Value.OwnershipSummary}; {res.Value.SelinuxRestoreStatus})").ConfigureAwait(false);
        }

        return 0;
    }

    private async Task<int> RunRootReadPrefAsync(string[] args, bool yes, bool jsonMode, CancellationToken cancellationToken)
    {
        var serial = GetOptionValue(args, "--serial", "-s");
        var rawPath = GetOptionValue(args, "--path");
        if (string.IsNullOrWhiteSpace(serial) || string.IsNullOrWhiteSpace(rawPath) || !RemotePath.TryCreate(rawPath, out var parsedRemote) || parsedRemote is not { } remotePath)
        {
            return await EmitCommandErrorAsync(jsonMode, "root read-pref", "InvalidUsage", "Both --serial and valid POSIX --path </data/user/0/...> are required.", 2, "Usage: droidforge-cli root read-pref --serial <SERIAL> --path </data/user/0/.../prefs.xml> --yes [--json]", serial).ConfigureAwait(false);
        }

        var gateExit = await EnsureCliRootVerifiedAsync("root read-pref", serial, yes, jsonMode, cancellationToken).ConfigureAwait(false);
        if (gateExit != 0) return gateExit;

        var res = await rootAccessService!.ReadAppSharedPrefsFileAsync(serial, remotePath, isAdvancedMode: true, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "root read-pref", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}", serial).ConfigureAwait(false);
        }

        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(res.Value, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync($"{res.Value.FileName} ({res.Value.Entries.Count} entries):").ConfigureAwait(false);
            foreach (var entry in res.Value.Entries)
            {
                await stdout.WriteLineAsync($"  [{entry.Type}] {entry.Key} = {entry.Value}").ConfigureAwait(false);
            }
        }

        return 0;
    }

    private async Task<int> RunRootSqliteSchemaAsync(string[] args, bool yes, bool jsonMode, CancellationToken cancellationToken)
    {
        var serial = GetOptionValue(args, "--serial", "-s");
        var rawPath = GetOptionValue(args, "--path");
        if (string.IsNullOrWhiteSpace(serial) || string.IsNullOrWhiteSpace(rawPath) || !RemotePath.TryCreate(rawPath, out var parsedRemote) || parsedRemote is not { } remotePath)
        {
            return await EmitCommandErrorAsync(jsonMode, "root sqlite-schema", "InvalidUsage", "Both --serial and valid POSIX --path </data/user/0/...> are required.", 2, "Usage: droidforge-cli root sqlite-schema --serial <SERIAL> --path </data/user/0/.../app.db> --yes [--json]", serial).ConfigureAwait(false);
        }

        var gateExit = await EnsureCliRootVerifiedAsync("root sqlite-schema", serial, yes, jsonMode, cancellationToken).ConfigureAwait(false);
        if (gateExit != 0) return gateExit;

        var res = await rootAccessService!.ReadAppSqlitePreviewAsync(serial, remotePath, isAdvancedMode: true, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "root sqlite-schema", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}", serial).ConfigureAwait(false);
        }

        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(res.Value, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync($"{res.Value.FileName}: {res.Value.Encoding}, page={res.Value.PageSize}, WAL={res.Value.IsWalMode}, user_version={res.Value.UserVersion}, objects={res.Value.SchemaObjects.Count}").ConfigureAwait(false);
            foreach (var obj in res.Value.SchemaObjects)
            {
                await stdout.WriteLineAsync($"  {obj.ObjectType,-7} {obj.Name}").ConfigureAwait(false);
            }
        }

        return 0;
    }

    private async Task<int> RunRootLsAsync(string[] args, bool yes, bool jsonMode, CancellationToken cancellationToken)
    {
        var serial = GetOptionValue(args, "--serial", "-s");
        var rawPath = GetOptionValue(args, "--path") ?? "/";
        if (string.IsNullOrWhiteSpace(serial) || !RemotePath.TryCreate(rawPath, out var parsedRemote) || parsedRemote is not { } remotePath)
        {
            return await EmitCommandErrorAsync(jsonMode, "root ls", "InvalidUsage", "--serial and valid POSIX --path are required.", 2, "Usage: droidforge-cli root ls --serial <SERIAL> --path </data/adb> --yes [--json]", serial).ConfigureAwait(false);
        }

        var gateExit = await EnsureCliRootVerifiedAsync("root ls", serial, yes, jsonMode, cancellationToken).ConfigureAwait(false);
        if (gateExit != 0) return gateExit;

        var res = await rootAccessService!.ListRootDirectoryAsync(serial, remotePath, isAdvancedMode: true, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "root ls", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}", serial).ConfigureAwait(false);
        }

        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(res.Value, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            foreach (var e in res.Value)
            {
                var tag = e.IsDirectory ? "<DIR>" : e.IsSymlink ? "<LNK>" : $"{e.Size,10}";
                await stdout.WriteLineAsync($"{tag}  {e.FullPath}").ConfigureAwait(false);
            }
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
