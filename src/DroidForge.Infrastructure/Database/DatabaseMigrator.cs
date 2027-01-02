using Dapper;
using Microsoft.Extensions.Logging;

namespace DroidForge.Infrastructure.Database;

public sealed record SqlMigration(int Version, string Name, string Sql);

/// <summary>Applies versioned, transactional SQLite schema migrations.</summary>
public sealed class DatabaseMigrator(ISqliteConnectionFactory connectionFactory, ILogger<DatabaseMigrator> logger)
{
    public const int LatestVersion = 4;

    private static readonly IReadOnlyList<SqlMigration> Migrations =
    [
        new(
            1,
            "001_InitialFoundation",
            """
            CREATE TABLE IF NOT EXISTS devices (
                serial          TEXT PRIMARY KEY NOT NULL,
                model           TEXT NULL,
                manufacturer    TEXT NULL,
                android_version TEXT NULL,
                first_seen      TEXT NOT NULL,
                last_seen       TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS device_sessions (
                id              TEXT PRIMARY KEY NOT NULL,
                serial          TEXT NOT NULL,
                connected_at    TEXT NOT NULL,
                disconnected_at TEXT NULL,
                last_status     TEXT NOT NULL,
                last_mode       TEXT NOT NULL,
                connection_type TEXT NOT NULL,
                FOREIGN KEY (serial) REFERENCES devices(serial) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS idx_device_sessions_serial ON device_sessions(serial);

            CREATE TABLE IF NOT EXISTS operations (
                id                     TEXT PRIMARY KEY NOT NULL,
                name                   TEXT NOT NULL,
                category               TEXT NOT NULL,
                risk                   TEXT NOT NULL,
                device_serial          TEXT NULL,
                state                  TEXT NOT NULL,
                progress               REAL NULL,
                status_message         TEXT NULL,
                created_at             TEXT NOT NULL,
                started_at             TEXT NULL,
                ended_at               TEXT NULL,
                error_code             TEXT NULL,
                error_message          TEXT NULL,
                error_details          TEXT NULL,
                cancellation_requested INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_operations_created_at ON operations(created_at DESC);
            CREATE INDEX IF NOT EXISTS idx_operations_device_serial ON operations(device_serial);

            CREATE TABLE IF NOT EXISTS operation_logs (
                id           INTEGER PRIMARY KEY AUTOINCREMENT,
                operation_id TEXT NOT NULL,
                seq          INTEGER NOT NULL,
                timestamp    TEXT NOT NULL,
                level        TEXT NOT NULL,
                message      TEXT NOT NULL,
                FOREIGN KEY (operation_id) REFERENCES operations(id) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS idx_operation_logs_operation_id ON operation_logs(operation_id, seq);

            CREATE TABLE IF NOT EXISTS application_settings (
                key        TEXT PRIMARY KEY NOT NULL,
                value_json TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS backups (
                id              TEXT PRIMARY KEY NOT NULL,
                device_serial   TEXT NOT NULL,
                device_model    TEXT NULL,
                android_version TEXT NULL,
                backup_path     TEXT NOT NULL,
                format_version  INTEGER NOT NULL,
                file_count      INTEGER NOT NULL,
                total_bytes     INTEGER NOT NULL,
                manifest_sha256 TEXT NOT NULL,
                created_at      TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS backup_files (
                id            INTEGER PRIMARY KEY AUTOINCREMENT,
                backup_id     TEXT NOT NULL,
                relative_path TEXT NOT NULL,
                size_bytes    INTEGER NOT NULL,
                sha256        TEXT NOT NULL,
                FOREIGN KEY (backup_id) REFERENCES backups(id) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS idx_backup_files_backup_id ON backup_files(backup_id);

            CREATE TABLE IF NOT EXISTS firmware_packages (
                id               TEXT PRIMARY KEY NOT NULL,
                manufacturer     TEXT NOT NULL,
                model            TEXT NOT NULL,
                hardware_variant TEXT NULL,
                region           TEXT NULL,
                build_number     TEXT NOT NULL,
                archive_path     TEXT NOT NULL,
                size_bytes       INTEGER NOT NULL,
                sha256           TEXT NOT NULL,
                imported_at      TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS firmware_history (
                id            TEXT PRIMARY KEY NOT NULL,
                package_id    TEXT NOT NULL,
                device_serial TEXT NOT NULL,
                action        TEXT NOT NULL,
                outcome       TEXT NOT NULL,
                recorded_at   TEXT NOT NULL,
                FOREIGN KEY (package_id) REFERENCES firmware_packages(id) ON DELETE RESTRICT
            );

            CREATE TABLE IF NOT EXISTS transfer_jobs (
                id                TEXT PRIMARY KEY NOT NULL,
                device_serial     TEXT NOT NULL,
                direction         TEXT NOT NULL,
                source_path       TEXT NOT NULL,
                destination_path  TEXT NOT NULL,
                total_bytes       INTEGER NULL,
                transferred_bytes INTEGER NOT NULL,
                state             TEXT NOT NULL,
                error_message     TEXT NULL,
                created_at        TEXT NOT NULL,
                completed_at      TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_transfer_jobs_state ON transfer_jobs(state);

            CREATE TABLE IF NOT EXISTS diagnostic_reports (
                id            TEXT PRIMARY KEY NOT NULL,
                device_serial TEXT NULL,
                summary_json  TEXT NOT NULL,
                created_at    TEXT NOT NULL
            );
            """),
        new(
            2,
            "002_TransferQueueIntegrityAndPolicies",
            """
            ALTER TABLE transfer_jobs ADD COLUMN conflict_policy    TEXT NOT NULL DEFAULT 'Skip';
            ALTER TABLE transfer_jobs ADD COLUMN integrity_status   TEXT NOT NULL DEFAULT 'None';
            ALTER TABLE transfer_jobs ADD COLUMN local_sha256       TEXT NULL;
            ALTER TABLE transfer_jobs ADD COLUMN expected_sha256    TEXT NULL;
            ALTER TABLE transfer_jobs ADD COLUMN operation_id       TEXT NULL;
            ALTER TABLE transfer_jobs ADD COLUMN partial_file_state TEXT NULL;
            ALTER TABLE transfer_jobs ADD COLUMN updated_at         TEXT NULL;
            CREATE INDEX IF NOT EXISTS idx_transfer_jobs_device_state ON transfer_jobs(device_serial, state);
            """),
        new(
            3,
            "003_UndoJournal",
            """
            CREATE TABLE IF NOT EXISTS undo_records (
                id              TEXT PRIMARY KEY NOT NULL,
                batch_id        TEXT NULL,
                device_identity TEXT NOT NULL,
                device_serial   TEXT NOT NULL,
                action_kind     TEXT NOT NULL,
                target          TEXT NOT NULL,
                previous_state  TEXT NOT NULL,
                applied_state   TEXT NOT NULL,
                notes           TEXT NULL,
                recorded_at     TEXT NOT NULL,
                rolled_back_at  TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_undo_records_identity ON undo_records(device_identity, recorded_at);
            CREATE INDEX IF NOT EXISTS idx_undo_records_batch ON undo_records(batch_id);
            """),
        new(
            4,
            "004_PerformanceIndexes",
            """
            CREATE INDEX IF NOT EXISTS idx_device_sessions_connected_at ON device_sessions(connected_at DESC);
            CREATE INDEX IF NOT EXISTS idx_transfer_jobs_created_at ON transfer_jobs(created_at DESC);
            CREATE INDEX IF NOT EXISTS idx_backups_created_at ON backups(created_at DESC);
            CREATE INDEX IF NOT EXISTS idx_diagnostic_reports_created_at ON diagnostic_reports(created_at DESC);
            CREATE INDEX IF NOT EXISTS idx_firmware_packages_imported_at ON firmware_packages(imported_at DESC);
            CREATE INDEX IF NOT EXISTS idx_firmware_history_pkg_recorded_at ON firmware_history(package_id, recorded_at DESC);
            """),
    ];

