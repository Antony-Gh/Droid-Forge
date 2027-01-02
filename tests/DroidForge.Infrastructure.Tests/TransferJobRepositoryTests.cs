using Dapper;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using DroidForge.Infrastructure.Database;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DroidForge.Infrastructure.Tests;

[Collection("SqliteSerialCollection")]
public sealed class TransferJobRepositoryTests : IDisposable
{
    private readonly string _tempDir;

    public TransferJobRepositoryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "droidforge-tjob-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public async Task DatabaseMigrator_UpgradesExistingV1TransferJobsTableToV2WithoutDataLoss()
    {
        var dbPath = Path.Combine(_tempDir, "legacy-v1.db");
        var factory = new SqliteConnectionFactory(dbPath);
        var v1JobId = Guid.NewGuid();
        var createdAt = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

        // Manually seed a genuine v1 database (matching Migration 1 exact schema).
        await using (var conn = await factory.OpenConnectionAsync())
        {
            await conn.ExecuteAsync("""
                CREATE TABLE schema_migrations (version INTEGER PRIMARY KEY NOT NULL, name TEXT NOT NULL, applied_at TEXT NOT NULL);
                INSERT INTO schema_migrations (version, name, applied_at) VALUES (1, '001_InitialFoundation', '2026-11-30T12:00:00Z');
                CREATE TABLE transfer_jobs (
                    id TEXT PRIMARY KEY NOT NULL,
                    device_serial TEXT NOT NULL,
                    direction TEXT NOT NULL,
                    source_path TEXT NOT NULL,
                    destination_path TEXT NOT NULL,
                    total_bytes INTEGER NULL,
                    transferred_bytes INTEGER NOT NULL,
                    state TEXT NOT NULL,
                    error_message TEXT NULL,
                    created_at TEXT NOT NULL,
                    completed_at TEXT NULL
                );
                """);

            await conn.ExecuteAsync(
                """
                INSERT INTO transfer_jobs (id, device_serial, direction, source_path, destination_path, total_bytes, transferred_bytes, state, created_at)
                VALUES (@Id, 'DEV_V1', 'Download', '/storage/emulated/0/a.bin', 'C:\tmp\a.bin', 1024, 512, 'Running', @CreatedAt);
                """,
                new { Id = v1JobId.ToString("D"), CreatedAt = createdAt.ToString("O") });
        }

        // Upgrade to v2 via DatabaseMigrator.
        var migrator = new DatabaseMigrator(factory, NullLogger<DatabaseMigrator>.Instance);
        await migrator.MigrateAsync();
        Assert.Equal(DatabaseMigrator.LatestVersion, await migrator.GetCurrentVersionAsync());

        // Existing v1 row survives with safe defaults and can be transitioned cleanly.
        var repo = new SqliteTransferJobRepository(factory);
        var loaded = await repo.GetAsync(v1JobId);
        Assert.NotNull(loaded);
        Assert.Equal("DEV_V1", loaded!.DeviceSerial);
        Assert.Equal(TransferJobState.Running, loaded.State);
        Assert.Equal(TransferConflictPolicy.Skip, loaded.ConflictPolicy);
        Assert.Equal(TransferIntegrityStatus.None, loaded.IntegrityStatus);
        Assert.Equal(512, loaded.TransferredBytes);
    }

