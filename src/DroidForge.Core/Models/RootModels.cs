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
