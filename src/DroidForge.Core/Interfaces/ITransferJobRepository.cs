using DroidForge.Core.Entities;

namespace DroidForge.Core.Interfaces;

/// <summary>Transactional persistence contract for queued, active, and historical <see cref="TransferJob"/> records.</summary>
public interface ITransferJobRepository
{
    Task SaveAsync(TransferJob job, CancellationToken cancellationToken = default);

    Task<TransferJob?> GetAsync(Guid id, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TransferJob>> GetRecentAsync(int limit = 200, CancellationToken cancellationToken = default);

    /// <summary>
    /// Marks any jobs left in <c>Running</c> state from a prior process crash/exit as <c>Interrupted</c>
    /// inside a single transaction. Preserves <c>Queued</c> and terminal jobs unchanged.
    /// </summary>
    Task<int> MarkRunningAsInterruptedAsync(DateTimeOffset recoveredAt, CancellationToken cancellationToken = default);

    /// <summary>Deletes all terminal jobs (<c>Completed</c>, <c>Failed</c>, <c>Cancelled</c>, <c>Interrupted</c>) transactionally.</summary>
    Task<int> DeleteTerminalAsync(CancellationToken cancellationToken = default);
}
