using System.Text.Json;
using DroidForge.Core.Enums;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Cli;

public sealed partial class CliCommandDispatcher
{
    private async Task<int> RunFilesAsync(string[] args, bool yes, CancellationToken cancellationToken)
    {
        var jsonMode = HasFlag(args, "--json");
        if (args.Length == 0 || IsHelpFlag(args[0]))
        {
            await stdout.WriteLineAsync("Usage: droidforge-cli files <roots|ls|mkdir|get|put> --serial <SERIAL> [options] [--yes] [--json]").ConfigureAwait(false);
            return 0;
        }

        var sub = args[0].Trim().ToLowerInvariant();
        var subArgs = args.Skip(1).ToArray();

        return sub switch
        {
            "roots" => await RunFilesRootsAsync(subArgs, jsonMode, cancellationToken).ConfigureAwait(false),
            "ls" => await RunFilesLsAsync(subArgs, jsonMode, cancellationToken).ConfigureAwait(false),
            "mkdir" => await RunFilesMkdirAsync(subArgs, yes, jsonMode, cancellationToken).ConfigureAwait(false),
            "get" => await RunFilesGetAsync(subArgs, yes, jsonMode, cancellationToken).ConfigureAwait(false),
            "put" => await RunFilesPutAsync(subArgs, yes, jsonMode, cancellationToken).ConfigureAwait(false),
            _ => await EmitCommandErrorAsync(
                jsonMode,
                command: "files",
                code: "UnknownCommand",
                message: $"Unknown files subcommand '{sub}'. Run 'droidforge-cli files --help' for usage.",
                exitCode: 2,
                plainTextMessage: $"Unknown files subcommand '{sub}'.").ConfigureAwait(false),
        };
    }

    private async Task<int> RunFilesRootsAsync(string[] args, bool jsonMode, CancellationToken cancellationToken)
    {
        if (fileManagerService is null)
        {
            return await EmitCommandErrorAsync(jsonMode, "files roots", "Unavailable", "File manager service is not configured.", 3, "File manager service is not configured.").ConfigureAwait(false);
        }

        var serial = GetOptionValue(args, "--serial", "-s");
        if (string.IsNullOrWhiteSpace(serial))
        {
            return await EmitMissingSerialAsync("files roots", jsonMode).ConfigureAwait(false);
        }

        await PrepareDeviceListAsync(cancellationToken).ConfigureAwait(false);
        var includeAdvanced = HasFlag(args, "--advanced");
        var res = await fileManagerService.DiscoverStorageRootsAsync(serial, includeAdvanced, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "files roots", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}", serial).ConfigureAwait(false);
        }

