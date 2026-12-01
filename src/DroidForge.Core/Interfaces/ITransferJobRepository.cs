using DroidForge.Core.Entities;
using DroidForge.Core.Enums;

namespace DroidForge.Core.Interfaces;

/// <summary>Transactional persistence contract for queued, active, and historical <see cref="TransferJob"/> records.</summary>
public interface ITransferJobRepository
{
    /// <summary>
    /// Inserts a new transfer job or updates an existing non-terminal transfer job transactionally.
    /// Returns <c>false</c> without modifying the database if the persisted row has already reached a terminal state,
    /// preventing late worker updates from overwriting terminal records.
    /// </summary>
    Task<bool> SaveAsync(TransferJob job, CancellationToken cancellationToken = default);

    /// <summary>
    /// Explicitly transitions a terminal retryable job (<c>Failed</c>, <c>Cancelled</c>, or <c>Interrupted</c>)
    /// back to <c>Queued</c> with cleared progress/hash fields. Returns <c>false</c> if the persisted row is not
    /// in a retryable terminal state.
    /// </summary>
    Task<bool> TryRequeueForRetryAsync(TransferJob retriedJob, CancellationToken cancellationToken = default);

    Task<TransferJob?> GetAsync(Guid id, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TransferJob>> GetRecentAsync(int limit = 200, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TransferJob>> GetByStateAsync(TransferJobState state, CancellationToken cancellationToken = default);

    /// <summary>
    /// Marks any jobs left in <c>Running</c> state from a prior process crash/exit as <c>Interrupted</c>
    /// inside a single transaction. Preserves <c>Queued</c> and terminal jobs unchanged.
    /// </summary>
    Task<int> MarkRunningAsInterruptedAsync(DateTimeOffset recoveredAt, CancellationToken cancellationToken = default);

    /// <summary>Updates the recorded partial-file recovery note on an <c>Interrupted</c> job.</summary>
    Task UpdateInterruptedPartialFileStateAsync(Guid id, string partialFileState, DateTimeOffset updatedAt, CancellationToken cancellationToken = default);

    /// <summary>Deletes all terminal jobs (<c>Completed</c>, <c>Failed</c>, <c>Cancelled</c>, <c>Interrupted</c>) transactionally.</summary>
    Task<int> DeleteTerminalAsync(CancellationToken cancellationToken = default);
}