    [Fact]
    public async Task SqliteTransferJobRepository_PersistsAllSixStatesAndTransitionsOnlyRunningToInterrupted()
    {
        var dbPath = Path.Combine(_tempDir, "queue.db");
        var factory = new SqliteConnectionFactory(dbPath);
        await new DatabaseMigrator(factory, NullLogger<DatabaseMigrator>.Instance).MigrateAsync();

        var repo = new SqliteTransferJobRepository(factory);
        var t0 = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

        var states = new[]
        {
            TransferJobState.Queued,
            TransferJobState.Running,
            TransferJobState.Completed,
            TransferJobState.Failed,
            TransferJobState.Cancelled,
            TransferJobState.Interrupted,
        };

        var idsByState = new Dictionary<TransferJobState, Guid>();
        for (var i = 0; i < states.Length; i++)
        {
            var id = Guid.NewGuid();
            idsByState[states[i]] = id;
            await repo.SaveAsync(new TransferJob
            {
                Id = id,
                DeviceSerial = "DEV001",
                Direction = TransferDirection.Download,
                SourcePath = $"/storage/emulated/0/file_{i}.bin",
                DestinationPath = Path.Combine(_tempDir, $"file_{i}.bin"),
                TotalBytes = 1000,
                TransferredBytes = states[i] == TransferJobState.Completed ? 1000 : 250,
                State = states[i],
                ConflictPolicy = TransferConflictPolicy.Rename,
                IntegrityStatus = states[i] == TransferJobState.Completed ? TransferIntegrityStatus.HashCalculated : TransferIntegrityStatus.None,
                LocalSha256 = states[i] == TransferJobState.Completed ? new string('A', 64) : null,
                CreatedAt = t0.AddSeconds(i),
            });
        }

        // Crash recovery: ONLY Running becomes Interrupted; Queued stays Queued!
        var recoveredCount = await repo.MarkRunningAsInterruptedAsync(t0.AddMinutes(5));
        Assert.Equal(1, recoveredCount);

        Assert.Equal(TransferJobState.Queued, (await repo.GetAsync(idsByState[TransferJobState.Queued]))!.State);
        var recovered = (await repo.GetAsync(idsByState[TransferJobState.Running]))!;
        Assert.Equal(TransferJobState.Interrupted, recovered.State);
        Assert.False(string.IsNullOrWhiteSpace(recovered.ErrorMessage));
        Assert.False(string.IsNullOrWhiteSpace(recovered.PartialFileState));

        Assert.Equal(TransferJobState.Completed, (await repo.GetAsync(idsByState[TransferJobState.Completed]))!.State);
        Assert.Equal(TransferJobState.Failed, (await repo.GetAsync(idsByState[TransferJobState.Failed]))!.State);
        Assert.Equal(TransferJobState.Cancelled, (await repo.GetAsync(idsByState[TransferJobState.Cancelled]))!.State);
        Assert.Equal(TransferJobState.Interrupted, (await repo.GetAsync(idsByState[TransferJobState.Interrupted]))!.State);

        // DeleteTerminal removes 5 terminal rows and preserves the Queued row.
        var deleted = await repo.DeleteTerminalAsync();
        Assert.Equal(5, deleted);
        var remaining = await repo.GetRecentAsync();
        var only = Assert.Single(remaining);
        Assert.Equal(idsByState[TransferJobState.Queued], only.Id);
    }

    [Fact]
    public async Task SqliteTransferJobRepository_ConditionalGuardsPreventLateOverwriteOfTerminalState()
    {
        var dbPath = Path.Combine(_tempDir, "guards.db");
        var factory = new SqliteConnectionFactory(dbPath);
        await new DatabaseMigrator(factory, NullLogger<DatabaseMigrator>.Instance).MigrateAsync();

        var repo = new SqliteTransferJobRepository(factory);
        var t0 = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var completedHash = new string('B', 64);

        var job = new TransferJob
        {
            Id = Guid.NewGuid(),
            DeviceSerial = "DEV_GUARD",
            Direction = TransferDirection.Download,
            SourcePath = "/storage/emulated/0/a.bin",
            DestinationPath = Path.Combine(_tempDir, "a.bin"),
            TotalBytes = 100,
            TransferredBytes = 0,
            State = TransferJobState.Queued,
            CreatedAt = t0,
        };

        Assert.True(await repo.SaveAsync(job));
        Assert.True(await repo.SaveAsync(job with { State = TransferJobState.Running, TransferredBytes = 50 }));
        Assert.True(await repo.SaveAsync(job with
        {
            State = TransferJobState.Completed,
            TransferredBytes = 100,
            IntegrityStatus = TransferIntegrityStatus.HashCalculated,
            LocalSha256 = completedHash,
            CompletedAt = t0.AddSeconds(5),
        }));

        // Late worker update trying to regress Completed -> Running or Failed MUST be rejected!
        Assert.False(await repo.SaveAsync(job with { State = TransferJobState.Running, TransferredBytes = 60 }));
        Assert.False(await repo.SaveAsync(job with { State = TransferJobState.Failed, ErrorMessage = "late stale failure" }));
        Assert.False(await repo.TryRequeueForRetryAsync(job with { State = TransferJobState.Queued }));

        var persisted = await repo.GetAsync(job.Id);
        Assert.NotNull(persisted);
        Assert.Equal(TransferJobState.Completed, persisted!.State);
        Assert.Equal(completedHash, persisted.LocalSha256);
        Assert.Equal(100, persisted.TransferredBytes);

        // Retryable terminal job (Interrupted) CAN transition explicitly back to Queued with cleared stale fields.
        var interrupted = job with
        {
            Id = Guid.NewGuid(),
            State = TransferJobState.Interrupted,
            TransferredBytes = 42,
            LocalSha256 = new string('C', 64),
            ErrorMessage = "Interrupted",
        };
        Assert.True(await repo.SaveAsync(interrupted));
        Assert.True(await repo.TryRequeueForRetryAsync(interrupted with
        {
            State = TransferJobState.Queued,
            TotalBytes = null,
            PartialFileState = "Re-queued",
            UpdatedAt = t0.AddMinutes(1),
        }));

        var requeued = await repo.GetAsync(interrupted.Id);
        Assert.Equal(TransferJobState.Queued, requeued!.State);
        Assert.Equal(0, requeued.TransferredBytes);
        Assert.Null(requeued.LocalSha256);
        Assert.Null(requeued.ErrorMessage);
        Assert.Equal(TransferIntegrityStatus.None, requeued.IntegrityStatus);
    }

