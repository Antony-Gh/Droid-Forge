using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DroidForge.Application.Operations;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using Microsoft.Extensions.Logging;

namespace DroidForge.Application.Services;

public interface IBackupService
{
    IReadOnlyList<BackupSourceTarget> DefaultPresets { get; }

    Task<Result<IReadOnlyList<BackupRecord>>> ListBackupsAsync(CancellationToken cancellationToken = default);

    Task<Result<BackupRecord>> CreateBackupAsync(
        string serial,
        string destinationRootDirectory,
        IReadOnlyList<string> remoteSourcePaths,
        IProgress<BackupProgressInfo>? progress = null,
        CancellationToken cancellationToken = default);

    Task<Result<BackupRecord>> CreateBackupAsync(
        string serial,
        string destinationRootDirectory,
        IReadOnlyList<string> remoteSourcePaths,
        string? encryptionPassword,
        IProgress<BackupProgressInfo>? progress = null,
        CancellationToken cancellationToken = default) =>
        string.IsNullOrEmpty(encryptionPassword)
            ? CreateBackupAsync(serial, destinationRootDirectory, remoteSourcePaths, progress, cancellationToken)
            : Task.FromResult(Result<BackupRecord>.Failure(Core.Enums.ErrorCode.CommandFailed, "Encrypted backup creation is not implemented on this backup provider."));

    Task<Result<BackupRecord>> CreateIncrementalBackupAsync(
        string serial,
        string destinationRootDirectory,
        IReadOnlyList<string> remoteSourcePaths,
        string baseBackupIdOrPath,
        string? encryptionPassword = null,
        IProgress<BackupProgressInfo>? progress = null,
        CancellationToken cancellationToken = default) =>
        CreateBackupAsync(serial, destinationRootDirectory, remoteSourcePaths, encryptionPassword, progress, cancellationToken);

    Task<Result<BackupVerificationResult>> VerifyBackupAsync(
        string backupIdOrPath,
        IProgress<BackupProgressInfo>? progress = null,
        CancellationToken cancellationToken = default);

    Task<Result<BackupVerificationResult>> VerifyBackupAsync(
        string backupIdOrPath,
        string? decryptionPassword,
        IProgress<BackupProgressInfo>? progress = null,
        CancellationToken cancellationToken = default) =>
        VerifyBackupAsync(backupIdOrPath, progress, cancellationToken);

    Task<Result<BackupRestorePreview>> PreviewRestoreAsync(
        string serial,
        string backupId,
        CancellationToken cancellationToken = default);

    Task<Result<BackupRestoreSummary>> RestoreBackupAsync(
        string serial,
        string backupId,
        IReadOnlyList<string> selectedRelativePaths,
        BackupRestoreConflictMode conflictMode,
        IProgress<BackupProgressInfo>? progress = null,
        CancellationToken cancellationToken = default);

    Task<Result<BackupRestoreSummary>> RestoreBackupAsync(
        string serial,
        string backupId,
        IReadOnlyList<string> selectedRelativePaths,
        BackupRestoreConflictMode conflictMode,
        string? decryptionPassword,
        IProgress<BackupProgressInfo>? progress = null,
        CancellationToken cancellationToken = default) =>
        string.IsNullOrEmpty(decryptionPassword)
            ? RestoreBackupAsync(serial, backupId, selectedRelativePaths, conflictMode, progress, cancellationToken)
            : Task.FromResult(Result<BackupRestoreSummary>.Failure(Core.Enums.ErrorCode.CommandFailed, "Encrypted backup restore is not implemented on this backup provider."));

    Task<Result<BackupRecord>> ImportExistingBackupAsync(
        string backupFolderPath,
        CancellationToken cancellationToken = default);

    Task<Result> DeleteBackupAsync(
        string backupId,
        bool deleteFilesOnDisk,
        CancellationToken cancellationToken = default);
}

