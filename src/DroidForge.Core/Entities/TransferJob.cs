using DroidForge.Core.Enums;

namespace DroidForge.Core.Entities;

/// <summary>
/// Durable transfer job record persisted in SQLite (<c>transfer_jobs</c>) and executed per-device
/// through <c>IOperationEngine</c>.
/// </summary>
public sealed record TransferJob
{
    public required Guid Id { get; init; }

    public required string DeviceSerial { get; init; }

    public required TransferDirection Direction { get; init; }

    /// <summary>Host file path (for Upload) or Android remote POSIX path (for Download).</summary>
    public required string SourcePath { get; init; }

    /// <summary>Android remote POSIX path (for Upload) or host file path (for Download).</summary>
    public required string DestinationPath { get; init; }

    public long? TotalBytes { get; init; }

    public long TransferredBytes { get; init; }

    public TransferJobState State { get; init; } = TransferJobState.Queued;

    public TransferConflictPolicy ConflictPolicy { get; init; } = TransferConflictPolicy.Skip;

    public TransferIntegrityStatus IntegrityStatus { get; init; } = TransferIntegrityStatus.None;

    /// <summary>Hex-encoded local SHA-256 fingerprint computed on host bytes when calculated/verified.</summary>
    public string? LocalSha256 { get; init; }

    /// <summary>Optional independently supplied expected SHA-256 digest (hex) used for <see cref="TransferIntegrityStatus.HashVerified"/>.</summary>
    public string? ExpectedSha256 { get; init; }

    /// <summary>Linked <see cref="OperationRecord.Id"/> when executed through the central OperationEngine.</summary>
    public Guid? OperationId { get; init; }

    public string? ErrorMessage { get; init; }

    /// <summary>Explicit explanation of what happened to temporary <c>.droidforge.part</c> files or skipped targets.</summary>
    public string? PartialFileState { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? UpdatedAt { get; init; }

    public DateTimeOffset? CompletedAt { get; init; }

    public bool IsTerminal => State is TransferJobState.Completed
        or TransferJobState.Failed
        or TransferJobState.Cancelled
        or TransferJobState.Interrupted;

    public double? ProgressPercent => TotalBytes is > 0
        ? Math.Clamp((double)TransferredBytes * 100.0 / TotalBytes.Value, 0.0, 100.0)
        : State == TransferJobState.Completed ? 100.0 : null;
}
