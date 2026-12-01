namespace DroidForge.Core.Enums;

/// <summary>
/// Honest access classification for an Android filesystem path.
/// Distinguishes verified accessibility from read-only mounts, Android scoped-storage/SELinux restrictions,
/// and discoverable paths whose accessibility has not yet been probed.
/// </summary>
public enum PathAccessState
{
    /// <summary>Path is discoverable or known by name, but accessibility has not yet been verified on this device.</summary>
    Unverified = 0,

    /// <summary>Path was verified accessible for browsing (and writable when permitted by mount flags).</summary>
    Accessible,

    /// <summary>Path is readable, but writes are blocked by a read-only mount or protected system root.</summary>
    ReadOnly,

    /// <summary>Access is blocked by Android permissions, SELinux, scoped storage, or current device mode.</summary>
    Restricted,
}

/// <summary>High-level category for discovered Android storage entry points.</summary>
public enum StorageRootKind
{
    InternalShared = 0,
    ExternalRemovable,
    SystemRoot,
    AppSandbox,
}
