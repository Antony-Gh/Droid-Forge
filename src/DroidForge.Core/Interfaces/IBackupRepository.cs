using DroidForge.Core.Models;

namespace DroidForge.Core.Interfaces;

/// <summary>SQLite repository for backup archive records and per-file SHA-256 manifests.</summary>
public interface IBackupRepository
{
    Task<IReadOnlyList<BackupRecord>> GetAllAsync(CancellationToken cancellationToken = default);

    Task<BackupRecord?> GetByIdAsync(string backupId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<BackupFileEntry>> GetFilesAsync(string backupId, CancellationToken cancellationToken = default);

    Task UpsertAsync(BackupRecord record, IReadOnlyList<BackupFileEntry> files, CancellationToken cancellationToken = default);

    Task DeleteAsync(string backupId, CancellationToken cancellationToken = default);
}
