using Dapper;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Infrastructure.Database;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DroidForge.Infrastructure.Tests;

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
}
