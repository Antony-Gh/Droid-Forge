using System.IO.Compression;
using DroidForge.Application.Services;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using DroidForge.Infrastructure.Database;
using DroidForge.Infrastructure.Logging;
using DroidForge.Infrastructure.Storage;
using DroidForge.Platform.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Serilog;
using Xunit;

namespace DroidForge.Infrastructure.Tests;

[CollectionDefinition("SqliteSerialCollection", DisableParallelization = true)]
public sealed class SqliteSerialCollection;

[Collection("SqliteSerialCollection")]
public sealed class LegacyDataMigrationTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _legacyDir;
    private readonly string _targetDir;

    public LegacyDataMigrationTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "droidforge-migration-tests-" + Guid.NewGuid().ToString("N"));
        _legacyDir = Path.Combine(_tempRoot, "DroidLab");
        _targetDir = Path.Combine(_tempRoot, "DroidForge");
        Directory.CreateDirectory(_legacyDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup locks.
        }
    }

    [Fact]
    public async Task LegacyDataMigrator_CopiesAndVerifiesSqliteSettingsAndLogs_WhilePreservingLegacyBackup()
    {
        // 1. Seed a realistic legacy DroidLab installation (WAL-mode SQLite DB + settings.json + log file)
        var legacyDbPath = Path.Combine(_legacyDir, "droidlab.db");
        var legacyFactory = new SqliteConnectionFactory(legacyDbPath);
        var legacyMigrator = new DatabaseMigrator(legacyFactory, NullLogger<DatabaseMigrator>.Instance);
        await legacyMigrator.MigrateAsync();

        var legacyDeviceRepo = new SqliteDeviceRepository(legacyFactory);
        var seenAt = DateTimeOffset.UtcNow.AddDays(-3);
        await legacyDeviceRepo.UpsertAsync(new KnownDevice
        {
            Serial = "LEGACYDEV001",
            Model = "Pixel 8",
            Manufacturer = "Google",
            AndroidVersion = "15",
            FirstSeen = seenAt,
            LastSeen = seenAt,
        });

        var legacySettingsStore = new JsonSettingsStore(Path.Combine(_legacyDir, "settings.json"), NullLogger<JsonSettingsStore>.Instance);
        await legacySettingsStore.SaveAsync(new AppSettings
        {
            AutoRefreshIntervalSeconds = 19,
            MaskSerialNumbers = false,
            StartInAdvancedMode = true,
        });

        var legacyLogsDir = Path.Combine(_legacyDir, "logs");
        Directory.CreateDirectory(legacyLogsDir);
        await File.WriteAllTextAsync(Path.Combine(legacyLogsDir, "droidlab-20261130.log"), "legacy log entry");

        // 2. Run LegacyDataMigrator targeting new DroidForge directory
        var platform = new DualDirPlatformService(_targetDir, _legacyDir);
        var runtimePaths = new RuntimeStoragePaths(platform);
        var migrator = new LegacyDataMigrator(platform, runtimePaths, NullLogger<LegacyDataMigrator>.Instance);

        var report = await migrator.EnsureMigratedAsync();

        Assert.Equal(DataMigrationStatus.Migrated, report.Status);
        Assert.True(report.DatabaseMigrated);
        Assert.True(report.SettingsMigrated);
        Assert.Equal(1, report.LogFilesCopied);
        Assert.False(runtimePaths.UsingLegacyFallback);

        // 3. Verify new DroidForge database contains the exact migrated data and schema version
        var newDbPath = Path.Combine(_targetDir, "droidforge.db");
        Assert.True(File.Exists(newDbPath));
        var newFactory = new SqliteConnectionFactory(runtimePaths);
        var newDeviceRepo = new SqliteDeviceRepository(newFactory);
        var migratedDevice = await newDeviceRepo.GetAsync("LEGACYDEV001");
        Assert.NotNull(migratedDevice);
        Assert.Equal("Pixel 8", migratedDevice.Model);

        var newDbMigrator = new DatabaseMigrator(newFactory, NullLogger<DatabaseMigrator>.Instance);
        Assert.Equal(DatabaseMigrator.LatestVersion, await newDbMigrator.GetCurrentVersionAsync());

        // 4. Verify settings and logs were copied AND original DroidLab files remain untouched as backup
        var newSettingsStore = new JsonSettingsStore(runtimePaths, NullLogger<JsonSettingsStore>.Instance);
        var loadedSettings = await newSettingsStore.LoadAsync();
        Assert.Equal(19, loadedSettings.AutoRefreshIntervalSeconds);
        Assert.False(loadedSettings.MaskSerialNumbers);
        Assert.True(loadedSettings.StartInAdvancedMode);

        Assert.True(File.Exists(Path.Combine(_targetDir, "logs", "droidlab-20261130.log")));
        Assert.True(File.Exists(legacyDbPath));
        Assert.True(File.Exists(Path.Combine(_legacyDir, "settings.json")));
        Assert.Equal(Path.Combine(_targetDir, "logs"), runtimePaths.EffectiveLogDirectory);

        var logExporter = new ZipLogExportService(runtimePaths);
        Assert.Equal(runtimePaths.EffectiveLogDirectory, logExporter.LogDirectory);
        var exportZip = Path.Combine(_tempRoot, "migrated-logs.zip");
        Assert.Equal(1, await logExporter.ExportAsync(exportZip));
        using (var archive = ZipFile.OpenRead(exportZip))
        {
            Assert.Contains(archive.Entries, e => e.Name == "droidlab-20261130.log");
        }

        // 5. Second run is a clean idempotent no-op (AlreadyMigrated)
        var secondReport = await migrator.EnsureMigratedAsync();
        Assert.Equal(DataMigrationStatus.AlreadyMigrated, secondReport.Status);
    }

    [Fact]
    public async Task LegacyDataMigrator_FallsBackSafelyToLegacyPathsWhenTargetCannotBeMigrated()
    {
        var legacyDbPath = Path.Combine(_legacyDir, "droidlab.db");
        await File.WriteAllTextAsync(legacyDbPath, "not-a-valid-sqlite-database");
        var legacySettingsPath = Path.Combine(_legacyDir, "settings.json");
        await File.WriteAllTextAsync(legacySettingsPath, "{\"autoRefreshIntervalSeconds\": 14}");
        var legacyLogsDir = Path.Combine(_legacyDir, "logs");
        Directory.CreateDirectory(legacyLogsDir);
        await File.WriteAllTextAsync(Path.Combine(legacyLogsDir, "droidlab-old.log"), "legacy fallback entry");

        var platform = new DualDirPlatformService(_targetDir, _legacyDir);
        var runtimePaths = new RuntimeStoragePaths(platform);
        var pathsChangedCount = 0;
        runtimePaths.PathsChanged += (_, _) => pathsChangedCount++;

        var liveBuffer = new LiveLogBuffer(100);
        using var deferredSink = new DeferredFileLogSink(liveBuffer);
        using var logger = LoggingConfiguration
            .CreateLoggerConfiguration(platform, liveBuffer, deferredFileSink: deferredSink)
            .CreateLogger();

        logger.Information("Early startup log before migration");
        var migrator = new LegacyDataMigrator(platform, runtimePaths, NullLogger<LegacyDataMigrator>.Instance);

        var report = await migrator.EnsureMigratedAsync();

        Assert.Equal(DataMigrationStatus.FallbackToLegacy, report.Status);
        Assert.True(runtimePaths.UsingLegacyFallback);
        Assert.Equal(1, pathsChangedCount);
        Assert.Equal(legacyDbPath, runtimePaths.EffectiveDatabasePath);
        Assert.Equal(legacySettingsPath, runtimePaths.EffectiveSettingsPath);
        Assert.Equal(legacyLogsDir, runtimePaths.EffectiveLogDirectory);

        Assert.True(deferredSink.ActivateFileSink(runtimePaths.EffectiveLogDirectory, retentionDays: 14));
        logger.Information("Post-fallback log entry");
        logger.Dispose();

        var logExporter = new ZipLogExportService(runtimePaths);
        Assert.Equal(legacyLogsDir, logExporter.LogDirectory);
        var exportZip = Path.Combine(_tempRoot, "fallback-logs.zip");
        var exportedCount = await logExporter.ExportAsync(exportZip);
        Assert.True(exportedCount >= 2);

        using (var archive = ZipFile.OpenRead(exportZip))
        {
            Assert.Contains(archive.Entries, e => e.Name == "droidlab-old.log");
            Assert.Contains(archive.Entries, e => e.Name.StartsWith("droidforge-", StringComparison.Ordinal));
        }

        Assert.False(File.Exists(Path.Combine(_targetDir, "droidforge.db")));
        Assert.False(File.Exists(Path.Combine(_targetDir, "droidforge.db.migrating")));
    }

    private sealed class DualDirPlatformService(string targetDir, string legacyDir) : IPlatformService
    {
        public OperatingSystemKind OperatingSystem => OperatingSystemKind.Windows;
        public string OperatingSystemDescription => "Migration Test Host";
        public string ApplicationDataDirectory => targetDir;
        public string? LegacyApplicationDataDirectory => legacyDir;
        public string LogDirectory => Path.Combine(targetDir, "logs");
        public string DatabasePath => Path.Combine(targetDir, "droidforge.db");
        public string SettingsPath => Path.Combine(targetDir, "settings.json");
        public string GetExecutableFileName(string baseName) => baseName;
        public IReadOnlyList<ToolSearchLocation> GetToolSearchLocations(ToolKind kind) => [];
        public IReadOnlyList<string> GetConnectionTroubleshootingHints() => [];
        public IReadOnlyList<string> GetKnownLimitations() => [];
    }
}
