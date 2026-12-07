using DroidForge.Core.Entities;

namespace DroidForge.Core.Interfaces;

public interface IUndoJournalRepository
{
    Task RecordAsync(UndoRecord record, CancellationToken cancellationToken = default);

    Task MarkRolledBackAsync(Guid id, DateTimeOffset rolledBackAt, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<UndoRecord>> GetRecentAsync(string? deviceIdentity = null, int limit = 100, CancellationToken cancellationToken = default);

    Task<UndoRecord?> GetAsync(Guid id, CancellationToken cancellationToken = default);
}
