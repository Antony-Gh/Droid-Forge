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
}