        if (jsonMode)
        {
            var payload = res.Value.Select(r => new
            {
                r.DisplayName,
                Path = r.Path.Value,
                Kind = r.Kind.ToString(),
                AccessState = r.AccessState.ToString(),
                r.Notes,
            }).ToArray();
            await stdout.WriteLineAsync(JsonSerializer.Serialize(payload, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            foreach (var r in res.Value)
            {
                await stdout.WriteLineAsync($"{r.Path.Value,-24} {r.DisplayName,-22} {r.Kind}").ConfigureAwait(false);
            }
        }

        return 0;
    }

    private async Task<int> RunFilesLsAsync(string[] args, bool jsonMode, CancellationToken cancellationToken)
    {
        if (fileManagerService is null)
        {
            return await EmitCommandErrorAsync(jsonMode, "files ls", "Unavailable", "File manager service is not configured.", 3, "File manager service is not configured.").ConfigureAwait(false);
        }

        var serial = GetOptionValue(args, "--serial", "-s");
        if (string.IsNullOrWhiteSpace(serial))
        {
            return await EmitMissingSerialAsync("files ls", jsonMode).ConfigureAwait(false);
        }

        var rawPath = GetOptionValue(args, "--path") ?? "/sdcard";
        if (!RemotePath.TryCreate(rawPath, out var parsedRemote) || parsedRemote is not { } remotePath)
        {
            return await EmitCommandErrorAsync(jsonMode, "files ls", nameof(ErrorCode.InvalidArgument), $"Invalid POSIX remote path '{rawPath}'.", 2, $"Invalid POSIX remote path '{rawPath}'.", serial).ConfigureAwait(false);
        }

        await PrepareDeviceListAsync(cancellationToken).ConfigureAwait(false);
        var res = await fileManagerService.ListDirectoryAsync(serial, remotePath, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "files ls", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}", serial).ConfigureAwait(false);
        }

        if (jsonMode)
        {
            var payload = new
            {
                Path = res.Value.Path.Value,
                AccessState = res.Value.Capability.AccessState.ToString(),
                CanBrowse = res.Value.Capability.CanBrowse,
                Entries = res.Value.Entries.Select(e => new
                {
                    e.Name,
                    e.FullPath,
                    e.IsDirectory,
                    e.IsRegularFile,
                    e.IsSymlink,
                    e.Size,
                    e.ModifiedAt,
                }).ToArray(),
            };
            await stdout.WriteLineAsync(JsonSerializer.Serialize(payload, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync($"{res.Value.Path.Value} ({res.Value.Entries.Count} entries, {res.Value.Capability.AccessState})").ConfigureAwait(false);
            foreach (var entry in res.Value.Entries)
            {
                var kind = entry.IsDirectory ? "<DIR>" : entry.IsSymlink ? "<LNK>" : $"{entry.Size,10}";
                await stdout.WriteLineAsync($"  {kind}  {entry.Name}").ConfigureAwait(false);
            }
        }

        return 0;
    }

    private async Task<int> RunFilesMkdirAsync(string[] args, bool yes, bool jsonMode, CancellationToken cancellationToken)
    {
        if (fileManagerService is null)
        {
            return await EmitCommandErrorAsync(jsonMode, "files mkdir", "Unavailable", "File manager service is not configured.", 3, "File manager service is not configured.").ConfigureAwait(false);
        }

        var serial = GetOptionValue(args, "--serial", "-s");
        var parentRaw = GetOptionValue(args, "--parent");
        var folderName = GetOptionValue(args, "--name");
        if (string.IsNullOrWhiteSpace(serial) || string.IsNullOrWhiteSpace(parentRaw) || string.IsNullOrWhiteSpace(folderName) || !RemotePath.TryCreate(parentRaw, out var parsedParent) || parsedParent is not { } parentPath)
        {
            return await EmitCommandErrorAsync(jsonMode, "files mkdir", "InvalidUsage", "--serial, --parent </sdcard/...>, and --name <FOLDER> are required.", 2, "Usage: droidforge-cli files mkdir --serial <SERIAL> --parent </sdcard> --name <FOLDER> --yes [--json]", serial).ConfigureAwait(false);
        }

        if (!yes)
        {
            return await EmitCommandErrorAsync(jsonMode, "files mkdir", "ConfirmationRequired", "Creating remote folders in CLI mode requires '--yes'.", 2, "Re-run 'files mkdir' with '--yes' to authorize.", serial).ConfigureAwait(false);
        }

        await PrepareDeviceListAsync(cancellationToken).ConfigureAwait(false);
        var (_, outcome) = await fileManagerService.CreateDirectoryAsync(serial, parentPath, folderName, cancellationToken).ConfigureAwait(false);
        if (!outcome.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "files mkdir", outcome.Error.Code.ToString(), outcome.Error.Message, MapResultExitCode(outcome.Error.Code), $"Error: {outcome.Error.Message}", serial).ConfigureAwait(false);
        }

        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(new { Serial = serial, CreatedPath = outcome.Value.Value }, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync($"Created directory: {outcome.Value.Value}").ConfigureAwait(false);
        }

        return 0;
    }

    private async Task<int> RunFilesGetAsync(string[] args, bool yes, bool jsonMode, CancellationToken cancellationToken)
    {
        if (transferQueueService is null)
        {
            return await EmitCommandErrorAsync(jsonMode, "files get", "Unavailable", "Transfer queue service is not configured.", 3, "Transfer queue service is not configured.").ConfigureAwait(false);
        }

        var serial = GetOptionValue(args, "--serial", "-s");
        var remoteRaw = GetOptionValue(args, "--remote");
        var outDir = GetOptionValue(args, "--out", "-o");
        if (string.IsNullOrWhiteSpace(serial) || string.IsNullOrWhiteSpace(remoteRaw) || string.IsNullOrWhiteSpace(outDir) || !RemotePath.TryCreate(remoteRaw, out var parsedRemote) || parsedRemote is not { } remotePath)
        {
            return await EmitCommandErrorAsync(jsonMode, "files get", "InvalidUsage", "--serial, --remote </sdcard/...>, and --out <DIR> are required.", 2, "Usage: droidforge-cli files get --serial <SERIAL> --remote </sdcard/file.bin> --out <HOST_DIR> [--conflict skip|overwrite|rename] --yes [--json]", serial).ConfigureAwait(false);
        }

        if (!yes)
        {
            return await EmitCommandErrorAsync(jsonMode, "files get", "ConfirmationRequired", "Downloading device files in CLI mode requires '--yes'.", 2, "Re-run 'files get' with '--yes' to authorize.", serial).ConfigureAwait(false);
        }

        if (!LocalDestinationGuard.TryValidateRootDirectory(outDir, out var safeOutDir, out var dirErr))
        {
            return await EmitCommandErrorAsync(jsonMode, "files get", nameof(ErrorCode.ValidationFailed), dirErr ?? "Invalid destination directory.", 2, dirErr ?? "Invalid destination directory.", serial).ConfigureAwait(false);
        }

        var conflict = ParseTransferConflictPolicy(GetOptionValue(args, "--conflict"));
        await PrepareDeviceListAsync(cancellationToken).ConfigureAwait(false);
        await transferQueueService.InitializeAsync(cancellationToken).ConfigureAwait(false);

        var enqueueRes = await transferQueueService.EnqueueDownloadAsync(serial, remotePath, safeOutDir, conflictPolicy: conflict, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (!enqueueRes.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "files get", enqueueRes.Error.Code.ToString(), enqueueRes.Error.Message, MapResultExitCode(enqueueRes.Error.Code), $"Error: {enqueueRes.Error.Message}", serial).ConfigureAwait(false);
        }

        transferQueueService.StartQueuedJobs();
        var completed = await transferQueueService.WaitForJobAsync(enqueueRes.Value.Id, cancellationToken).ConfigureAwait(false) ?? enqueueRes.Value;
        if (completed.State != TransferJobState.Completed)
        {
            var errMsg = completed.ErrorMessage ?? $"Download finished with state {completed.State}.";
            return await EmitCommandErrorAsync(jsonMode, "files get", nameof(ErrorCode.CommandFailed), errMsg, 4, $"Error: {errMsg}", serial).ConfigureAwait(false);
        }

        if (jsonMode)
        {
            var payload = new
            {
                completed.Id,
                completed.DeviceSerial,
                Direction = completed.Direction.ToString(),
                completed.SourcePath,
                completed.DestinationPath,
                completed.TotalBytes,
                completed.TransferredBytes,
                State = completed.State.ToString(),
                ConflictPolicy = completed.ConflictPolicy.ToString(),
                IntegrityStatus = completed.IntegrityStatus.ToString(),
                completed.LocalSha256,
                completed.ExpectedSha256,
                completed.OperationId,
                completed.CreatedAt,
                completed.CompletedAt,
            };
            await stdout.WriteLineAsync(JsonSerializer.Serialize(payload, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync($"Downloaded {completed.SourcePath} -> {completed.DestinationPath} ({completed.TransferredBytes} B, SHA-256={completed.LocalSha256 ?? "n/a"})").ConfigureAwait(false);
        }

        return 0;
    }

    private async Task<int> RunFilesPutAsync(string[] args, bool yes, bool jsonMode, CancellationToken cancellationToken)
    {
        if (transferQueueService is null)
        {
            return await EmitCommandErrorAsync(jsonMode, "files put", "Unavailable", "Transfer queue service is not configured.", 3, "Transfer queue service is not configured.").ConfigureAwait(false);
        }

        var serial = GetOptionValue(args, "--serial", "-s");
        var localFile = GetOptionValue(args, "--file", "-f");
        var remoteDirRaw = GetOptionValue(args, "--remote");
        if (string.IsNullOrWhiteSpace(serial) || string.IsNullOrWhiteSpace(localFile) || string.IsNullOrWhiteSpace(remoteDirRaw) || !RemotePath.TryCreate(remoteDirRaw, out var parsedRemoteDir) || parsedRemoteDir is not { } remoteDir)
        {
            return await EmitCommandErrorAsync(jsonMode, "files put", "InvalidUsage", "--serial, --file <HOST_FILE>, and --remote </sdcard/...> are required.", 2, "Usage: droidforge-cli files put --serial <SERIAL> --file <PATH> --remote </sdcard/Download> [--conflict skip|overwrite|rename] --yes [--json]", serial).ConfigureAwait(false);
        }

        if (!File.Exists(localFile))
        {
            return await EmitCommandErrorAsync(jsonMode, "files put", nameof(ErrorCode.ValidationFailed), $"Host source file not found: '{localFile}'.", 2, $"Host source file not found: '{localFile}'.", serial).ConfigureAwait(false);
        }

        if (!yes)
        {
            return await EmitCommandErrorAsync(jsonMode, "files put", "ConfirmationRequired", "Uploading files to the device in CLI mode requires '--yes'.", 2, "Re-run 'files put' with '--yes' to authorize.", serial).ConfigureAwait(false);
        }

        var conflict = ParseTransferConflictPolicy(GetOptionValue(args, "--conflict"));
        await PrepareDeviceListAsync(cancellationToken).ConfigureAwait(false);
        await transferQueueService.InitializeAsync(cancellationToken).ConfigureAwait(false);

        var enqueueRes = await transferQueueService.EnqueueUploadAsync(serial, Path.GetFullPath(localFile), remoteDir, conflictPolicy: conflict, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (!enqueueRes.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "files put", enqueueRes.Error.Code.ToString(), enqueueRes.Error.Message, MapResultExitCode(enqueueRes.Error.Code), $"Error: {enqueueRes.Error.Message}", serial).ConfigureAwait(false);
        }

        transferQueueService.StartQueuedJobs();
        var completed = await transferQueueService.WaitForJobAsync(enqueueRes.Value.Id, cancellationToken).ConfigureAwait(false) ?? enqueueRes.Value;
        if (completed.State != TransferJobState.Completed)
        {
            var errMsg = completed.ErrorMessage ?? $"Upload finished with state {completed.State}.";
            return await EmitCommandErrorAsync(jsonMode, "files put", nameof(ErrorCode.CommandFailed), errMsg, 4, $"Error: {errMsg}", serial).ConfigureAwait(false);
        }

        if (jsonMode)
        {
            var payload = new
            {
                completed.Id,
                completed.DeviceSerial,
                Direction = completed.Direction.ToString(),
                completed.SourcePath,
                completed.DestinationPath,
                completed.TotalBytes,
                completed.TransferredBytes,
                State = completed.State.ToString(),
                ConflictPolicy = completed.ConflictPolicy.ToString(),
                IntegrityStatus = completed.IntegrityStatus.ToString(),
                completed.LocalSha256,
                completed.ExpectedSha256,
                completed.OperationId,
                completed.CreatedAt,
                completed.CompletedAt,
            };
            await stdout.WriteLineAsync(JsonSerializer.Serialize(payload, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync($"Uploaded {completed.SourcePath} -> {completed.DestinationPath} ({completed.TransferredBytes} B)").ConfigureAwait(false);
        }

        return 0;
    }

    private static TransferConflictPolicy ParseTransferConflictPolicy(string? raw) =>
        raw?.Trim().ToLowerInvariant() switch
        {
            "overwrite" or "overwritewithconfirmation" => TransferConflictPolicy.OverwriteWithConfirmation,
            "rename" => TransferConflictPolicy.Rename,
            _ => TransferConflictPolicy.Skip,
        };
}
