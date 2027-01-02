namespace DroidForge.Core.Models;

public enum BackupPresetCategory
{
    Photos = 0,
    Videos,
    Documents,
    Downloads,
    Music,
    CustomFolder,
}

public enum BackupRestoreConflictMode
{
    SkipExisting = 0,
    OverwriteExisting = 1,
}

public sealed record BackupSourceTarget(
    string Id,
    string Label,
    string RemotePath,
    BackupPresetCategory Category,
    string Description);

public sealed record BackupFileEntry(
    string RelativePath,
    string RemoteSourcePath,
    long SizeBytes,
    string Sha256,
    DateTimeOffset? ModifiedAt = null);

public sealed record EncryptedBackupFileDigest(
    long CipherSizeBytes,
    string CipherSha256);

public sealed class BackupManifest
{
    public const int CurrentFormatVersion = 1;

    public int FormatVersion { get; init; } = CurrentFormatVersion;
    public required string BackupId { get; init; }
    public required string DeviceSerial { get; init; }
    public string? DeviceModel { get; init; }
    public string? AndroidVersion { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public IReadOnlyList<string> SourcePaths { get; init; } = [];
    public int FileCount { get; init; }
    public long TotalBytes { get; init; }
    public required string ManifestSha256 { get; init; }
    public bool IsEncrypted { get; init; }
    public string? EncryptionScheme { get; init; }
    public IReadOnlyDictionary<string, EncryptedBackupFileDigest>? EncryptedDigests { get; init; }
    public string? BaseBackupId { get; init; }
    public int DeduplicatedFilesCount { get; init; }
    public long DeduplicatedBytes { get; init; }
    public IReadOnlyList<BackupFileEntry> Files { get; init; } = [];
}

public sealed record BackupRecord(
    string Id,
    string DeviceSerial,
    string? DeviceModel,
    string? AndroidVersion,
    string BackupPath,
    int FormatVersion,
    int FileCount,
    long TotalBytes,
    string ManifestSha256,
    DateTimeOffset CreatedAt);

public sealed record BackupVerificationResult(
    string BackupId,
    string BackupPath,
    bool IsValid,
    bool IsIncomplete,
    bool ManifestExists,
    bool ManifestHashMatches,
    int CheckedFileCount,
    int MissingFiles,
    int CorruptedFiles,
    int UnexpectedFiles,
    IReadOnlyList<string> Issues,
    bool CiphertextVerifiedOnly = false);

public sealed record BackupRestorePreviewItem(
    string RelativePath,
    string RemoteDestinationPath,
    long SizeBytes,
    string ExpectedSha256,
    bool AlreadyExistsOnDevice,
    long? ExistingRemoteSize);

public sealed record BackupRestorePreview(
    string BackupId,
    string TargetDeviceSerial,
    IReadOnlyList<BackupRestorePreviewItem> Items,
    int ExistingCount,
    int NewCount,
    long TotalBytes);

public sealed record BackupRestoreSummary(
    string BackupId,
    string TargetDeviceSerial,
    int RestoredFiles,
    int SkippedFiles,
    int FailedFiles,
    long RestoredBytes,
    IReadOnlyList<string> Warnings,
    int HashVerifiedFiles = 0,
    int SizeOnlyVerifiedFiles = 0);

public sealed record BackupProgressInfo(
    string Phase,
    int ProcessedFiles,
    int TotalFiles,
    long ProcessedBytes,
    long TotalBytes,
    string CurrentItem,
    int DeduplicatedFiles = 0)
{
    public double Percent => TotalFiles > 0
        ? Math.Clamp(ProcessedFiles * 100.0 / TotalFiles, 0.0, 100.0)
        : 0.0;
}
