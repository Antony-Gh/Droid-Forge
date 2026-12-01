using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Results;

namespace DroidForge.Application.Operations;

/// <summary>Structured notification emitted whenever persisting an operation state to SQLite fails.</summary>
public sealed record OperationPersistenceFailure(
    Guid OperationId,
    OperationState AttemptedState,
    string ErrorMessage,
    DateTimeOffset OccurredAt);

/// <summary>Central engine that orchestrates validation, confirmation, device locking, execution, verification, and serialized audit persistence.</summary>
public interface IOperationEngine
{
    IReadOnlyList<OperationRecord> Operations { get; }

    /// <summary>Total number of operation persistence failures observed in the current process lifetime.</summary>
    int PersistenceFailureCount { get; }

    /// <summary>Most recent operation persistence failure, or null when all writes have succeeded.</summary>
    OperationPersistenceFailure? LastPersistenceFailure { get; }

    event EventHandler<OperationRecord>? OperationUpdated;

    event EventHandler? HistoryCleared;

    /// <summary>Raised whenever persisting an operation transition to durable storage fails.</summary>
    event EventHandler<OperationPersistenceFailure>? PersistenceFailed;

    Task InitializeAsync(CancellationToken cancellationToken = default);

    Task<(OperationRecord Record, Result Outcome)> RunAsync(
        OperationDefinition definition,
        CancellationToken cancellationToken = default);

    Task<(OperationRecord Record, Result<T> Outcome)> RunAsync<T>(
        OperationDefinition<T> definition,
        CancellationToken cancellationToken = default);

    bool CancelOperation(Guid operationId);

    Task ClearHistoryAsync(CancellationToken cancellationToken = default);
}
