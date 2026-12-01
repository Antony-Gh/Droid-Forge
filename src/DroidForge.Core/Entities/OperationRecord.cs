using DroidForge.Core.Enums;
using DroidForge.Core.Results;

namespace DroidForge.Core.Entities;

/// <summary>Immutable snapshot of an operation. The operation engine publishes a new snapshot on every change.</summary>
public sealed record OperationRecord
{
    public required Guid Id { get; init; }

    public required string Name { get; init; }

    public required OperationCategory Category { get; init; }

    public required RiskLevel Risk { get; init; }

    public string? DeviceSerial { get; init; }

    public OperationState State { get; init; } = OperationState.Created;

    /// <summary>Progress from 0 to 100, or null when indeterminate.</summary>
    public double? Progress { get; init; }

    public string? StatusMessage { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? StartedAt { get; init; }

    public DateTimeOffset? EndedAt { get; init; }

    public ErrorInfo? Error { get; init; }

    public bool CancellationRequested { get; init; }

    public IReadOnlyList<OperationLogEntry> Log { get; init; } = [];

    public bool IsTerminal => State is OperationState.Completed or OperationState.Failed or OperationState.Cancelled;

    public TimeSpan? Duration => StartedAt is { } start && EndedAt is { } end ? end - start : null;
}
