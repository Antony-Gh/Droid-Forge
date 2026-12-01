using DroidForge.Core.Entities;

namespace DroidForge.Core.Interfaces;

/// <summary>Persistent operation history.</summary>
public interface IOperationRepository
{
    Task SaveAsync(OperationRecord operation, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<OperationRecord>> GetRecentAsync(int limit, CancellationToken cancellationToken = default);

    Task<OperationRecord?> GetAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Marks operations left in a non-terminal state (for example after a crash) as failed. Returns the count.</summary>
    Task<int> MarkInterruptedAsync(DateTimeOffset now, CancellationToken cancellationToken = default);

    Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default);

    Task<int> DeleteAllAsync(CancellationToken cancellationToken = default);
}
