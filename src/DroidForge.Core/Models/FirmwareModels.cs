namespace DroidForge.Core.Models;

public enum FirmwareCheckStatus
{
    Pass = 0,
    Warning,
    Block,
    Unavailable,
}

public enum FirmwareArchiveKind
{
    Unknown = 0,
    FastbootUpdateZip,
    OtaPayloadZip,
    SinglePartitionImage,
    SamsungOdinTar,
    SamsungOdinTarMd5,
    SamsungPit,
    OtaPayloadBin,
}

public sealed record FirmwarePackageRecord(
    string Id,
    string Manufacturer,
    string Model,
    string? HardwareVariant,
    string? Region,
    string BuildNumber,
    string ArchivePath,
    long SizeBytes,
    string Sha256,
    DateTimeOffset ImportedAt);

public sealed record FirmwareHistoryEntry(
    string Id,
    string PackageId,
    string DeviceSerial,
    string Action,
    string Outcome,
    DateTimeOffset RecordedAt);

public sealed record FirmwarePartitionEntry(
    string EntryName,
    string PartitionName,
    long UncompressedBytes,
    bool IsAllowlistedPartition);

public sealed record FirmwareArchiveInspection(
    string ArchivePath,
    FirmwareArchiveKind Kind,
    long SizeBytes,
    string ComputedSha256,
    string? DetectedBoard,
    string? DetectedBuild,
    string? DetectedSecurityPatch,
    string? RequiredBootloaderVersion,
    bool HasAndroidInfo,
    bool HasPayloadBin,
    IReadOnlyList<FirmwarePartitionEntry> Partitions,
    IReadOnlyList<string> Notes,
    bool HasUnsafeArchiveEntries = false);

public sealed record FirmwareCompatibilityCheck(
    int Index,
    string Name,
    FirmwareCheckStatus Status,
    string Detail);

public sealed record FirmwareCompatibilityReport(
    string PackageId,
    string DeviceSerial,
    bool CanFlash,
    int PassCount,
    int WarningCount,
    int BlockCount,
    IReadOnlyList<FirmwareCompatibilityCheck> Checks,
    DateTimeOffset EvaluatedAt);

public sealed record FirmwareImportRequest(
    string ArchivePath,
    string Manufacturer,
    string Model,
    string? HardwareVariant,
    string? Region,
    string BuildNumber,
    string? ExpectedSha256 = null);

public enum PayloadInstallOpType
{
    Replace = 0,
    ReplaceBz = 1,
    Move = 2,
    Bsdiff = 3,
    SourceCopy = 4,
    SourceBsdiff = 5,
    Zero = 6,
    Discard = 7,
    ReplaceXz = 8,
    Puffdiff = 9,
    BrotliBsdiff = 10,
    Lz4DiffBsdiff = 11,
    Lz4DiffPuffdiff = 12,
    Zstd = 14,
}

public sealed record PayloadExtent(
    ulong StartBlock,
    ulong NumBlocks);

public sealed record PayloadInstallOperation(
    int RawType,
    ulong DataOffset,
    ulong DataLength,
    IReadOnlyList<PayloadExtent> DstExtents,
    byte[]? DataSha256Hash,
    IReadOnlyList<PayloadExtent>? SrcExtents = null,
    byte[]? SrcSha256Hash = null);

public sealed record PayloadPartitionManifest(
    string PartitionName,
    ulong NewSizeBytes,
    byte[]? NewSha256Hash,
    IReadOnlyList<PayloadInstallOperation> Operations);

public sealed record PayloadManifest(
    ulong FormatVersion,
    uint BlockSize,
    uint MinorVersion,
    long? MaxTimestamp,
    bool? SnapshotEnabled,
    long DataBlobStartOffset,
    IReadOnlyList<PayloadPartitionManifest> Partitions);

public sealed record PayloadExtractionResult(
    string SourcePath,
    IReadOnlyDictionary<string, string> ExtractedImagePaths,
    IReadOnlyList<string> VerifiedPartitions);
