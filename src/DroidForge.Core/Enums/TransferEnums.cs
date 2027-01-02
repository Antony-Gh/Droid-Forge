namespace DroidForge.Core.Enums;

/// <summary>Direction of a queued Android file transfer.</summary>
public enum TransferDirection
{
    Upload = 0,
    Download,
}

/// <summary>Durable lifecycle state of a <see cref="Entities.TransferJob"/>.</summary>
public enum TransferJobState
{
    Queued = 0,
    Running,
    Completed,
    Failed,
    Cancelled,
    Interrupted,
    Paused,
}

/// <summary>Explicit user policy when a transfer destination already exists. Silent overwrite is never permitted.</summary>
public enum TransferConflictPolicy
{
    /// <summary>Leave the existing destination untouched and skip overwriting.</summary>
    Skip = 0,

    /// <summary>Require explicit user confirmation via OperationEngine before overwriting.</summary>
    OverwriteWithConfirmation,

    /// <summary>Automatically choose a non-colliding sibling name (e.g., <c>file (1).bin</c>).</summary>
    Rename,
}

/// <summary>
/// Honest integrity classification distinguishing byte-size checks, local SHA-256 calculation,
/// and independent digest verification.
/// </summary>
public enum TransferIntegrityStatus
{
    /// <summary>No integrity check has completed yet.</summary>
    None = 0,

    /// <summary>Transferred byte count matched the expected size obtained from source/remote metadata.</summary>
    SizeVerified,

    /// <summary>Transferred size matched expected metadata and a local SHA-256 fingerprint was computed and stored (no independent remote digest was provided).</summary>
    HashCalculated,

    /// <summary>Local SHA-256 matched an independently supplied, trusted expected SHA-256 digest.</summary>
    HashVerified,

    /// <summary>Size check or independent SHA-256 digest check failed; transfer rejected and partial artifact cleaned up.</summary>
    VerificationFailed,
}
