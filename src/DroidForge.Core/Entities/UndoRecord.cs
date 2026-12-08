namespace DroidForge.Core.Entities;

public enum UndoActionKind
{
    DisablePackage = 0,
    EnablePackage = 1,
    GrantPermission = 2,
    RevokePermission = 3,
    UninstallSystemPackage = 4,
}

/// <summary>
/// Persisted pre-mutation record enabling deterministic rollback across both single-device and fleet actions.
/// </summary>
public sealed record UndoRecord
{
    public required Guid Id { get; init; }

    public Guid? BatchId { get; init; }

    public required string DeviceIdentity { get; init; }

    public required string DeviceSerial { get; init; }

    public required UndoActionKind ActionKind { get; init; }

    /// <summary>Target identifier, e.g. package name or "package|permission".</summary>
    public required string Target { get; init; }

    public required string PreviousState { get; init; }

    public required string AppliedState { get; init; }

    public string? Notes { get; init; }

    public required DateTimeOffset RecordedAt { get; init; }

    public DateTimeOffset? RolledBackAt { get; init; }

    public bool IsRolledBack => RolledBackAt is not null;
}
