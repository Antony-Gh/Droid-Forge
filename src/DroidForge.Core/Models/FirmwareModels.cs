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
