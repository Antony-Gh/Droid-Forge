using DroidForge.Core.Entities;
using DroidForge.Infrastructure.Database;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DroidForge.Infrastructure.Tests;

[Collection("SqliteSerialCollection")]
public sealed class SqliteUndoJournalRepositoryTests : IDisposable
{
    private readonly string _tempDir;

    public SqliteUndoJournalRepositoryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "droidforge-undo-tests-" + Guid.NewGuid().ToString("N"));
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
    public async Task SqliteUndoJournalRepository_MigratesV3AndPersistsRollbackState()
    {
        var dbPath = Path.Combine(_tempDir, "undo-v3.db");
        var factory = new SqliteConnectionFactory(dbPath);
        var migrator = new DatabaseMigrator(factory, NullLogger<DatabaseMigrator>.Instance);
        await migrator.MigrateAsync();
        Assert.Equal(DatabaseMigrator.LatestVersion, await migrator.GetCurrentVersionAsync());

        var repo = new SqliteUndoJournalRepository(factory);
        var id = Guid.NewGuid();
        var batchId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 7, 2, 0, 0, TimeSpan.Zero);

        await repo.RecordAsync(new UndoRecord
        {
            Id = id,
            BatchId = batchId,
            DeviceIdentity = "abc123fingerprint",
            DeviceSerial = "SER001",
            ActionKind = UndoActionKind.DisablePackage,
            Target = "com.miui.msa.global",
            PreviousState = "Enabled",
            AppliedState = "Disabled",
            Notes = "Test batch",
            RecordedAt = now,
        });

        var recent = await repo.GetRecentAsync("abc123fingerprint");
        var item = Assert.Single(recent);
        Assert.Equal(id, item.Id);
        Assert.False(item.IsRolledBack);

        await repo.MarkRolledBackAsync(id, now.AddMinutes(5));
        var updated = await repo.GetAsync(id);
        Assert.NotNull(updated);
        Assert.True(updated!.IsRolledBack);
        Assert.Equal(now.AddMinutes(5), updated.RolledBackAt);
    }
}