    private static readonly string[] RequiredTransferJobsV1Columns =
    [
        "id", "device_serial", "direction", "source_path", "destination_path",
        "total_bytes", "transferred_bytes", "state", "error_message",
        "created_at", "completed_at",
    ];

    private static readonly string[] RequiredTransferJobsV2Columns =
    [
        .. RequiredTransferJobsV1Columns,
        "conflict_policy", "integrity_status", "local_sha256", "expected_sha256",
        "operation_id", "partial_file_state", "updated_at",
    ];

    public async Task MigrateAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        await connection.ExecuteAsync(
            new CommandDefinition(
                """
                PRAGMA journal_mode = WAL;
                CREATE TABLE IF NOT EXISTS schema_migrations (
                    version    INTEGER PRIMARY KEY NOT NULL,
                    name       TEXT NOT NULL,
                    applied_at TEXT NOT NULL
                );
                """,
                cancellationToken: cancellationToken)).ConfigureAwait(false);

        var applied = (await connection.QueryAsync<int>(
            new CommandDefinition("SELECT version FROM schema_migrations ORDER BY version;", cancellationToken: cancellationToken)).ConfigureAwait(false))
            .ToHashSet();

        if (applied.Count > 0)
        {
            var maxApplied = applied.Max();
            if (maxApplied > LatestVersion)
            {
                throw new InvalidOperationException(
                    $"Database schema version {maxApplied} is newer than supported version {LatestVersion}. Refusing to open or migrate an unrecognized newer schema.");
            }
        }