    [Fact]
    public async Task SqliteTransferJobRepository_HandlesConcurrentDeviceQueueWritesUnderWalAndBusyTimeout()
    {
        var dbPath = Path.Combine(_tempDir, "concurrent.db");
        var factory = new SqliteConnectionFactory(dbPath);
        await new DatabaseMigrator(factory, NullLogger<DatabaseMigrator>.Instance).MigrateAsync();

        var repo = new SqliteTransferJobRepository(factory);
        var t0 = DateTimeOffset.UtcNow;

        var workers = Enumerable.Range(0, 6).Select(deviceIndex => Task.Run(async () =>
        {
            for (var i = 0; i < 15; i++)
            {
                var job = new TransferJob
                {
                    Id = Guid.NewGuid(),
                    DeviceSerial = $"DEV_{deviceIndex}",
                    Direction = TransferDirection.Download,
                    SourcePath = $"/storage/emulated/0/f_{deviceIndex}_{i}.bin",
                    DestinationPath = Path.Combine(_tempDir, $"f_{deviceIndex}_{i}.bin"),
                    TotalBytes = 1024,
                    TransferredBytes = 0,
                    State = TransferJobState.Queued,
                    CreatedAt = t0.AddMilliseconds(deviceIndex * 100 + i),
                };

                Assert.True(await repo.SaveAsync(job));
                Assert.True(await repo.SaveAsync(job with { State = TransferJobState.Running, TransferredBytes = 512 }));
                Assert.True(await repo.SaveAsync(job with { State = TransferJobState.Completed, TransferredBytes = 1024, CompletedAt = t0.AddSeconds(1) }));
            }
        })).ToArray();

        await Task.WhenAll(workers);

        var all = await repo.GetRecentAsync(200);
        Assert.Equal(90, all.Count);
        Assert.All(all, j => Assert.Equal(TransferJobState.Completed, j.State));
    }

