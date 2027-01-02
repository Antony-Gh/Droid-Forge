using System.Globalization;
using Dapper;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;

namespace DroidForge.Infrastructure.Database;

/// <summary>SQLite/Dapper implementation of <see cref="IBackupRepository"/> backed by the <c>backups</c> and <c>backup_files</c> tables.</summary>
public sealed class SqliteBackupRepository(ISqliteConnectionFactory connectionFactory) : IBackupRepository
{
    public async Task<IReadOnlyList<BackupRecord>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var rows = await conn.QueryAsync<BackupRow>(
            new CommandDefinition(
                """
                SELECT id, device_serial, device_model, android_version, backup_path,
                       format_version, file_count, total_bytes, manifest_sha256, created_at
                FROM backups
                ORDER BY created_at DESC;
                """,
                cancellationToken: cancellationToken)).ConfigureAwait(false);

        return rows.Select(MapRecord).ToList();
    }

    public async Task<BackupRecord?> GetByIdAsync(string backupId, CancellationToken cancellationToken = default)
    {
        await using var conn = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var row = await conn.QuerySingleOrDefaultAsync<BackupRow>(
            new CommandDefinition(
                """
                SELECT id, device_serial, device_model, android_version, backup_path,
                       format_version, file_count, total_bytes, manifest_sha256, created_at
                FROM backups
                WHERE id = @Id;
                """,
                new { Id = backupId },
                cancellationToken: cancellationToken)).ConfigureAwait(false);

        return row is null ? null : MapRecord(row);
    }

    public async Task<IReadOnlyList<BackupFileEntry>> GetFilesAsync(string backupId, CancellationToken cancellationToken = default)
    {
        await using var conn = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var rows = await conn.QueryAsync<BackupFileRow>(
            new CommandDefinition(
                """
                SELECT relative_path, size_bytes, sha256
                FROM backup_files
                WHERE backup_id = @BackupId
                ORDER BY relative_path ASC;
                """,
                new { BackupId = backupId },
                cancellationToken: cancellationToken)).ConfigureAwait(false);

        return rows.Select(r => new BackupFileEntry(
            RelativePath: r.relative_path,
            RemoteSourcePath: "/" + r.relative_path.TrimStart('/'),
            SizeBytes: r.size_bytes,
            Sha256: r.sha256)).ToList();
    }

    public async Task UpsertAsync(BackupRecord record, IReadOnlyList<BackupFileEntry> files, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(files);

        await using var conn = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await conn.ExecuteAsync(
            new CommandDefinition(
                """
                INSERT INTO backups (
                    id, device_serial, device_model, android_version, backup_path,
                    format_version, file_count, total_bytes, manifest_sha256, created_at)
                VALUES (
                    @Id, @DeviceSerial, @DeviceModel, @AndroidVersion, @BackupPath,
                    @FormatVersion, @FileCount, @TotalBytes, @ManifestSha256, @CreatedAt)
                ON CONFLICT(id) DO UPDATE SET
                    device_serial = excluded.device_serial,
                    device_model = excluded.device_model,
                    android_version = excluded.android_version,
                    backup_path = excluded.backup_path,
                    format_version = excluded.format_version,
                    file_count = excluded.file_count,
                    total_bytes = excluded.total_bytes,
                    manifest_sha256 = excluded.manifest_sha256,
                    created_at = excluded.created_at;
                """,
                new
                {
                    record.Id,
                    record.DeviceSerial,
                    record.DeviceModel,
                    record.AndroidVersion,
                    record.BackupPath,
                    record.FormatVersion,
                    record.FileCount,
                    record.TotalBytes,
                    record.ManifestSha256,
                    CreatedAt = record.CreatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                },
                transaction: tx,
                cancellationToken: cancellationToken)).ConfigureAwait(false);

        await conn.ExecuteAsync(
            new CommandDefinition(
                "DELETE FROM backup_files WHERE backup_id = @BackupId;",
                new { BackupId = record.Id },
                transaction: tx,
                cancellationToken: cancellationToken)).ConfigureAwait(false);

        if (files.Count > 0)
        {
            await conn.ExecuteAsync(
                new CommandDefinition(
                    """
                    INSERT INTO backup_files (backup_id, relative_path, size_bytes, sha256)
                    VALUES (@BackupId, @RelativePath, @SizeBytes, @Sha256);
                    """,
                    files.Select(f => new
                    {
                        BackupId = record.Id,
                        f.RelativePath,
                        f.SizeBytes,
                        f.Sha256,
                    }),
                    transaction: tx,
                    cancellationToken: cancellationToken)).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string backupId, CancellationToken cancellationToken = default)
    {
        await using var conn = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await conn.ExecuteAsync(
            new CommandDefinition(
                "DELETE FROM backups WHERE id = @Id;",
                new { Id = backupId },
                cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    private static BackupRecord MapRecord(BackupRow r) => new(
        Id: r.id,
        DeviceSerial: r.device_serial,
        DeviceModel: r.device_model,
        AndroidVersion: r.android_version,
        BackupPath: r.backup_path,
        FormatVersion: r.format_version,
        FileCount: r.file_count,
        TotalBytes: r.total_bytes,
        ManifestSha256: r.manifest_sha256,
        CreatedAt: DateTimeOffset.TryParse(r.created_at, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt) ? dt : DateTimeOffset.UtcNow);

    private sealed class BackupRow
    {
        public string id { get; set; } = string.Empty;
        public string device_serial { get; set; } = string.Empty;
        public string? device_model { get; set; }
        public string? android_version { get; set; }
        public string backup_path { get; set; } = string.Empty;
        public int format_version { get; set; }
        public int file_count { get; set; }
        public long total_bytes { get; set; }
        public string manifest_sha256 { get; set; } = string.Empty;
        public string created_at { get; set; } = string.Empty;
    }

    private sealed class BackupFileRow
    {
        public string relative_path { get; set; } = string.Empty;
        public long size_bytes { get; set; }
        public string sha256 { get; set; } = string.Empty;
    }
}
