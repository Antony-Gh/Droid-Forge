using DroidForge.Core.ValueObjects;

namespace DroidForge.Core.Models;

/// <summary>Detected root framework/manager on an Android device.</summary>
public enum RootProvider
{
    None = 0,
    Magisk,
    KernelSU,
    APatch,
    Generic,
}

/// <summary>Allowlisted raw partition targets supported for root read-only extraction.</summary>
public enum RootPartitionTarget
{
    Boot = 0,
    BootA,
    BootB,
    InitBoot,
    InitBootA,
    InitBootB,
    VendorBoot,
    Recovery,
}

/// <summary>
/// Root environment capability snapshot. Non-intrusive checks populate binary/manager presence
/// without prompting `su`; <see cref="IsRootGranted"/> becomes true only after an explicit user-triggered `su -c id` check.
/// </summary>
public sealed record RootCapabilities(
    string DeviceSerial,
    bool IsSuBinaryPresent,
    bool IsRootGranted,
    RootProvider Provider,
    string? SuBinaryPath,
    string? ManagerVersion,
    string? SelinuxMode,
    string? UidSummary,
    DateTimeOffset CheckedAt,
    string? Notes = null)
{
    public static RootCapabilities Empty(string serial, DateTimeOffset checkedAt, string? notes = null) =>
        new(serial, false, false, RootProvider.None, null, null, null, null, checkedAt, notes);

    public string ProviderBadge => Provider switch
    {
        RootProvider.Magisk => "Magisk",
        RootProvider.KernelSU => "KernelSU",
        RootProvider.APatch => "APatch",
        RootProvider.Generic => "Generic su",
        _ => "Unverified",
    };

    public string StatusSummary => IsRootGranted
        ? $"Verified ({ProviderBadge}{(!string.IsNullOrWhiteSpace(ManagerVersion) ? $" {ManagerVersion}" : string.Empty)}, {UidSummary ?? "uid=0"})"
        : IsSuBinaryPresent
            ? $"su detected ({ProviderBadge} at {SuBinaryPath ?? "PATH"}), click Verify Root Access"
            : "No su binary detected (standard unprivileged ADB)";
}

/// <summary>Installed Magisk / KernelSU / APatch module metadata parsed from `/data/adb/modules/&lt;id&gt;/module.prop`.</summary>
public sealed record RootModuleInfo(
    string Id,
    string Name,
    string? Version,
    string? Author,
    string? Description,
    bool IsEnabled,
    bool PendingRemove,
    bool HasUpdate,
    string ModuleDirectory)
{
    public string StatusBadge => PendingRemove
        ? "Pending Remove"
        : IsEnabled
            ? "Enabled"
            : "Disabled";
}

/// <summary>Metadata returned after safely pulling a boot/init_boot partition image via root.</summary>
public sealed record RootPartitionDumpResult(
    string DeviceSerial,
    RootPartitionTarget Target,
    string PartitionName,
    string RemoteBlockPath,
    string LocalOutputPath,
    long SizeBytes,
    string Sha256,
    DateTimeOffset DumpedAt);

/// <summary>Metadata returned after root-backed app APK + `/data/user/0/&lt;pkg&gt;` private data backup.</summary>
public sealed record RootAppBackupResult(
    string DeviceSerial,
    string PackageName,
    string OutputDirectory,
    string? ApkPath,
    string DataTarPath,
    string ManifestPath,
    long TotalBytes,
    string ManifestSha256,
    int SourceUid,
    DateTimeOffset CreatedAt);

/// <summary>Outcome of verifying and restoring an app APK + `/data/user/0/&lt;pkg&gt;` archive with ownership and SELinux restore.</summary>
public sealed record RootAppRestoreResult(
    string DeviceSerial,
    string PackageName,
    string ArchiveDirectory,
    bool ApkRestored,
    bool PrivateDataRestored,
    string OwnershipSummary,
    string SelinuxRestoreStatus,
    DateTimeOffset RestoredAt);

