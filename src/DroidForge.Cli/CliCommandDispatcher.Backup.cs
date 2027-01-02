using System.Text.Json;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Cli;

public sealed partial class CliCommandDispatcher
{
    private async Task<int> RunBackupAsync(string[] args, bool yes, CancellationToken cancellationToken)
    {
        var jsonMode = HasFlag(args, "--json");
        if (args.Length == 0 || IsHelpFlag(args[0]))
        {
            await stdout.WriteLineAsync("Usage: droidforge-cli backup <list|presets|create|verify|preview|restore> [options] [--yes] [--json]").ConfigureAwait(false);
            return 0;
        }

        if (backupService is null)
        {
            return await EmitCommandErrorAsync(jsonMode, "backup", "Unavailable", "Backup service is not configured in this CLI host.", 3, "Backup service is not configured.").ConfigureAwait(false);
        }

        var sub = args[0].Trim().ToLowerInvariant();
        var subArgs = args.Skip(1).ToArray();

        return sub switch
        {
            "list" => await RunBackupListAsync(jsonMode, cancellationToken).ConfigureAwait(false),
            "presets" => await RunBackupPresetsAsync(jsonMode).ConfigureAwait(false),
            "create" => await RunBackupCreateAsync(subArgs, yes, jsonMode, cancellationToken).ConfigureAwait(false),
            "verify" => await RunBackupVerifyAsync(subArgs, jsonMode, cancellationToken).ConfigureAwait(false),
            "preview" => await RunBackupPreviewAsync(subArgs, jsonMode, cancellationToken).ConfigureAwait(false),
            "restore" => await RunBackupRestoreAsync(subArgs, yes, jsonMode, cancellationToken).ConfigureAwait(false),
            _ => await EmitCommandErrorAsync(
                jsonMode,
                command: "backup",
                code: "UnknownCommand",
                message: $"Unknown backup subcommand '{sub}'. Run 'droidforge-cli backup --help' for usage.",
                exitCode: 2,
                plainTextMessage: $"Unknown backup subcommand '{sub}'.").ConfigureAwait(false),
        };
    }

    private async Task<int> RunBackupListAsync(bool jsonMode, CancellationToken cancellationToken)
    {
        var res = await backupService!.ListBackupsAsync(cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "backup list", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}").ConfigureAwait(false);
        }

        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(res.Value, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            foreach (var b in res.Value)
            {
                await stdout.WriteLineAsync($"{b.Id}  {b.DeviceSerial}  {b.FileCount} file(s)  {b.TotalBytes} B  {b.BackupPath}").ConfigureAwait(false);
            }
        }

