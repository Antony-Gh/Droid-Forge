using DroidForge.Core.Enums;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Core.Models;

/// <summary>Parsed entry from Android <c>/proc/mounts</c> describing filesystem capabilities and restrictions.</summary>
public sealed record StorageMountInfo
{
    public required string Device { get; init; }

    public required string MountPoint { get; init; }

    public required string FilesystemType { get; init; }

    public IReadOnlySet<string> Options { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public bool IsReadOnly => Options.Contains("ro");

    public bool IsNoExec => Options.Contains("noexec");

    public bool IsNoAtime => Options.Contains("noatime");

    /// <summary>FAT32 (<c>vfat</c>/<c>msdos</c>) filesystems reject single files larger than 4 GiB - 1 byte.</summary>
    public bool SupportsFilesOver4Gb =>
        !string.Equals(FilesystemType, "vfat", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(FilesystemType, "msdos", StringComparison.OrdinalIgnoreCase);

    /// <summary>Shared FUSE/FAT/exFAT mounts generally disallow POSIX symbolic links.</summary>
    public bool SupportsSymbolicLinks =>
        !IsNoExec
        && !string.Equals(FilesystemType, "vfat", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(FilesystemType, "exfat", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(FilesystemType, "fuse", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(FilesystemType, "sdcardfs", StringComparison.OrdinalIgnoreCase);
}

/// <summary>A discovered Android storage entry point with explicit access classification.</summary>
public sealed record StorageRootEntry
{
    public required string DisplayName { get; init; }

    public required RemotePath Path { get; init; }

    public StorageRootKind Kind { get; init; }

    public PathAccessState AccessState { get; init; }

    public StorageMountInfo? MountInfo { get; init; }

    public StorageInfo? Space { get; init; }

    public string? Notes { get; init; }

    /// <summary>True when this root should only be surfaced in Advanced Mode (e.g., <c>/</c>, <c>/data/data</c>).</summary>
    public bool RequiresAdvancedMode { get; init; }
}

/// <summary>Effective capability profile for a specific directory path on a connected Android device.</summary>
public sealed record DirectoryCapabilityInfo
{
    public required RemotePath Path { get; init; }

    public PathAccessState AccessState { get; init; }

    public bool CanBrowse { get; init; }

    public bool CanCreateDirectory { get; init; }

    public bool CanUpload { get; init; }

    public bool CanRename { get; init; }

    public bool CanDelete { get; init; }

    public bool IsScopedStoragePath { get; init; }

    public StorageMountInfo? MountInfo { get; init; }

    public string? RestrictionNotice { get; init; }
}

/// <summary>Outcome of browsing an Android directory via ADB Sync, paired with its verified capability profile.</summary>
public sealed record DirectoryListingResult
{
    public required RemotePath Path { get; init; }

    public IReadOnlyList<AdbSyncEntry> Entries { get; init; } = [];

    public required DirectoryCapabilityInfo Capability { get; init; }

    public bool UsedProtocolV2 { get; init; }
}
