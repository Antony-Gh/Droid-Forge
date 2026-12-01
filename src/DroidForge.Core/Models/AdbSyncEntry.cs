namespace DroidForge.Core.Models;

/// <summary>POSIX file type decoded from the upper 4 mode bits (<c>mode &amp; 0xF000</c>).</summary>
public enum RemoteFileKind
{
    Unknown = 0,
    File,
    Directory,
    Symlink,
    CharacterDevice,
    BlockDevice,
    Fifo,
    Socket,
}

/// <summary>
/// Structured file or directory entry decoded directly from ADB Sync protocol packets
/// (<c>STAT</c>, <c>STA2</c>, <c>LST2</c>, <c>DENT</c>, or <c>DNT2</c>).
/// </summary>
public sealed record AdbSyncEntry
{
    public const uint FileTypeMask = 0xF000;
    public const uint FifoMode = 0x1000;
    public const uint CharDeviceMode = 0x2000;
    public const uint DirectoryMode = 0x4000;
    public const uint BlockDeviceMode = 0x6000;
    public const uint RegularFileMode = 0x8000;
    public const uint SymlinkMode = 0xA000;
    public const uint SocketMode = 0xC000;

    /// <summary>Entry name (for directory listings) or final path segment (for stat calls).</summary>
    public required string Name { get; init; }

    /// <summary>Normalized absolute POSIX path on the Android device.</summary>
    public required string FullPath { get; init; }

    /// <summary>Raw POSIX st_mode bits (file type + permission bits).</summary>
    public uint Mode { get; init; }

    /// <summary>Decoded POSIX file kind.</summary>
    public RemoteFileKind Kind => DecodeKind(Mode);

    /// <summary>True when the remote path exists (non-zero mode and zero errno).</summary>
    public bool Exists => Errno == 0 && Mode != 0;

    public bool IsDirectory => Kind == RemoteFileKind.Directory;

    public bool IsRegularFile => Kind == RemoteFileKind.File;

    public bool IsSymlink => Kind == RemoteFileKind.Symlink;

    /// <summary>File size in bytes (64-bit under v2, 32-bit under v1).</summary>
    public long Size { get; init; }

    public DateTimeOffset? ModifiedAt { get; init; }

    public DateTimeOffset? AccessedAt { get; init; }

    public DateTimeOffset? CreatedAt { get; init; }

    public uint? Uid { get; init; }

    public uint? Gid { get; init; }

    public ulong? DeviceId { get; init; }

    public ulong? Inode { get; init; }

    public uint? LinkCount { get; init; }

    /// <summary>POSIX errno reported by v2 <c>STA2</c>/<c>LST2</c>/<c>DNT2</c> (0 indicates success).</summary>
    public uint Errno { get; init; }

    /// <summary>True when populated from ADB Sync v2 (<c>STA2</c>/<c>LST2</c>/<c>DNT2</c>); false for v1.</summary>
    public bool IsProtocolV2 { get; init; }

    public static RemoteFileKind DecodeKind(uint mode) => (mode & FileTypeMask) switch
    {
        RegularFileMode => RemoteFileKind.File,
        DirectoryMode => RemoteFileKind.Directory,
        SymlinkMode => RemoteFileKind.Symlink,
        CharDeviceMode => RemoteFileKind.CharacterDevice,
        BlockDeviceMode => RemoteFileKind.BlockDevice,
        FifoMode => RemoteFileKind.Fifo,
        SocketMode => RemoteFileKind.Socket,
        _ => RemoteFileKind.Unknown,
    };
}

/// <summary>
/// Result of an ADB Sync directory listing preserving whether <c>adbd</c> emitted any raw <c>DENT</c>/<c>DNT2</c>
/// entry packets (including <c>.</c> and <c>..</c>) before <c>DONE</c>. AOSP <c>adbd</c> silently emits zero packets
/// when <c>opendir()</c> fails with <c>EACCES</c>/SELinux denial rather than sending a <c>FAIL</c> packet.
/// </summary>
public sealed record AdbSyncDirectoryListing(
    IReadOnlyList<AdbSyncEntry> Entries,
    bool? SawAnyRawEntry = null);