/// <summary>Captured kernel ring-buffer (`dmesg`) diagnostics snapshot.</summary>
public sealed record KernelDmesgCaptureResult(
    string DeviceSerial,
    int LineCount,
    bool PrivacyRedacted,
    int RedactedMatches,
    DateTimeOffset CapturedAt,
    string Content);

/// <summary>Directory listing entry returned by root-mode file browsing.</summary>
public sealed record RootDirectoryListing(
    RemotePath DirectoryPath,
    IReadOnlyList<AdbSyncEntry> Entries,
    bool IsReadOnlyByDefault = true);

/// <summary>Parsed entry inside an Android <c>shared_prefs/*.xml</c> file.</summary>
public sealed record RootSharedPrefEntry(
    string Type,
    string Key,
    string Value);

/// <summary>Read-only preview of an inspected Android <c>shared_prefs</c> XML file.</summary>
public sealed record RootSharedPrefFilePreview(
    string RemotePath,
    string FileName,
    int EntryCount,
    IReadOnlyList<RootSharedPrefEntry> Entries,
    string? Note = null);

/// <summary>Schema row parsed from a SQLite <c>sqlite_schema</c> B-tree page.</summary>
public sealed record RootSqliteTableInfo(
    string ObjectType,
    string Name,
    string TableName,
    string? CreateSql);

/// <summary>Read-only header and schema preview of a private app SQLite 3 database.</summary>
public sealed record RootSqliteDbPreview(
    string RemotePath,
    string FileName,
    long InspectedBytes,
    int PageSize,
    string Encoding,
    bool IsWalMode,
    int UserVersion,
    IReadOnlyList<RootSqliteTableInfo> SchemaObjects,
    string? Note = null);

/// <summary>Enumerated <c>shared_prefs</c> and <c>databases</c> files under <c>/data/user/0/&lt;pkg&gt;</c>.</summary>
public sealed record RootAppPrivateFilesListing(
    string PackageName,
    string RootPath,
    IReadOnlyList<AdbSyncEntry> SharedPrefFiles,
    IReadOnlyList<AdbSyncEntry> DatabaseFiles);

/// <summary>Inspection result for a local <c>boot.img</c>, <c>init_boot.img</c>, or <c>vendor_boot.img</c>.</summary>
public sealed record BootImageInspection(
    string FilePath,
    string FileName,
    long SizeBytes,
    string Sha256,
    string FormatKind,
    uint HeaderVersion,
    bool LooksPatchedByRootManager,
    string? PatchMarker,
    string TargetPartitionName,
    IReadOnlyList<string> Notes);

/// <summary>Device-tailored recommendation for choosing between <c>boot</c> vs <c>init_boot</c> and Fastboot vs Odin staging.</summary>
public sealed record BootPatchGuidance(
    string RecommendedPartition,
    bool SupportsAbSlots,
    string? ActiveSlotSuffix,
    bool IsDynamicPartitions,
    bool IsSamsungDevice,
    int? ApiLevel,
    string FlashGuidanceSummary);

/// <summary>Result of wrapping a patched boot/init_boot <c>.img</c> into an Odin-compatible <c>.tar</c> / <c>.tar.md5</c> package.</summary>
public sealed record OdinTarPackagedImage(
    string SourceImagePath,
    string OutputTarPath,
    string PartitionEntryName,
    long TarSizeBytes,
    string Md5Hex,
    bool IncludesMd5Footer);

/// <summary>
/// Read-only Magisk Zygisk / DenyList and Android Verified Boot (AVB) / A-B boot-slot diagnostic snapshot.
/// </summary>
public sealed record RootSecurityDiagnostics(
    string DeviceSerial,
    RootProvider Provider,
    bool? ZygiskEnabled,
    bool? DenyListEnforced,
    IReadOnlyList<string> DenyListEntries,
    string? VerifiedBootState,
    string? VbmetaDeviceState,
    string? BootloaderLockedProp,
    string? VerityMode,
    bool SupportsAbSlots,
    string? ActiveSlotSuffix,
    bool DynamicPartitions,
    string? BootCtlCurrentSlotSummary,
    bool UsedRootPrivileges,
    DateTimeOffset CapturedAt,
    string Summary);