    [Fact]
    public async Task DatabaseMigrator_RejectsCorruptFutureSchemaMissingColumnsAndRollsBackMidMigrationFailure()
    {
        // 1. Corrupted database file
        var corruptDb = Path.Combine(_tempDir, "corrupt.db");
        await File.WriteAllBytesAsync(corruptDb, "NOT-A-VALID-SQLITE-DATABASE-HEADER"u8.ToArray());
        var corruptMigrator = new DatabaseMigrator(new SqliteConnectionFactory(corruptDb), NullLogger<DatabaseMigrator>.Instance);
        await Assert.ThrowsAnyAsync<SqliteException>(() => corruptMigrator.MigrateAsync());

        // 2. Unexpected newer schema version (v99)
        var futureDb = Path.Combine(_tempDir, "future-v99.db");
        var futureFactory = new SqliteConnectionFactory(futureDb);
        await new DatabaseMigrator(futureFactory, NullLogger<DatabaseMigrator>.Instance).MigrateAsync();
        await using (var conn = await futureFactory.OpenConnectionAsync())
        {
            await conn.ExecuteAsync("INSERT INTO schema_migrations (version, name, applied_at) VALUES (99, '099_Future', '2030-01-01T00:00:00Z');");
        }

        var futureMigrator = new DatabaseMigrator(futureFactory, NullLogger<DatabaseMigrator>.Instance);
        var futureEx = await Assert.ThrowsAsync<InvalidOperationException>(() => futureMigrator.MigrateAsync());
        Assert.Contains("newer than supported version", futureEx.Message, StringComparison.OrdinalIgnoreCase);

        // 3. Legacy v1 DB missing required v1 column (source_path) -> rejected cleanly & rolled back!
        var missingColDb = Path.Combine(_tempDir, "missing-col.db");
        var missingFactory = new SqliteConnectionFactory(missingColDb);
        await using (var conn = await missingFactory.OpenConnectionAsync())
        {
            await conn.ExecuteAsync("""
                CREATE TABLE schema_migrations (version INTEGER PRIMARY KEY NOT NULL, name TEXT NOT NULL, applied_at TEXT NOT NULL);
                INSERT INTO schema_migrations (version, name, applied_at) VALUES (1, '001_InitialFoundation', '2026-11-30T12:00:00Z');
                CREATE TABLE transfer_jobs (
                    id TEXT PRIMARY KEY NOT NULL,
                    device_serial TEXT NOT NULL,
                    direction TEXT NOT NULL,
                    destination_path TEXT NOT NULL,
                    transferred_bytes INTEGER NOT NULL,
                    state TEXT NOT NULL,
                    created_at TEXT NOT NULL
                );
                """);
        }

        var missingMigrator = new DatabaseMigrator(missingFactory, NullLogger<DatabaseMigrator>.Instance);
        var missingEx = await Assert.ThrowsAsync<InvalidOperationException>(() => missingMigrator.MigrateAsync());
        Assert.Contains("source_path", missingEx.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, await missingMigrator.GetCurrentVersionAsync());

        // 4. Mid-migration failure (7th ALTER TABLE fails) -> all 6 prior v2 columns roll back cleanly!
        var rollbackDb = Path.Combine(_tempDir, "rollback.db");
        var rollbackFactory = new SqliteConnectionFactory(rollbackDb);
        await using (var conn = await rollbackFactory.OpenConnectionAsync())
        {
            await conn.ExecuteAsync("""
                CREATE TABLE schema_migrations (version INTEGER PRIMARY KEY NOT NULL, name TEXT NOT NULL, applied_at TEXT NOT NULL);
                INSERT INTO schema_migrations (version, name, applied_at) VALUES (1, '001_InitialFoundation', '2026-11-30T12:00:00Z');
                CREATE TABLE transfer_jobs (
                    id TEXT PRIMARY KEY NOT NULL,
                    device_serial TEXT NOT NULL,
                    direction TEXT NOT NULL,
                    source_path TEXT NOT NULL,
                    destination_path TEXT NOT NULL,
                    total_bytes INTEGER NULL,
                    transferred_bytes INTEGER NOT NULL,
                    state TEXT NOT NULL,
                    error_message TEXT NULL,
                    created_at TEXT NOT NULL,
                    completed_at TEXT NULL,
                    updated_at TEXT NULL
                );
                """);
        }

        var rollbackMigrator = new DatabaseMigrator(rollbackFactory, NullLogger<DatabaseMigrator>.Instance);
        await Assert.ThrowsAnyAsync<SqliteException>(() => rollbackMigrator.MigrateAsync());
        Assert.Equal(1, await rollbackMigrator.GetCurrentVersionAsync());

        await using (var conn = await rollbackFactory.OpenConnectionAsync())
        {
            var cols = (await conn.QueryAsync<string>("SELECT name FROM pragma_table_info('transfer_jobs');")).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain("conflict_policy", cols);
            Assert.DoesNotContain("integrity_status", cols);
            Assert.DoesNotContain("local_sha256", cols);
        }
    }