public sealed class BackupService(
    IAdbSyncClient syncClient,
    IAdbFileMutationClient mutationClient,
    IDeviceRegistry deviceRegistry,
    IBackupRepository backupRepository,
    IOperationEngine operationEngine,
    TimeProvider timeProvider,
    ILogger<BackupService> logger,
    ICompanionSessionService? companionSessionService = null) : IBackupService
{
    private const string ManifestFileName = "manifest.json";
    private const string IncompleteMarkerName = ".droidforge-incomplete";
    private const string FilesDirectoryName = "files";

    /// <summary>
    /// Maximum per-file size (32 MiB) for post-restore remote SHA-256 readback verification.
    /// Larger restored files undergo post-restore remote byte-size verification only and are reported explicitly as size-only verified.
    /// </summary>
    public const long MaxRemoteHashReadbackBytes = 32L * 1024 * 1024;

    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public IReadOnlyList<BackupSourceTarget> DefaultPresets { get; } =
    [
        new("dcim", "Camera & DCIM", "/sdcard/DCIM", BackupPresetCategory.Photos, "Camera photos, screenshots, and recorded clips"),
        new("pictures", "Pictures", "/sdcard/Pictures", BackupPresetCategory.Photos, "Saved images, screenshots, and edited photos"),
        new("movies", "Movies & Videos", "/sdcard/Movies", BackupPresetCategory.Videos, "Downloaded and exported videos"),
        new("documents", "Documents", "/sdcard/Documents", BackupPresetCategory.Documents, "PDFs, office files, and user documents"),
        new("downloads", "Downloads", "/sdcard/Download", BackupPresetCategory.Downloads, "Browser downloads and received files"),
        new("music", "Music & Audio", "/sdcard/Music", BackupPresetCategory.Music, "Local audio tracks and voice exports"),
    ];

    public async Task<Result<IReadOnlyList<BackupRecord>>> ListBackupsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var records = await backupRepository.GetAllAsync(cancellationToken).ConfigureAwait(false);
            return Result<IReadOnlyList<BackupRecord>>.Success(records);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to query backup history.");
            return Result<IReadOnlyList<BackupRecord>>.Failure(ErrorCode.StorageError, "Failed to read backup archives from database.", ex.Message);
        }
    }

    public Task<Result<BackupRecord>> CreateBackupAsync(
        string serial,
        string destinationRootDirectory,
        IReadOnlyList<string> remoteSourcePaths,
        IProgress<BackupProgressInfo>? progress = null,
        CancellationToken cancellationToken = default) =>
        CreateBackupAsync(serial, destinationRootDirectory, remoteSourcePaths, encryptionPassword: null, progress, cancellationToken);

    public async Task<Result<BackupRecord>> CreateBackupAsync(
        string serial,
        string destinationRootDirectory,
        IReadOnlyList<string> remoteSourcePaths,
        string? encryptionPassword,
        IProgress<BackupProgressInfo>? progress = null,
        CancellationToken cancellationToken = default) =>
        await CreateBackupCoreAsync(serial, destinationRootDirectory, remoteSourcePaths, encryptionPassword, baseBackupIdOrPath: null, progress, cancellationToken).ConfigureAwait(false);

    public async Task<Result<BackupRecord>> CreateIncrementalBackupAsync(
        string serial,
        string destinationRootDirectory,
        IReadOnlyList<string> remoteSourcePaths,
        string baseBackupIdOrPath,
        string? encryptionPassword = null,
        IProgress<BackupProgressInfo>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(baseBackupIdOrPath))
        {
            return Result<BackupRecord>.Failure(ErrorCode.ValidationFailed, "Baseline backup ID or directory path is required for incremental diff backup.");
        }

        return await CreateBackupCoreAsync(serial, destinationRootDirectory, remoteSourcePaths, encryptionPassword, baseBackupIdOrPath.Trim(), progress, cancellationToken).ConfigureAwait(false);
    }

    private async Task<Result<BackupRecord>> CreateBackupCoreAsync(
        string serial,
        string destinationRootDirectory,
        IReadOnlyList<string> remoteSourcePaths,
        string? encryptionPassword,
        string? baseBackupIdOrPath,
        IProgress<BackupProgressInfo>? progress,
        CancellationToken cancellationToken)
    {
        var validated = ValidateOnlineAdbDevice(serial);
        if (!validated.IsSuccess)
        {
            return Result<BackupRecord>.Failure(validated.Error);
        }

        if (!LocalDestinationGuard.TryValidateRootDirectory(destinationRootDirectory, out var validatedDestRoot, out var destRootErr))
        {
            return Result<BackupRecord>.Failure(ErrorCode.ValidationFailed, destRootErr ?? "Choose a valid local destination folder for the backup archive.");
        }

        if (!LocalDestinationGuard.TryEnsureNoReparsePointEscape(validatedDestRoot, validatedDestRoot, out var rootReparseErr))
        {
            return Result<BackupRecord>.Failure(ErrorCode.ValidationFailed, rootReparseErr ?? "Backup destination root failed reparse-point safety check.");
        }

        var normalizedSources = new List<RemotePath>();
        foreach (var raw in remoteSourcePaths ?? [])
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            if (!RemotePath.TryCreate(raw.Trim(), out var rp) || !IsAllowedSharedStoragePath(rp.Value.Value))
            {
                return Result<BackupRecord>.Failure(
                    ErrorCode.ValidationFailed,
                    $"Source path '{raw}' is outside accessible shared storage (/sdcard or /storage).");
            }

            if (!normalizedSources.Any(s => string.Equals(s.Value, rp.Value.Value, StringComparison.Ordinal)))
            {
                normalizedSources.Add(rp.Value);
            }
        }

        if (normalizedSources.Count == 0)
        {
            return Result<BackupRecord>.Failure(ErrorCode.ValidationFailed, "Select at least one shared-storage folder to back up.");
        }

        var (device, validatedSerial) = validated.Value;

        string? resolvedBaselineRoot = null;
        BackupManifest? baselineManifest = null;
        Dictionary<string, BackupFileEntry>? baselineLookup = null;
        if (!string.IsNullOrWhiteSpace(baseBackupIdOrPath))
        {
            var baseRec = await backupRepository.GetByIdAsync(baseBackupIdOrPath, cancellationToken).ConfigureAwait(false);
            resolvedBaselineRoot = baseRec?.BackupPath ?? baseBackupIdOrPath;
            var baseManifestRes = await LoadManifestFromDiskAsync(resolvedBaselineRoot, cancellationToken).ConfigureAwait(false);
            if (!baseManifestRes.IsSuccess)
            {
                return Result<BackupRecord>.Failure(baseManifestRes.Error);
            }

            if (baseManifestRes.Value.IsEncrypted)
            {
                return Result<BackupRecord>.Failure(
                    ErrorCode.ValidationFailed,
                    "Incremental diff deduplication requires an unencrypted verified baseline archive.");
            }

            baselineManifest = baseManifestRes.Value;
            baselineLookup = baselineManifest.Files.ToDictionary(
                f => f.RelativePath.Replace('\\', '/'),
                StringComparer.OrdinalIgnoreCase);
        }

        var def = new OperationDefinition<BackupRecord>
        {
            Name = baselineManifest is null
                ? $"Backup {normalizedSources.Count} folder(s) from {device.DisplayName}"
                : $"Incremental diff backup {normalizedSources.Count} folder(s) from {device.DisplayName}",
            Category = OperationCategory.Backup,
            Risk = RiskLevel.Low,
            DeviceSerial = validatedSerial.Value,
            LockMode = DeviceLockMode.Shared,
            ExecuteAsync = async ctx =>
            {
                var ct = ctx.CancellationToken;
                var now = timeProvider.GetUtcNow();
                var backupId = Guid.NewGuid().ToString("N");
                var safeModel = SanitizeFolderToken(device.Info?.Model ?? device.DisplayName);
                var prefix = baselineManifest is null ? "DroidForge_Backup" : "DroidForge_IncBackup";
                var baseFolderName = $"{prefix}_{safeModel}_{now:yyyyMMdd_HHmmss}";
                var backupRoot = ReserveUniqueBackupFolder(validatedDestRoot, baseFolderName);
                var filesRoot = Path.Combine(backupRoot, FilesDirectoryName);
                var incompletePath = Path.Combine(backupRoot, IncompleteMarkerName);

                Directory.CreateDirectory(filesRoot);
                await File.WriteAllTextAsync(
                    incompletePath,
                    $"BackupId={backupId}\nStartedAt={now:O}\nSerial={validatedSerial.Value}\n",
                    ct).ConfigureAwait(false);

                try
                {
                    ctx.ReportProgress(0.05, "Scanning selected shared-storage folders...");
                    progress?.Report(new BackupProgressInfo("Scanning", 0, 0, 0, 0, "Enumerating remote files..."));

                    var discovered = new List<(string RemotePath, string RelativePath, long Size, DateTimeOffset? Modified)>();
                    var scanErrors = new List<string>();
                    foreach (var source in normalizedSources)
                    {
                        ct.ThrowIfCancellationRequested();
                        await CollectRemoteFilesRecursiveAsync(validatedSerial, source, discovered, scanErrors, ct).ConfigureAwait(false);
                    }

                    if (scanErrors.Count > 0)
                    {
                        if (discovered.Count == 0)
                        {
                            TryDeleteDirectoryQuietly(backupRoot);
                        }

                        return Result<BackupRecord>.Failure(
                            ErrorCode.CommandFailed,
                            $"Backup scan failed on {scanErrors.Count} folder(s): {scanErrors[0]}");
                    }

                    if (discovered.Count == 0)
                    {
                        TryDeleteDirectoryQuietly(backupRoot);
                        return Result<BackupRecord>.Failure(ErrorCode.ValidationFailed, "No readable files were found in the selected folders.");
                    }

                    // Disambiguate any POSIX case-colliding relative paths on case-insensitive hosts (Windows/macOS)
                    // while preserving exact original POSIX RemotePath for faithful restore.
                    var seenRel = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (var idx = 0; idx < discovered.Count; idx++)
                    {
                        var cur = discovered[idx];
                        if (!seenRel.Add(cur.RelativePath))
                        {
                            var uniqueRel = DisambiguateCaseCollidingRelativePath(cur.RelativePath, seenRel);
                            discovered[idx] = (cur.RemotePath, uniqueRel, cur.Size, cur.Modified);
                        }
                    }

                    var totalBytes = discovered.Sum(d => Math.Max(0, d.Size));
                    var entries = new List<BackupFileEntry>(discovered.Count);
                    var encryptArchive = !string.IsNullOrEmpty(encryptionPassword);
                    var encryptedDigests = encryptArchive
                        ? new Dictionary<string, EncryptedBackupFileDigest>(StringComparer.OrdinalIgnoreCase)
                        : null;
                    long processedBytes = 0;
                    var deduplicatedFiles = 0;
                    long deduplicatedBytes = 0;
                    var baselineFilesRoot = resolvedBaselineRoot is not null ? Path.Combine(resolvedBaselineRoot, FilesDirectoryName) : null;

                    var companionSession = await TryOpenVerifiedStorageCompanionAsync(validatedSerial.Value, ct)
                        .ConfigureAwait(false);
                    try
                    {
                        for (var i = 0; i < discovered.Count; i++)
                        {
                            ct.ThrowIfCancellationRequested();
                            var item = discovered[i];
                            var relSegments = item.RelativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
                            if (!LocalDestinationGuard.TryResolveContainedPath(filesRoot, relSegments, out var localDest, out var pathErr)
                                || !LocalDestinationGuard.TryEnsureNoReparsePointEscape(filesRoot, localDest, out pathErr))
                            {
                                return Result<BackupRecord>.Failure(ErrorCode.ValidationFailed, pathErr ?? $"Unsafe backup destination path '{item.RelativePath}'.");
                            }

                            var localDir = Path.GetDirectoryName(localDest);
                            if (!string.IsNullOrWhiteSpace(localDir))
                            {
                                Directory.CreateDirectory(localDir);
                            }

                            var tempPart = LocalDestinationGuard.BuildAtomicPartPath(localDest);
                            progress?.Report(new BackupProgressInfo("Backing up", i, discovered.Count, processedBytes, totalBytes, item.RelativePath, deduplicatedFiles));
                            ctx.ReportProgress(0.10 + (0.80 * i / Math.Max(1, discovered.Count)), $"Processing {item.RelativePath}");

                            if (!RemotePath.TryCreate(item.RemotePath, out var remoteFile))
                            {
                                continue;
                            }

                            string sha256Hex;
                            long actualSize;
                            var reusedFromBaseline = false;

                            if (baselineLookup is not null
                                && baselineFilesRoot is not null
                                && baselineLookup.TryGetValue(item.RelativePath.Replace('\\', '/'), out var prevEntry)
                                && prevEntry.SizeBytes == item.Size
                                && prevEntry.SizeBytes >= 0
                                && prevEntry.ModifiedAt is not null
                                && item.Modified is not null
                                && Math.Abs((prevEntry.ModifiedAt.Value - item.Modified.Value).TotalSeconds) <= 2.0
                                && TryResolveContainedArchivePath(baselineFilesRoot, prevEntry.RelativePath, out var baselineLocal)
                                && File.Exists(baselineLocal)
                                && !ContainsReparsePointInChain(baselineFilesRoot, baselineLocal))
                            {
                                await using var baseFs = new FileStream(baselineLocal, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
                                var baseSha = await ComputeSha256HexAsync(baseFs, ct).ConfigureAwait(false);
                                if (string.Equals(baseSha, prevEntry.Sha256, StringComparison.OrdinalIgnoreCase))
                                {
                                    baseFs.Position = 0;
                                    await using (var copyDst = new FileStream(tempPart, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                                    {
                                        await baseFs.CopyToAsync(copyDst, ct).ConfigureAwait(false);
                                        await copyDst.FlushAsync(ct).ConfigureAwait(false);
                                    }

                                    File.Move(tempPart, localDest, overwrite: true);
                                    actualSize = prevEntry.SizeBytes;
                                    sha256Hex = prevEntry.Sha256;
                                    reusedFromBaseline = true;
                                    deduplicatedFiles++;
                                    deduplicatedBytes += actualSize;
                                }
                                else
                                {
                                    sha256Hex = string.Empty;
                                    actualSize = 0;
                                }
                            }
                            else
                            {
                                sha256Hex = string.Empty;
                                actualSize = 0;
                            }

                            if (!reusedFromBaseline)
                            {
                                try
                                {
                                    await using (var fs = new FileStream(tempPart, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 65536, useAsync: true))
                                    {
                                        var pulledViaCompanion = false;
                                        if (companionSession is not null)
                                        {
                                            var streamRes = await companionSession.StreamBackupFileAsync(
                                                remoteFile.Value.Value,
                                                fs,
                                                bytesProgress: null,
                                                cancellationToken: ct).ConfigureAwait(false);
                                            if (streamRes.IsSuccess)
                                            {
                                                pulledViaCompanion = true;
                                            }
                                            else
                                            {
                                                logger.LogDebug(
                                                    "Companion DFCP backup stream unavailable for {Path} ({Reason}); falling back to ADB sync.",
                                                    remoteFile.Value.Value,
                                                    streamRes.Error.Message);
                                                fs.SetLength(0);
                                                fs.Position = 0;

                                                if (streamRes.Error.Code is ErrorCode.ConnectionRefused
                                                    or ErrorCode.DeviceOffline
                                                    or ErrorCode.MalformedOutput
                                                    or ErrorCode.Timeout)
                                                {
                                                    try { await companionSession.DisposeAsync().ConfigureAwait(false); } catch { }
                                                    companionSession = null;
                                                }
                                            }
                                        }

                                        if (!pulledViaCompanion)
                                        {
                                            var recv = await syncClient.ReceiveFileAsync(
                                                validatedSerial,
                                                remoteFile.Value,
                                                fs,
                                                expectedTotalBytes: item.Size > 0 ? item.Size : null,
                                                progress: null,
                                                ct).ConfigureAwait(false);

                                            if (!recv.IsSuccess)
                                            {
                                                return Result<BackupRecord>.Failure(recv.Error);
                                            }
                                        }

                                        await fs.FlushAsync(ct).ConfigureAwait(false);
                                        actualSize = fs.Length;
                                        fs.Position = 0;
                                        sha256Hex = await ComputeSha256HexAsync(fs, ct).ConfigureAwait(false);
                                    }

                                    File.Move(tempPart, localDest, overwrite: true);
                                }
                                finally
                                {
                                    if (File.Exists(tempPart))
                                    {
                                        try { File.Delete(tempPart); } catch { }
                                    }
                                }
                            }

                            if (encryptArchive && encryptedDigests is not null)
                            {
                                var encDest = localDest + BackupArchiveCrypto.EncryptedFileExtension;
                                var encTemp = LocalDestinationGuard.BuildAtomicPartPath(encDest);
                                try
                                {
                                    await BackupArchiveCrypto.EncryptFileAsync(localDest, encTemp, backupId, encryptionPassword!, ct)
                                        .ConfigureAwait(false);
                                    File.Move(encTemp, encDest, overwrite: true);
                                    var cipherFi = new FileInfo(encDest);
                                    await using var encRead = new FileStream(encDest, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
                                    var cipherSha = await ComputeSha256HexAsync(encRead, ct).ConfigureAwait(false);
                                    encryptedDigests[item.RelativePath] = new EncryptedBackupFileDigest(cipherFi.Length, cipherSha);
                                }
                                finally
                                {
                                    if (File.Exists(encTemp)) { try { File.Delete(encTemp); } catch { } }
                                    if (File.Exists(localDest)) { try { File.Delete(localDest); } catch { } }
                                }
                            }

                            processedBytes += actualSize;
                            entries.Add(new BackupFileEntry(item.RelativePath, item.RemotePath, actualSize, sha256Hex, item.Modified));
                        }
                    }
                    finally
                    {
                        if (companionSession is not null)
                        {
                            try { await companionSession.DisposeAsync().ConfigureAwait(false); } catch { }
                        }
                    }

                    ctx.ReportProgress(0.94, "Writing SHA-256 backup manifest...");
                    var manifestSha = ComputeCanonicalManifestHash(entries);
                    var manifest = new BackupManifest
                    {
                        FormatVersion = BackupManifest.CurrentFormatVersion,
                        BackupId = backupId,
                        DeviceSerial = validatedSerial.Value,
                        DeviceModel = device.Info?.Model ?? device.DisplayName,
                        AndroidVersion = device.Info?.AndroidVersion,
                        CreatedAt = now,
                        SourcePaths = normalizedSources.Select(s => s.Value).ToList(),
                        FileCount = entries.Count,
                        TotalBytes = processedBytes,
                        ManifestSha256 = manifestSha,
                        IsEncrypted = encryptArchive,
                        EncryptionScheme = encryptArchive ? BackupArchiveCrypto.SchemeIdentifier : null,
                        EncryptedDigests = encryptedDigests,
                        BaseBackupId = baselineManifest?.BackupId,
                        DeduplicatedFilesCount = deduplicatedFiles,
                        DeduplicatedBytes = deduplicatedBytes,
                        Files = entries,
                    };

                    var manifestPath = Path.Combine(backupRoot, ManifestFileName);
                    var manifestTemp = manifestPath + ".tmp";
                    var json = JsonSerializer.Serialize(manifest, ManifestJsonOptions);
                    await File.WriteAllTextAsync(manifestTemp, json, Encoding.UTF8, ct).ConfigureAwait(false);
                    File.Move(manifestTemp, manifestPath, overwrite: true);

                    if (File.Exists(incompletePath))
                    {
                        File.Delete(incompletePath);
                    }

                    var record = new BackupRecord(
                        Id: backupId,
                        DeviceSerial: validatedSerial.Value,
                        DeviceModel: device.Info?.Model ?? device.DisplayName,
                        AndroidVersion: device.Info?.AndroidVersion,
                        BackupPath: backupRoot,
                        FormatVersion: BackupManifest.CurrentFormatVersion,
                        FileCount: entries.Count,
                        TotalBytes: processedBytes,
                        ManifestSha256: manifestSha,
                        CreatedAt: now);

                    await backupRepository.UpsertAsync(record, entries, ct).ConfigureAwait(false);

                    progress?.Report(new BackupProgressInfo("Completed", entries.Count, entries.Count, processedBytes, processedBytes, "Manifest verified", deduplicatedFiles));
                    ctx.ReportProgress(1.0, deduplicatedFiles > 0
                        ? $"Backed up {entries.Count} file(s) ({deduplicatedFiles} unchanged reused from baseline)."
                        : $"Backed up {entries.Count} file(s).");
                    return Result<BackupRecord>.Success(record);
                }
                catch (OperationCanceledException)
                {
                    return Result<BackupRecord>.Failure(ErrorCode.Cancelled, "Backup cancelled. Incomplete archive marker preserved for safety.");
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Backup creation failed.");
                    return Result<BackupRecord>.Failure(ErrorCode.CommandFailed, $"Backup failed: {ex.Message}", ex.ToString());
                }
            },
        };

        var (_, outcome) = await operationEngine.RunAsync(def, cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    public Task<Result<BackupVerificationResult>> VerifyBackupAsync(
        string backupIdOrPath,
        IProgress<BackupProgressInfo>? progress = null,
        CancellationToken cancellationToken = default) =>
        VerifyBackupAsync(backupIdOrPath, decryptionPassword: null, progress, cancellationToken);

    public async Task<Result<BackupVerificationResult>> VerifyBackupAsync(
        string backupIdOrPath,
        string? decryptionPassword,
        IProgress<BackupProgressInfo>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(backupIdOrPath))
        {
            return Result<BackupVerificationResult>.Failure(ErrorCode.ValidationFailed, "Backup ID or folder path is required.");
        }

        string backupPath;
        string backupId;
        var existingRecord = await backupRepository.GetByIdAsync(backupIdOrPath, cancellationToken).ConfigureAwait(false);
        if (existingRecord is not null)
        {
            backupPath = existingRecord.BackupPath;
            backupId = existingRecord.Id;
        }
        else
        {
            backupPath = backupIdOrPath;
            backupId = Path.GetFileName(backupPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        }

        var def = new OperationDefinition<BackupVerificationResult>
        {
            Name = $"Verify backup integrity ({Path.GetFileName(backupPath)})",
            Category = OperationCategory.Backup,
            Risk = RiskLevel.None,
            LockMode = DeviceLockMode.None,
            ExecuteAsync = async ctx =>
            {
                var ct = ctx.CancellationToken;
                var issues = new List<string>();
                if (!Directory.Exists(backupPath))
                {
                    issues.Add($"Backup folder does not exist on disk: {backupPath}");
                    return Result<BackupVerificationResult>.Success(new BackupVerificationResult(
                        backupId, backupPath, false, false, false, false, 0, 0, 0, 0, issues));
                }

                var isIncomplete = File.Exists(Path.Combine(backupPath, IncompleteMarkerName));
                if (isIncomplete)
                {
                    issues.Add("Incomplete backup marker detected (.droidforge-incomplete). This archive was interrupted before completion.");
                }

                var manifestPath = Path.Combine(backupPath, ManifestFileName);
                if (!File.Exists(manifestPath))
                {
                    issues.Add("Missing manifest.json file.");
                    return Result<BackupVerificationResult>.Success(new BackupVerificationResult(
                        backupId, backupPath, false, isIncomplete, false, false, 0, 0, 0, 0, issues));
                }

                BackupManifest? manifest;
                try
                {
                    var raw = await File.ReadAllTextAsync(manifestPath, ct).ConfigureAwait(false);
                    manifest = JsonSerializer.Deserialize<BackupManifest>(raw, ManifestJsonOptions);
                }
                catch (Exception ex)
                {
                    issues.Add($"Failed to parse manifest.json: {ex.Message}");
                    return Result<BackupVerificationResult>.Success(new BackupVerificationResult(
                        backupId, backupPath, false, isIncomplete, true, false, 0, 0, 0, 0, issues));
                }

                if (manifest is null)
                {
                    issues.Add("manifest.json deserialized to null.");
                    return Result<BackupVerificationResult>.Success(new BackupVerificationResult(
                        backupId, backupPath, false, isIncomplete, true, false, 0, 0, 0, 0, issues));
                }

                var expectedManifestHash = ComputeCanonicalManifestHash(manifest.Files);
                var manifestHashMatches = string.Equals(expectedManifestHash, manifest.ManifestSha256, StringComparison.OrdinalIgnoreCase);
                if (!manifestHashMatches)
                {
                    issues.Add("Manifest root SHA-256 mismatch (manifest.json may have been modified).");
                }

                var filesRoot = Path.Combine(backupPath, FilesDirectoryName);
                var expectedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var missing = 0;
                var corrupted = 0;
                var checkedCount = 0;
                var ciphertextOnly = manifest.IsEncrypted && string.IsNullOrEmpty(decryptionPassword);
                var anyPlaintextVerified = false;

                for (var i = 0; i < manifest.Files.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var entry = manifest.Files[i];
                    var rawRel = entry.RelativePath.Replace('\\', '/').TrimStart('/');
                    var diskRel = manifest.IsEncrypted ? rawRel + BackupArchiveCrypto.EncryptedFileExtension : rawRel;
                    if (!expectedSet.Add(diskRel))
                    {
                        corrupted++;
                        issues.Add($"Duplicate or case-colliding path in manifest: {rawRel}");
                        continue;
                    }

                    progress?.Report(new BackupProgressInfo("Verifying", i, manifest.Files.Count, 0, manifest.TotalBytes, rawRel));
                    ctx.ReportProgress((double)i / Math.Max(1, manifest.Files.Count), $"Checking {rawRel}");

                    var lookupRel = manifest.IsEncrypted
                        ? entry.RelativePath + BackupArchiveCrypto.EncryptedFileExtension
                        : entry.RelativePath;
                    if (!TryResolveContainedArchivePath(filesRoot, lookupRel, out var localPath))
                    {
                        corrupted++;
                        issues.Add($"Blocked unsafe path traversal entry in manifest: {entry.RelativePath}");
                        continue;
                    }

                    if (!File.Exists(localPath))
                    {
                        missing++;
                        issues.Add($"Missing file: {diskRel}");
                        continue;
                    }

                    var fi = new FileInfo(localPath);
                    if (ContainsReparsePointInChain(filesRoot, localPath))
                    {
                        corrupted++;
                        issues.Add($"Refused symlink/reparse point inside backup archive: {diskRel}");
                        continue;
                    }

                    if (manifest.IsEncrypted)
                    {
                        if (manifest.EncryptedDigests is null
                            || !manifest.EncryptedDigests.TryGetValue(entry.RelativePath, out var encDigest))
                        {
                            corrupted++;
                            issues.Add($"Missing encrypted digest metadata for {rawRel}.");
                            continue;
                        }

                        if (fi.Length != encDigest.CipherSizeBytes)
                        {
                            corrupted++;
                            issues.Add($"Encrypted size mismatch for {diskRel}: expected {encDigest.CipherSizeBytes} B, found {fi.Length} B.");
                            continue;
                        }

                        await using var encFs = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
                        var actualCipherHash = await ComputeSha256HexAsync(encFs, ct).ConfigureAwait(false);
                        if (!string.Equals(actualCipherHash, encDigest.CipherSha256, StringComparison.OrdinalIgnoreCase))
                        {
                            corrupted++;
                            issues.Add($"Encrypted ciphertext SHA-256 mismatch for {diskRel}.");
                            continue;
                        }

                        if (!string.IsNullOrEmpty(decryptionPassword))
                        {
                            try
                            {
                                encFs.Position = 0;
                                using var plainCounter = new Sha256CountingStream();
                                await BackupArchiveCrypto.DecryptStreamAsync(encFs, plainCounter, manifest.BackupId, decryptionPassword, ct)
                                    .ConfigureAwait(false);
                                var decryptedHash = plainCounter.GetHexHash();
                                if (plainCounter.BytesWritten != entry.SizeBytes
                                    || !string.Equals(decryptedHash, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                                {
                                    corrupted++;
                                    issues.Add($"Decrypted plaintext verification mismatch for {rawRel}.");
                                    continue;
                                }

                                anyPlaintextVerified = true;
                            }
                            catch (System.Security.Cryptography.CryptographicException)
                            {
                                corrupted++;
                                issues.Add($"Wrong passphrase or GCM tag mismatch decrypting {rawRel}.");
                                if (!anyPlaintextVerified)
                                {
                                    issues.Add("Encrypted verification stopped early after initial passphrase/GCM failure.");
                                    break;
                                }

                                continue;
                            }
                            catch (InvalidDataException ex)
                            {
                                corrupted++;
                                issues.Add($"Invalid encrypted container for {rawRel}: {ex.Message}");
                                continue;
                            }
                        }

                        checkedCount++;
                    }
                    else
                    {
                        if (fi.Length != entry.SizeBytes)
                        {
                            corrupted++;
                            issues.Add($"Size mismatch for {rawRel}: expected {entry.SizeBytes} B, found {fi.Length} B.");
                            continue;
                        }

                        await using var fs = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
                        var actualHash = await ComputeSha256HexAsync(fs, ct).ConfigureAwait(false);
                        if (!string.Equals(actualHash, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                        {
                            corrupted++;
                            issues.Add($"SHA-256 checksum mismatch for {rawRel}.");
                        }
                        else
                        {
                            checkedCount++;
                        }
                    }
                }

                var unexpected = 0;
                if (Directory.Exists(filesRoot))
                {
                    foreach (var diskFile in Directory.EnumerateFiles(filesRoot, "*", SearchOption.AllDirectories))
                    {
                        ct.ThrowIfCancellationRequested();
                        var rel = Path.GetRelativePath(filesRoot, diskFile).Replace('\\', '/');
                        if (!expectedSet.Contains(rel))
                        {
                            unexpected++;
                            issues.Add($"Unexpected extra file not in manifest: {rel}");
                        }
                    }
                }

                var isValid = !isIncomplete && manifestHashMatches && missing == 0 && corrupted == 0 && unexpected == 0;
                progress?.Report(new BackupProgressInfo("Verified", manifest.Files.Count, manifest.Files.Count, manifest.TotalBytes, manifest.TotalBytes, isValid ? "All files verified" : "Issues detected"));
                ctx.ReportProgress(1.0, isValid ? $"Verified {checkedCount} file(s) with zero errors." : $"Verification found {issues.Count} issue(s).");

                return Result<BackupVerificationResult>.Success(new BackupVerificationResult(
                    BackupId: manifest.BackupId,
                    BackupPath: backupPath,
                    IsValid: isValid,
                    IsIncomplete: isIncomplete,
                    ManifestExists: true,
                    ManifestHashMatches: manifestHashMatches,
                    CheckedFileCount: checkedCount,
                    MissingFiles: missing,
                    CorruptedFiles: corrupted,
                    UnexpectedFiles: unexpected,
                    Issues: issues,
                    CiphertextVerifiedOnly: ciphertextOnly && isValid));
            },
        };

        var (_, outcome) = await operationEngine.RunAsync(def, cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    public async Task<Result<BackupRestorePreview>> PreviewRestoreAsync(
        string serial,
        string backupId,
        CancellationToken cancellationToken = default)
    {
        var validated = ValidateOnlineAdbDevice(serial);
        if (!validated.IsSuccess)
        {
            return Result<BackupRestorePreview>.Failure(validated.Error);
        }

        var record = await backupRepository.GetByIdAsync(backupId, cancellationToken).ConfigureAwait(false);
        if (record is null)
        {
            return Result<BackupRestorePreview>.Failure(ErrorCode.ValidationFailed, "Backup archive record not found.");
        }

        var manifestRes = await LoadManifestFromDiskAsync(record.BackupPath, cancellationToken).ConfigureAwait(false);
        if (!manifestRes.IsSuccess)
        {
            return Result<BackupRestorePreview>.Failure(manifestRes.Error);
        }

        var (_, validatedSerial) = validated.Value;
        var items = new List<BackupRestorePreviewItem>(manifestRes.Value.Files.Count);
        var existingCount = 0;
        var newCount = 0;

        foreach (var entry in manifestRes.Value.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remoteDest = ResolveRemoteDestination(entry);
            var exists = false;
            long? existingSize = null;

            if (RemotePath.TryCreate(remoteDest, out var rp))
            {
                var stat = await syncClient.StatAsync(validatedSerial, rp.Value, followSymlinks: true, cancellationToken).ConfigureAwait(false);
                if (stat.IsSuccess && stat.Value.Exists)
                {
                    exists = true;
                    existingSize = stat.Value.Size;
                }
            }

            if (exists) existingCount++;
            else newCount++;

            items.Add(new BackupRestorePreviewItem(
                RelativePath: entry.RelativePath,
                RemoteDestinationPath: remoteDest,
                SizeBytes: entry.SizeBytes,
                ExpectedSha256: entry.Sha256,
                AlreadyExistsOnDevice: exists,
                ExistingRemoteSize: existingSize));
        }

        return Result<BackupRestorePreview>.Success(new BackupRestorePreview(
            BackupId: record.Id,
            TargetDeviceSerial: validatedSerial.Value,
            Items: items,
            ExistingCount: existingCount,
            NewCount: newCount,
            TotalBytes: items.Sum(i => Math.Max(0, i.SizeBytes))));
    }

    public Task<Result<BackupRestoreSummary>> RestoreBackupAsync(
        string serial,
        string backupId,
        IReadOnlyList<string> selectedRelativePaths,
        BackupRestoreConflictMode conflictMode,
        IProgress<BackupProgressInfo>? progress = null,
        CancellationToken cancellationToken = default) =>
        RestoreBackupAsync(serial, backupId, selectedRelativePaths, conflictMode, decryptionPassword: null, progress, cancellationToken);

    public async Task<Result<BackupRestoreSummary>> RestoreBackupAsync(
        string serial,
        string backupId,
        IReadOnlyList<string> selectedRelativePaths,
        BackupRestoreConflictMode conflictMode,
        string? decryptionPassword,
        IProgress<BackupProgressInfo>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var validated = ValidateOnlineAdbDevice(serial);
        if (!validated.IsSuccess)
        {
            return Result<BackupRestoreSummary>.Failure(validated.Error);
        }

        if (selectedRelativePaths is null || selectedRelativePaths.Count == 0)
        {
            return Result<BackupRestoreSummary>.Failure(ErrorCode.ValidationFailed, "Select at least one file to restore.");
        }

        var record = await backupRepository.GetByIdAsync(backupId, cancellationToken).ConfigureAwait(false);
        if (record is null)
        {
            return Result<BackupRestoreSummary>.Failure(ErrorCode.ValidationFailed, "Backup archive record not found.");
        }

        var manifestRes = await LoadManifestFromDiskAsync(record.BackupPath, cancellationToken).ConfigureAwait(false);
        if (!manifestRes.IsSuccess)
        {
            return Result<BackupRestoreSummary>.Failure(manifestRes.Error);
        }

        if (manifestRes.Value.IsEncrypted && string.IsNullOrEmpty(decryptionPassword))
        {
            return Result<BackupRestoreSummary>.Failure(
                ErrorCode.ValidationFailed,
                "This backup archive is encrypted with AES-256-GCM. Enter the archive passphrase before restoring.");
        }

        var selectedSet = new HashSet<string>(selectedRelativePaths, StringComparer.OrdinalIgnoreCase);
        var toRestore = manifestRes.Value.Files
            .Where(f => selectedSet.Contains(f.RelativePath))
            .ToList();

        if (toRestore.Count == 0)
        {
            return Result<BackupRestoreSummary>.Failure(ErrorCode.ValidationFailed, "None of the selected paths were found in the backup manifest.");
        }

        var (device, validatedSerial) = validated.Value;
        var overwrite = conflictMode == BackupRestoreConflictMode.OverwriteExisting;
        var def = new OperationDefinition<BackupRestoreSummary>
        {
            Name = $"Restore {toRestore.Count} file(s) to {device.DisplayName}",
            Category = OperationCategory.Backup,
            Risk = overwrite ? RiskLevel.High : RiskLevel.Medium,
            DeviceSerial = validatedSerial.Value,
            LockMode = DeviceLockMode.Exclusive,
            Confirmation = new ConfirmationRequest
            {
                Title = "Confirm Selective Restore",
                Message = $"Restore {toRestore.Count} file(s) from backup archive to {device.DisplayName}?",
                Risk = overwrite ? RiskLevel.High : RiskLevel.Medium,
                DataLossPossible = overwrite,
                ConfirmButtonText = overwrite ? "Restore & Overwrite" : "Restore (Skip Existing)",
                DeviceSerial = validatedSerial.Value,
                DeviceName = device.DisplayName,
                Details =
                [
                    $"Archive: {Path.GetFileName(record.BackupPath)}",
                    $"Conflict Policy: {(overwrite ? "Overwrite existing files on device" : "Skip files that already exist on device")}",
                    "Every source file's SHA-256 checksum is verified locally before pushing to the device.",
                ],
            },
            ExecuteAsync = async ctx =>
            {
                var ct = ctx.CancellationToken;
                // Re-verify canonical manifest root hash & collision rules immediately after user confirmation
                var liveManifestRes = await LoadManifestFromDiskAsync(record.BackupPath, ct).ConfigureAwait(false);
                if (!liveManifestRes.IsSuccess)
                {
                    return Result<BackupRestoreSummary>.Failure(liveManifestRes.Error);
                }

                var filesRoot = Path.Combine(record.BackupPath, FilesDirectoryName);
                var createdDirs = new HashSet<string>(StringComparer.Ordinal);
                var warnings = new List<string>();
                var restored = 0;
                var hashVerified = 0;
                var sizeOnlyVerified = 0;
                var skipped = 0;
                var failed = 0;
                var anyPlaintextDecrypted = false;
                long restoredBytes = 0;
                var totalBytes = toRestore.Sum(t => Math.Max(0, t.SizeBytes));

                for (var i = 0; i < toRestore.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var entry = toRestore[i];
                    var remoteDestStr = ResolveRemoteDestination(entry);
                    progress?.Report(new BackupProgressInfo("Restoring", i, toRestore.Count, restoredBytes, totalBytes, entry.RelativePath));
                    ctx.ReportProgress((double)i / Math.Max(1, toRestore.Count), $"Restoring {entry.RelativePath}");

                    if (!RemotePath.TryCreate(remoteDestStr, out var remoteDest) || !IsAllowedSharedStoragePath(remoteDest.Value.Value))
                    {
                        failed++;
                        warnings.Add($"Blocked unsafe restore destination: {remoteDestStr}");
                        continue;
                    }

                    var isEncryptedArchive = liveManifestRes.Value.IsEncrypted;
                    var lookupRel = isEncryptedArchive
                        ? entry.RelativePath + BackupArchiveCrypto.EncryptedFileExtension
                        : entry.RelativePath;
                    if (!TryResolveContainedArchivePath(filesRoot, lookupRel, out var localSource))
                    {
                        failed++;
                        warnings.Add($"Blocked path traversal entry in backup manifest: {entry.RelativePath}");
                        continue;
                    }

                    if (!File.Exists(localSource))
                    {
                        failed++;
                        warnings.Add($"Missing local archive file: {lookupRel}");
                        continue;
                    }

                    if (ContainsReparsePointInChain(filesRoot, localSource))
                    {
                        failed++;
                        warnings.Add($"Blocked symlink/reparse point inside backup archive: {entry.RelativePath}");
                        continue;
                    }

                    string? decryptedTempPath = null;
                    try
                    {
                        string payloadSourcePath = localSource;
                        if (isEncryptedArchive)
                        {
                            decryptedTempPath = Path.Combine(Path.GetTempPath(), $"df-restore-{Guid.NewGuid():N}.tmp");
                            try
                            {
                                await BackupArchiveCrypto.DecryptFileAsync(localSource, decryptedTempPath, liveManifestRes.Value.BackupId, decryptionPassword!, ct)
                                    .ConfigureAwait(false);
                                anyPlaintextDecrypted = true;
                                payloadSourcePath = decryptedTempPath;
                            }
                            catch (System.Security.Cryptography.CryptographicException ex) when (!anyPlaintextDecrypted)
                            {
                                return Result<BackupRestoreSummary>.Failure(
                                    ErrorCode.ValidationFailed,
                                    $"Incorrect backup passphrase or corrupted encrypted payload for '{entry.RelativePath}' ({ex.Message}). Restore aborted before modifying the device.");
                            }
                            catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or InvalidDataException)
                            {
                                failed++;
                                warnings.Add($"Failed to decrypt {entry.RelativePath}: {ex.Message}");
                                continue;
                            }
                        }

                        // Single-open verification + send (FileShare.Read denies concurrent modifications on Windows)
                        await using var sourceStream = new FileStream(payloadSourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
                        if (!isEncryptedArchive && ContainsReparsePointInChain(filesRoot, localSource))
                        {
                            failed++;
                            warnings.Add($"Blocked symlink/reparse point detected on open: {entry.RelativePath}");
                            continue;
                        }

                        if (sourceStream.Length != entry.SizeBytes)
                        {
                            failed++;
                            warnings.Add($"Skipped backup file with size mismatch before touching device: {entry.RelativePath} (expected {entry.SizeBytes} B, found {sourceStream.Length} B).");
                            continue;
                        }

                        var actualHash = await ComputeSha256HexAsync(sourceStream, ct).ConfigureAwait(false);
                        if (!string.Equals(actualHash, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                        {
                            failed++;
                            warnings.Add($"Skipped corrupted backup file (SHA-256 mismatch): {entry.RelativePath}");
                            continue;
                        }

                        if (!overwrite)
                        {
                            var stat = await syncClient.StatAsync(validatedSerial, remoteDest.Value, followSymlinks: true, ct).ConfigureAwait(false);
                            if (stat.IsSuccess && stat.Value.Exists)
                            {
                                skipped++;
                                continue;
                            }
                        }

                        var parentDir = GetRemoteParent(remoteDest.Value.Value);
                        if (!string.IsNullOrWhiteSpace(parentDir) && createdDirs.Add(parentDir) && RemotePath.TryCreate(parentDir, out var parentRp))
                        {
                            await mutationClient.CreateDirectoryAsync(validatedSerial, parentRp.Value, ct).ConfigureAwait(false);
                        }

                        sourceStream.Position = 0;
                        var sendRes = await syncClient.SendFileAsync(
                            validatedSerial,
                            sourceStream,
                            sourceStream.Length,
                            remoteDest.Value,
                            modifiedAt: entry.ModifiedAt,
                            progress: null,
                            cancellationToken: ct).ConfigureAwait(false);

                        if (sendRes.IsSuccess)
                        {
                            // Post-restore independent size + streaming SHA-256 readback verification (up to 32 MiB) to detect truncation or same-size corruption
                            var postStat = await syncClient.StatAsync(validatedSerial, remoteDest.Value, followSymlinks: true, ct).ConfigureAwait(false);
                            if (!postStat.IsSuccess || !postStat.Value.Exists || postStat.Value.Size != entry.SizeBytes)
                            {
                                failed++;
                                warnings.Add($"Post-restore size verification failed for {entry.RelativePath} (partial/incomplete remote write possible): expected {entry.SizeBytes} B, device reports {(postStat.IsSuccess && postStat.Value.Exists ? postStat.Value.Size.ToString() : "missing")}.");
                                continue;
                            }

                            if (entry.SizeBytes <= MaxRemoteHashReadbackBytes)
                            {
                                using var hashSink = new Sha256CountingStream();
                                var readback = await syncClient.ReceiveFileAsync(validatedSerial, remoteDest.Value, hashSink, entry.SizeBytes, null, ct).ConfigureAwait(false);
                                if (!readback.IsSuccess || hashSink.BytesWritten != entry.SizeBytes || !string.Equals(hashSink.GetHexHash(), entry.Sha256, StringComparison.OrdinalIgnoreCase))
                                {
                                    failed++;
                                    warnings.Add($"Post-restore remote SHA-256 readback mismatch for {entry.RelativePath} (possible same-size corruption on device).");
                                    continue;
                                }

                                hashVerified++;
                            }
                            else
                            {
                                sizeOnlyVerified++;
                                warnings.Add($"Size-only verified (> 32 MiB readback threshold, no remote SHA-256 readback performed): {entry.RelativePath}");
                            }

                            restored++;
                            restoredBytes += sendRes.Value;
                        }
                        else
                        {
                            failed++;
                            warnings.Add($"Failed to push {entry.RelativePath} (partial remote write possible if interrupted): {sendRes.Error.Message}");
                        }
                    }
                    finally
                    {
                        if (!string.IsNullOrEmpty(decryptedTempPath) && File.Exists(decryptedTempPath))
                        {
                            try { File.Delete(decryptedTempPath); } catch { }
                        }
                    }
                }

                progress?.Report(new BackupProgressInfo("Restored", toRestore.Count, toRestore.Count, restoredBytes, totalBytes, $"{restored} restored, {skipped} skipped"));
                ctx.ReportProgress(1.0, $"Restored {restored} ({hashVerified} SHA-256 readback, {sizeOnlyVerified} size-only), skipped {skipped}, failed {failed}.");

                return Result<BackupRestoreSummary>.Success(new BackupRestoreSummary(
                    BackupId: record.Id,
                    TargetDeviceSerial: validatedSerial.Value,
                    RestoredFiles: restored,
                    SkippedFiles: skipped,
                    FailedFiles: failed,
                    RestoredBytes: restoredBytes,
                    Warnings: warnings,
                    HashVerifiedFiles: hashVerified,
                    SizeOnlyVerifiedFiles: sizeOnlyVerified));
            },
        };

        var (_, outcome) = await operationEngine.RunAsync(def, cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    public async Task<Result<BackupRecord>> ImportExistingBackupAsync(
        string backupFolderPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(backupFolderPath) || !Directory.Exists(backupFolderPath))
        {
            return Result<BackupRecord>.Failure(ErrorCode.ValidationFailed, "Selected backup folder does not exist.");
        }

        var manifestRes = await LoadManifestFromDiskAsync(backupFolderPath, cancellationToken).ConfigureAwait(false);
        if (!manifestRes.IsSuccess)
        {
            return Result<BackupRecord>.Failure(manifestRes.Error);
        }

        var m = manifestRes.Value;
        var record = new BackupRecord(
            Id: m.BackupId,
            DeviceSerial: m.DeviceSerial,
            DeviceModel: m.DeviceModel,
            AndroidVersion: m.AndroidVersion,
            BackupPath: backupFolderPath,
            FormatVersion: m.FormatVersion,
            FileCount: m.Files.Count,
            TotalBytes: m.TotalBytes,
            ManifestSha256: m.ManifestSha256,
            CreatedAt: m.CreatedAt);

        await backupRepository.UpsertAsync(record, m.Files, cancellationToken).ConfigureAwait(false);
        return Result<BackupRecord>.Success(record);
    }

    public async Task<Result> DeleteBackupAsync(
        string backupId,
        bool deleteFilesOnDisk,
        CancellationToken cancellationToken = default)
    {
        var record = await backupRepository.GetByIdAsync(backupId, cancellationToken).ConfigureAwait(false);
        if (record is null)
        {
            return Result.Failure(ErrorCode.ValidationFailed, "Backup archive record not found.");
        }

        if (!deleteFilesOnDisk)
        {
            await backupRepository.DeleteAsync(backupId, cancellationToken).ConfigureAwait(false);
            return Result.Success();
        }

        var def = new OperationDefinition
        {
            Name = $"Delete backup archive ({Path.GetFileName(record.BackupPath)})",
            Category = OperationCategory.Backup,
            Risk = RiskLevel.High,
            LockMode = DeviceLockMode.None,
            Confirmation = new ConfirmationRequest
            {
                Title = "Delete Backup Archive From Disk",
                Message = $"Permanently delete backup folder '{Path.GetFileName(record.BackupPath)}' ({record.FileCount} files)?",
                Risk = RiskLevel.High,
                DataLossPossible = true,
                ConfirmButtonText = "Delete Permanently",
                Details = [$"Local path: {record.BackupPath}"],
            },
            ExecuteAsync = async ctx =>
            {
                if (Directory.Exists(record.BackupPath))
                {
                    var hasMarker = File.Exists(Path.Combine(record.BackupPath, ManifestFileName))
                                    || File.Exists(Path.Combine(record.BackupPath, IncompleteMarkerName));
                    if (!hasMarker)
                    {
                        return Result.Failure(
                            ErrorCode.ValidationFailed,
                            "Refused to delete folder because it does not contain a DroidForge backup manifest or marker.");
                    }

                    Directory.Delete(record.BackupPath, recursive: true);
                }

                await backupRepository.DeleteAsync(backupId, ctx.CancellationToken).ConfigureAwait(false);
                return Result.Success();
            },
        };

        var (_, outcome) = await operationEngine.RunAsync(def, cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    private Result<(AndroidDevice Device, DeviceSerial Serial)> ValidateOnlineAdbDevice(string serial)
    {
        if (!DeviceSerial.TryCreate(serial, out var validatedSerial))
        {
            return Result<(AndroidDevice, DeviceSerial)>.Failure(ErrorCode.InvalidArgument, "Invalid device serial.");
        }

        var device = deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, serial, StringComparison.Ordinal));
        if (device is null || device.Engine != DeviceEngine.Adb || device.Status != DeviceStatus.Online || device.Mode != DeviceMode.System)
        {
            return Result<(AndroidDevice, DeviceSerial)>.Failure(
                ErrorCode.DeviceOffline,
                "Backup and Restore requires an online Android device in normal ADB System mode.");
        }

        return Result<(AndroidDevice, DeviceSerial)>.Success((device, validatedSerial.Value));
    }

    private async Task CollectRemoteFilesRecursiveAsync(
        DeviceSerial serial,
        RemotePath folder,
        List<(string RemotePath, string RelativePath, long Size, DateTimeOffset? Modified)> output,
        List<string> scanErrors,
        CancellationToken ct)
    {
        var listRes = await syncClient.ListDirectoryAsync(serial, folder, ct).ConfigureAwait(false);
        if (!listRes.IsSuccess)
        {
            scanErrors.Add($"{folder.Value}: {listRes.Error.Message}");
            return;
        }

        foreach (var entry in listRes.Value)
        {
            ct.ThrowIfCancellationRequested();
            if (entry.Name is "." or "..")
            {
                continue;
            }

            if (entry.IsSymlink)
            {
                continue;
            }

            if (entry.IsDirectory)
            {
                if (RemotePath.TryCreate(entry.FullPath, out var childDir))
                {
                    await CollectRemoteFilesRecursiveAsync(serial, childDir.Value, output, scanErrors, ct).ConfigureAwait(false);
                }
            }
            else if (entry.IsRegularFile)
            {
                var rel = ToBackupRelativePath(entry.FullPath);
                if (!string.IsNullOrWhiteSpace(rel))
                {
                    output.Add((entry.FullPath, rel, entry.Size, entry.ModifiedAt));
                }
            }
        }
    }

    private static string DisambiguateCaseCollidingRelativePath(string relativePath, HashSet<string> seenRelative)
    {
        var normalized = relativePath.Replace('\\', '/');
        var slash = normalized.LastIndexOf('/');
        var dirPrefix = slash >= 0 ? normalized[..(slash + 1)] : string.Empty;
        var fileName = slash >= 0 ? normalized[(slash + 1)..] : normalized;
        var dot = fileName.LastIndexOf('.');
        var stem = dot > 0 ? fileName[..dot] : fileName;
        var ext = dot > 0 ? fileName[dot..] : string.Empty;

        for (var i = 2; i <= 9999; i++)
        {
            var candidate = $"{dirPrefix}{stem} (case {i}){ext}";
            if (seenRelative.Add(candidate))
            {
                return candidate;
            }
        }

        var fallback = $"{dirPrefix}{stem} ({Guid.NewGuid():N}){ext}";
        seenRelative.Add(fallback);
        return fallback;
    }

    private static async Task<Result<BackupManifest>> LoadManifestFromDiskAsync(string backupPath, CancellationToken ct)
    {
        if (File.Exists(Path.Combine(backupPath, IncompleteMarkerName)))
        {
            return Result<BackupManifest>.Failure(
                ErrorCode.ValidationFailed,
                "This backup archive is marked incomplete (.droidforge-incomplete) and cannot be restored safely.");
        }

        var manifestPath = Path.Combine(backupPath, ManifestFileName);
        if (!File.Exists(manifestPath))
        {
            return Result<BackupManifest>.Failure(ErrorCode.ValidationFailed, "Backup manifest.json not found in archive folder.");
        }

        try
        {
            var raw = await File.ReadAllTextAsync(manifestPath, ct).ConfigureAwait(false);
            var manifest = JsonSerializer.Deserialize<BackupManifest>(raw, ManifestJsonOptions);
            if (manifest is null)
            {
                return Result<BackupManifest>.Failure(ErrorCode.ValidationFailed, "Backup manifest.json is empty or unreadable.");
            }

            var expectedHash = ComputeCanonicalManifestHash(manifest.Files);
            if (!string.Equals(expectedHash, manifest.ManifestSha256, StringComparison.OrdinalIgnoreCase))
            {
                return Result<BackupManifest>.Failure(
                    ErrorCode.ValidationFailed,
                    "Backup manifest integrity check failed (root SHA-256 mismatch). Run Verify Integrity to inspect issues.");
            }

            var filesRoot = Path.Combine(backupPath, FilesDirectoryName);
            var seenRelative = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenRemote = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in manifest.Files)
            {
                if (!TryResolveContainedArchivePath(filesRoot, entry.RelativePath, out _))
                {
                    return Result<BackupManifest>.Failure(
                        ErrorCode.ValidationFailed,
                        $"Backup manifest rejected due to unsafe relative path: '{entry.RelativePath}'.");
                }

                var normalizedRel = entry.RelativePath.Replace('\\', '/').TrimStart('/');
                if (!seenRelative.Add(normalizedRel))
                {
                    return Result<BackupManifest>.Failure(
                        ErrorCode.ValidationFailed,
                        $"Backup manifest rejected due to duplicate or case-colliding path: '{entry.RelativePath}'.");
                }

                var remoteDest = ResolveRemoteDestination(entry);
                if (!IsAllowedSharedStoragePath(remoteDest))
                {
                    return Result<BackupManifest>.Failure(
                        ErrorCode.ValidationFailed,
                        $"Backup manifest rejected due to unsafe remote path outside shared storage: '{remoteDest}'.");
                }

                if (!seenRemote.Add(remoteDest))
                {
                    return Result<BackupManifest>.Failure(
                        ErrorCode.ValidationFailed,
                        $"Backup manifest rejected due to duplicate or case-colliding remote destination: '{remoteDest}'.");
                }
            }

            return Result<BackupManifest>.Success(manifest);
        }
        catch (Exception ex)
        {
            return Result<BackupManifest>.Failure(ErrorCode.ValidationFailed, $"Failed to load backup manifest: {ex.Message}");
        }
    }

    public static bool ContainsReparsePointInChain(string filesRoot, string fullTargetPath) =>
        !LocalDestinationGuard.TryEnsureNoReparsePointEscape(filesRoot, fullTargetPath, out _);

    public static bool TryResolveContainedArchivePath(string filesRoot, string relativePath, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(relativePath) || relativePath.Contains('\0') || relativePath.Contains(':'))
        {
            return false;
        }

        var normalized = relativePath.Replace('\\', '/');
        if (normalized.StartsWith('/'))
        {
            return false;
        }

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(s => s is "." or ".."))
        {
            return false;
        }

        var rootFull = Path.GetFullPath(filesRoot);
        if (!rootFull.EndsWith(Path.DirectorySeparatorChar))
        {
            rootFull += Path.DirectorySeparatorChar;
        }

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var candidate = Path.GetFullPath(Path.Combine(rootFull, Path.Combine(segments)));
        if (!candidate.StartsWith(rootFull, comparison))
        {
            return false;
        }

        fullPath = candidate;
        return true;
    }

    public static string ComputeCanonicalManifestHash(IReadOnlyList<BackupFileEntry> files)
    {
        var sb = new StringBuilder();
        foreach (var f in files.OrderBy(x => x.RelativePath, StringComparer.Ordinal))
        {
            sb.Append(f.RelativePath).Append('|')
              .Append(f.SizeBytes).Append('|')
              .Append(f.Sha256.ToLowerInvariant()).Append('\n');
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    private static async Task<string> ComputeSha256HexAsync(Stream stream, CancellationToken ct)
    {
        var hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    private static bool IsAllowedSharedStoragePath(string remotePath)
    {
        if (remotePath.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        return remotePath.Equals("/sdcard", StringComparison.Ordinal)
               || remotePath.StartsWith("/sdcard/", StringComparison.Ordinal)
               || remotePath.Equals("/storage/emulated/0", StringComparison.Ordinal)
               || remotePath.StartsWith("/storage/emulated/0/", StringComparison.Ordinal)
               || remotePath.StartsWith("/storage/", StringComparison.Ordinal);
    }

    private static string ToBackupRelativePath(string fullRemotePath)
    {
        var trimmed = fullRemotePath.TrimStart('/');
        if (trimmed.StartsWith("storage/emulated/0/", StringComparison.Ordinal))
        {
            return "sdcard/" + trimmed["storage/emulated/0/".Length..];
        }

        return trimmed;
    }

    private static string ResolveRemoteDestination(BackupFileEntry entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.RemoteSourcePath) && entry.RemoteSourcePath.StartsWith('/'))
        {
            return entry.RemoteSourcePath;
        }

        return "/" + entry.RelativePath.TrimStart('/');
    }

    private static string? GetRemoteParent(string remotePath)
    {
        var idx = remotePath.LastIndexOf('/');
        return idx > 0 ? remotePath[..idx] : null;
    }

    private static string ReserveUniqueBackupFolder(string rootDir, string baseName)
    {
        Directory.CreateDirectory(rootDir);
        var candidate = Path.Combine(rootDir, baseName);
        if (!Directory.Exists(candidate))
        {
            return candidate;
        }

        var suffix = 2;
        while (Directory.Exists($"{candidate}_{suffix}"))
        {
            suffix++;
        }

        return $"{candidate}_{suffix}";
    }

    private static string SanitizeFolderToken(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (var c in raw)
        {
            sb.Append(char.IsLetterOrDigit(c) ? c : '_');
        }

        var result = sb.ToString().Trim('_');
        return string.IsNullOrWhiteSpace(result) ? "Device" : result[..Math.Min(28, result.Length)];
    }

    private async Task<ICompanionSession?> TryOpenVerifiedStorageCompanionAsync(
        string serial,
        CancellationToken cancellationToken)
    {
        if (companionSessionService is null)
        {
            return null;
        }

        var sessionRes = await companionSessionService.OpenVerifiedSessionAsync(serial, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (!sessionRes.IsSuccess)
        {
            logger.LogInformation("Companion backup acceleration skipped: {Reason}", sessionRes.Error.Message);
            return null;
        }

        var session = sessionRes.Value;
        var capRes = await session.GetCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
        if (!capRes.IsSuccess)
        {
            logger.LogWarning("Companion DFCP capabilities check failed for backup session: {Reason}", capRes.Error.Message);
            await session.DisposeAsync().ConfigureAwait(false);
            return null;
        }

        if (!capRes.Value.StorageGranted)
        {
            logger.LogInformation("Verified companion does not hold storage permission; using standard ADB sync.");
            await session.DisposeAsync().ConfigureAwait(false);
            return null;
        }

        var rootsRes = await session.GetBackupRootsAsync(cancellationToken).ConfigureAwait(false);
        if (rootsRes.IsSuccess)
        {
            logger.LogInformation(
                "Opened DFCP/1 backup companion session ({RootCount} root(s) reported).",
                rootsRes.Value.Count);
        }

        return session;
    }

    private static void TryDeleteDirectoryQuietly(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch
        {
        }
    }

    private sealed class Sha256CountingStream : Stream
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public long BytesWritten { get; private set; }
        public string GetHexHash() => Convert.ToHexStringLower(_hash.GetHashAndReset());
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => BytesWritten;
        public override long Position { get => BytesWritten; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count)
        {
            _hash.AppendData(buffer, offset, count);
            BytesWritten += count;
        }
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            _hash.AppendData(buffer);
            BytesWritten += buffer.Length;
        }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _hash.AppendData(buffer.Span);
            BytesWritten += buffer.Length;
            return ValueTask.CompletedTask;
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) _hash.Dispose();
            base.Dispose(disposing);
        }
    }
}