        foreach (var migration in Migrations.OrderBy(m => m.Version))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (applied.Contains(migration.Version))
            {
                continue;
            }

            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (migration.Version == 2)
                {
                    await AssertTableHasColumnsAsync(connection, transaction, "transfer_jobs", RequiredTransferJobsV1Columns, cancellationToken)
                        .ConfigureAwait(false);
                }

                if (migration.Version == 4)
                {
                    await ApplyPerformanceIndexesAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await connection.ExecuteAsync(
                        new CommandDefinition(migration.Sql, transaction: transaction, cancellationToken: cancellationToken)).ConfigureAwait(false);
                }

                if (migration.Version == 2)
                {
                    await AssertTableHasColumnsAsync(connection, transaction, "transfer_jobs", RequiredTransferJobsV2Columns, cancellationToken)
                        .ConfigureAwait(false);
                }

                await connection.ExecuteAsync(
                    new CommandDefinition(
                        "INSERT INTO schema_migrations (version, name, applied_at) VALUES (@Version, @Name, @AppliedAt);",
                        new
                        {
                            migration.Version,
                            migration.Name,
                            AppliedAt = DateTimeOffset.UtcNow.ToString("O"),
                        },
                        transaction: transaction,
                        cancellationToken: cancellationToken)).ConfigureAwait(false);

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                logger.LogInformation("Applied SQLite migration v{Version} ({Name}).", migration.Version, migration.Name);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }

        await AssertTableHasColumnsAsync(connection, transaction: null, "transfer_jobs", RequiredTransferJobsV2Columns, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task AssertTableHasColumnsAsync(
        Microsoft.Data.Sqlite.SqliteConnection connection,
        System.Data.Common.DbTransaction? transaction,
        string tableName,
        IReadOnlyList<string> requiredColumns,
        CancellationToken cancellationToken)
    {
        var actual = (await connection.QueryAsync<string>(
            new CommandDefinition(
                $"SELECT name FROM pragma_table_info('{tableName}');",
                transaction: transaction,
                cancellationToken: cancellationToken)).ConfigureAwait(false))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (actual.Count == 0)
        {
            throw new InvalidOperationException($"Required SQLite table '{tableName}' is missing.");
        }

        var missing = requiredColumns.Where(c => !actual.Contains(c)).ToArray();
        if (missing.Length > 0)
        {
            throw new InvalidOperationException(
                $"SQLite table '{tableName}' is missing required column(s): {string.Join(", ", missing)}.");
        }
    }

    private static async Task ApplyPerformanceIndexesAsync(
        Microsoft.Data.Sqlite.SqliteConnection connection,
        System.Data.Common.DbTransaction transaction,
        CancellationToken cancellationToken)
    {
        var tables = (await connection.QueryAsync<string>(
            new CommandDefinition(
                "SELECT name FROM sqlite_master WHERE type = 'table';",
                transaction: transaction,
                cancellationToken: cancellationToken)).ConfigureAwait(false))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        (string Table, string Sql)[] indexStatements =
        [
            ("device_sessions", "CREATE INDEX IF NOT EXISTS idx_device_sessions_connected_at ON device_sessions(connected_at DESC);"),
            ("transfer_jobs", "CREATE INDEX IF NOT EXISTS idx_transfer_jobs_created_at ON transfer_jobs(created_at DESC);"),
            ("backups", "CREATE INDEX IF NOT EXISTS idx_backups_created_at ON backups(created_at DESC);"),
            ("diagnostic_reports", "CREATE INDEX IF NOT EXISTS idx_diagnostic_reports_created_at ON diagnostic_reports(created_at DESC);"),
            ("firmware_packages", "CREATE INDEX IF NOT EXISTS idx_firmware_packages_imported_at ON firmware_packages(imported_at DESC);"),
            ("firmware_history", "CREATE INDEX IF NOT EXISTS idx_firmware_history_pkg_recorded_at ON firmware_history(package_id, recorded_at DESC);"),
        ];

        foreach (var (table, sql) in indexStatements)
        {
            if (tables.Contains(table))
            {
                await connection.ExecuteAsync(
                    new CommandDefinition(sql, transaction: transaction, cancellationToken: cancellationToken)).ConfigureAwait(false);
            }
        }
    }

    public async Task<int> GetCurrentVersionAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var exists = await connection.ExecuteScalarAsync<int>(
            new CommandDefinition(
                "SELECT COUNT(1) FROM sqlite_master WHERE type = 'table' AND name = 'schema_migrations';",
                cancellationToken: cancellationToken)).ConfigureAwait(false);
        if (exists == 0)
        {
            return 0;
        }

        return await connection.ExecuteScalarAsync<int>(
            new CommandDefinition("SELECT COALESCE(MAX(version), 0) FROM schema_migrations;", cancellationToken: cancellationToken)).ConfigureAwait(false);
    }
}