    [Fact]
    public async Task AllSqliteRepositories_NormalizeTimestampsToUtcIso8601WithZSuffix()
    {
        var dbPath = Path.Combine(_tempDir, "utc-norm.db");
        var factory = new SqliteConnectionFactory(dbPath);
        await new DatabaseMigrator(factory, NullLogger<DatabaseMigrator>.Instance).MigrateAsync();

        var plusThree = new DateTimeOffset(2026, 12, 15, 15, 30, 0, TimeSpan.FromHours(3));
        var expectedUtc = "2026-12-15T12:30:00.0000000Z";

        var tRepo = new SqliteTransferJobRepository(factory);
        var jobId = Guid.NewGuid();
        await tRepo.SaveAsync(new TransferJob
        {
            Id = jobId,
            DeviceSerial = "UTC_DEV",
            Direction = TransferDirection.Download,
            SourcePath = "/storage/emulated/0/a.bin",
            DestinationPath = Path.Combine(_tempDir, "a.bin"),
            State = TransferJobState.Completed,
            CreatedAt = plusThree,
            CompletedAt = plusThree,
            UpdatedAt = plusThree,
        });

        var opRepo = new SqliteOperationRepository(factory);
        var opId = Guid.NewGuid();
        await opRepo.SaveAsync(new OperationRecord
        {
            Id = opId,
            Name = "UTC Test",
            Category = OperationCategory.Maintenance,
            Risk = RiskLevel.Low,
            State = OperationState.Completed,
            CreatedAt = plusThree,
            StartedAt = plusThree,
            EndedAt = plusThree,
        });

        var bkRepo = new SqliteBackupRepository(factory);
        await bkRepo.UpsertAsync(
            new BackupRecord("bk-utc", "UTC_DEV", "Phone", "15", _tempDir, 1, 1, 100, new string('a', 64), plusThree),
            []);

        await using var conn = await factory.OpenConnectionAsync();
        var jobCreatedAt = await conn.ExecuteScalarAsync<string>("SELECT created_at FROM transfer_jobs WHERE id = @Id;", new { Id = jobId.ToString("D") });
        var opStartedAt = await conn.ExecuteScalarAsync<string>("SELECT started_at FROM operations WHERE id = @Id;", new { Id = opId.ToString("D") });
        var bkCreatedAt = await conn.ExecuteScalarAsync<string>("SELECT created_at FROM backups WHERE id = 'bk-utc';");

        Assert.Equal(expectedUtc, jobCreatedAt);
        Assert.Equal(expectedUtc, opStartedAt);
        Assert.Equal(expectedUtc, bkCreatedAt);
    }

    [Fact]
    public async Task Migration004AndBatchedOperationLogs_CreateIndexesAndRespectCancellation()
    {
        var dbPath = Path.Combine(_tempDir, "perf-indexes.db");
        var factory = new SqliteConnectionFactory(dbPath);
        var migrator = new DatabaseMigrator(factory, NullLogger<DatabaseMigrator>.Instance);
        await migrator.MigrateAsync();

        await using var conn = await factory.OpenConnectionAsync();
        var indexNames = (await conn.QueryAsync<string>(
            "SELECT name FROM sqlite_master WHERE type = 'index' AND name LIKE 'idx_%';")).ToHashSet(StringComparer.Ordinal);

        Assert.Contains("idx_device_sessions_connected_at", indexNames);
        Assert.Contains("idx_transfer_jobs_created_at", indexNames);
        Assert.Contains("idx_backups_created_at", indexNames);
        Assert.Contains("idx_diagnostic_reports_created_at", indexNames);
        Assert.Contains("idx_firmware_packages_imported_at", indexNames);
        Assert.Contains("idx_firmware_history_pkg_recorded_at", indexNames);

        // Batched operation log insert across incremental updates preserves seq ordering
        var opRepo = new SqliteOperationRepository(factory);
        var opId = Guid.NewGuid();
        var t0 = DateTimeOffset.UtcNow;
        var logEntries = Enumerable.Range(0, 12)
            .Select(i => new OperationLogEntry(t0.AddMilliseconds(i), OperationLogLevel.Information, $"Line {i}"))
            .ToArray();

        await opRepo.SaveAsync(new OperationRecord
        {
            Id = opId,
            Name = "Batch Logs Test",
            Category = OperationCategory.Maintenance,
            Risk = RiskLevel.Low,
            State = OperationState.Running,
            CreatedAt = t0,
            Log = logEntries[..5],
        });

        await opRepo.SaveAsync(new OperationRecord
        {
            Id = opId,
            Name = "Batch Logs Test",
            Category = OperationCategory.Maintenance,
            Risk = RiskLevel.Low,
            State = OperationState.Completed,
            CreatedAt = t0,
            Log = logEntries,
        });

        var reloaded = await opRepo.GetAsync(opId);
        Assert.NotNull(reloaded);
        Assert.Equal(12, reloaded!.Log.Count);
        Assert.Equal("Line 11", reloaded.Log[^1].Message);

        // CancellationToken is respected across repositories
        using var cancelledCts = new CancellationTokenSource();
        cancelledCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opRepo.GetRecentAsync(10, cancelledCts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new SqliteDeviceRepository(factory).GetAllAsync(cancelledCts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new SqliteTransferJobRepository(factory).GetRecentAsync(10, cancelledCts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new SqliteUndoJournalRepository(factory).GetRecentAsync(null, 10, cancelledCts.Token));
    }
}