        return 0;
    }

    private async Task<int> RunBackupPresetsAsync(bool jsonMode)
    {
        var presets = backupService!.DefaultPresets;
        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(presets, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            foreach (var p in presets)
            {
                await stdout.WriteLineAsync($"{p.Id,-14} {p.RemotePath,-24} {p.Label}").ConfigureAwait(false);
            }
        }

        return 0;
    }

    private async Task<int> RunBackupCreateAsync(string[] args, bool yes, bool jsonMode, CancellationToken cancellationToken)
    {
        var serial = GetOptionValue(args, "--serial", "-s");
        var outDir = GetOptionValue(args, "--out", "-o");
        if (string.IsNullOrWhiteSpace(serial) || string.IsNullOrWhiteSpace(outDir))
        {
            return await EmitCommandErrorAsync(jsonMode, "backup create", "InvalidUsage", "Both --serial and --out <DIR> are required.", 2, "Usage: droidforge-cli backup create --serial <SERIAL> --out <DIR> [--path </sdcard/Download> ...] --yes [--json]", serial).ConfigureAwait(false);
        }

        if (!yes)
        {
            return await EmitCommandErrorAsync(jsonMode, "backup create", "ConfirmationRequired", "Creating backups in CLI mode requires '--yes'.", 2, "Re-run 'backup create' with '--yes' to authorize.", serial).ConfigureAwait(false);
        }

        if (!LocalDestinationGuard.TryValidateRootDirectory(outDir, out var safeOutDir, out var dirErr))
        {
            return await EmitCommandErrorAsync(jsonMode, "backup create", nameof(ErrorCode.ValidationFailed), dirErr ?? "Invalid destination directory.", 2, dirErr ?? "Invalid destination directory.", serial).ConfigureAwait(false);
        }

        var paths = GetAllOptionValues(args, "--path");
        if (paths.Count == 0)
        {
            paths = backupService!.DefaultPresets.Select(p => p.RemotePath).ToArray();
        }

        var password = GetOptionValue(args, "--password");
        var baseline = GetOptionValue(args, "--incremental-from", "--baseline");
        await PrepareDeviceListAsync(cancellationToken).ConfigureAwait(false);
        var res = string.IsNullOrWhiteSpace(baseline)
            ? await backupService!.CreateBackupAsync(serial, safeOutDir, paths, password, progress: null, cancellationToken).ConfigureAwait(false)
            : await backupService!.CreateIncrementalBackupAsync(serial, safeOutDir, paths, baseline, password, progress: null, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "backup create", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}", serial).ConfigureAwait(false);
        }

        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(res.Value, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync($"Created backup '{res.Value.Id}' ({res.Value.FileCount} files, {res.Value.TotalBytes} B) -> {res.Value.BackupPath}").ConfigureAwait(false);
        }

        return 0;
    }

    private async Task<int> RunBackupVerifyAsync(string[] args, bool jsonMode, CancellationToken cancellationToken)
    {
        var target = GetOptionValue(args, "--target", "--id", "--path");
        if (string.IsNullOrWhiteSpace(target))
        {
            return await EmitCommandErrorAsync(jsonMode, "backup verify", "InvalidUsage", "--target <ID_OR_PATH> is required.", 2, "Usage: droidforge-cli backup verify --target <ID_OR_PATH> [--json]").ConfigureAwait(false);
        }

        var password = GetOptionValue(args, "--password");
        var res = await backupService!.VerifyBackupAsync(target, password, progress: null, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "backup verify", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}").ConfigureAwait(false);
        }

        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(res.Value, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync($"{res.Value.BackupId}: Valid={res.Value.IsValid}, Checked={res.Value.CheckedFileCount}, Missing={res.Value.MissingFiles}, Corrupted={res.Value.CorruptedFiles}").ConfigureAwait(false);
        }

        return res.Value.IsValid ? 0 : 4;
    }

    private async Task<int> RunBackupPreviewAsync(string[] args, bool jsonMode, CancellationToken cancellationToken)
    {
        var serial = GetOptionValue(args, "--serial", "-s");
        var id = GetOptionValue(args, "--id");
        if (string.IsNullOrWhiteSpace(serial) || string.IsNullOrWhiteSpace(id))
        {
            return await EmitCommandErrorAsync(jsonMode, "backup preview", "InvalidUsage", "Both --serial and --id are required.", 2, "Usage: droidforge-cli backup preview --serial <SERIAL> --id <BACKUP_ID> [--json]", serial).ConfigureAwait(false);
        }

        await PrepareDeviceListAsync(cancellationToken).ConfigureAwait(false);
        var res = await backupService!.PreviewRestoreAsync(serial, id, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "backup preview", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}", serial).ConfigureAwait(false);
        }

        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(res.Value, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync($"Restore preview for '{res.Value.BackupId}': {res.Value.Items.Count} item(s) ({res.Value.NewCount} new, {res.Value.ExistingCount} existing, {res.Value.TotalBytes} B)").ConfigureAwait(false);
        }

        return 0;
    }

    private async Task<int> RunBackupRestoreAsync(string[] args, bool yes, bool jsonMode, CancellationToken cancellationToken)
    {
        var serial = GetOptionValue(args, "--serial", "-s");
        var id = GetOptionValue(args, "--id");
        if (string.IsNullOrWhiteSpace(serial) || string.IsNullOrWhiteSpace(id))
        {
            return await EmitCommandErrorAsync(jsonMode, "backup restore", "InvalidUsage", "Both --serial and --id are required.", 2, "Usage: droidforge-cli backup restore --serial <SERIAL> --id <BACKUP_ID> [--conflict skip|overwrite] [--item <REL> ...] --yes [--json]", serial).ConfigureAwait(false);
        }

        if (!yes)
        {
            return await EmitCommandErrorAsync(jsonMode, "backup restore", "ConfirmationRequired", "Restoring backups onto a device in CLI mode requires '--yes'.", 2, "Re-run 'backup restore' with '--yes' to authorize.", serial).ConfigureAwait(false);
        }

        await PrepareDeviceListAsync(cancellationToken).ConfigureAwait(false);
        var selectedItems = GetAllOptionValues(args, "--item");
        if (selectedItems.Count == 0)
        {
            var previewRes = await backupService!.PreviewRestoreAsync(serial, id, cancellationToken).ConfigureAwait(false);
            if (!previewRes.IsSuccess)
            {
                return await EmitCommandErrorAsync(jsonMode, "backup restore", previewRes.Error.Code.ToString(), previewRes.Error.Message, MapResultExitCode(previewRes.Error.Code), $"Error: {previewRes.Error.Message}", serial).ConfigureAwait(false);
            }

            selectedItems = previewRes.Value.Items.Select(i => i.RelativePath).ToArray();
        }

        var conflictRaw = GetOptionValue(args, "--conflict");
        var conflictMode = string.Equals(conflictRaw, "overwrite", StringComparison.OrdinalIgnoreCase)
            ? BackupRestoreConflictMode.OverwriteExisting
            : BackupRestoreConflictMode.SkipExisting;
        var password = GetOptionValue(args, "--password");

        var res = await backupService!.RestoreBackupAsync(serial, id, selectedItems, conflictMode, password, progress: null, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "backup restore", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}", serial).ConfigureAwait(false);
        }

        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(res.Value, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync($"Restored '{res.Value.BackupId}': Restored={res.Value.RestoredFiles}, Skipped={res.Value.SkippedFiles}, Failed={res.Value.FailedFiles}").ConfigureAwait(false);
        }

        return res.Value.FailedFiles == 0 ? 0 : 4;
    }
}
