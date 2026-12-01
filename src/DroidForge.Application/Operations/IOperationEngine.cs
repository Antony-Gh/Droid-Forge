using DroidForge.Core.Entities;
using DroidForge.Core.Results;

namespace DroidForge.Application.Operations;

/// <summary>Central engine that orchestrates validation, confirmation, device locking, execution, verification, and audit persistence.</summary>
public interface IOperationEngine
{
    IReadOnlyList<OperationRecord> Operations { get; }

    event EventHandler<OperationRecord>? OperationUpdated;

    event EventHandler? HistoryCleared;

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
