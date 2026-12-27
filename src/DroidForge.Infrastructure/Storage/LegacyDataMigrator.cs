using System.Text.Json;
using DroidForge.Platform;
using DroidForge.Platform.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace DroidForge.Infrastructure.Storage;

public enum DataMigrationStatus
{
    NotNeeded = 0,
    AlreadyMigrated,
    Migrated,
    FallbackToLegacy,
}

public sealed record DataMigrationReport
{
    public required DataMigrationStatus Status { get; init; }

    public string? LegacySourceDirectory { get; init; }

    public string? TargetDirectory { get; init; }

    public bool DatabaseMigrated { get; init; }

    public bool SettingsMigrated { get; init; }

    public int LogFilesCopied { get; init; }

    public string? UserMessage { get; init; }

    public string? TechnicalDetails { get; init; }
}

/// <summary>
/// Safely discovers and copy-migrates existing pre-rebranding DroidLab user data (SQLite database,
/// settings.json, and logs) into DroidForge's storage directory without ever deleting or modifying
/// the original legacy files.
/// </summary>
public interface ILegacyDataMigrator
{
    Task<DataMigrationReport> EnsureMigratedAsync(CancellationToken cancellationToken = default);
}

public sealed class LegacyDataMigrator(
    IPlatformService platformService,
    IRuntimeStoragePaths runtimeStoragePaths,
    ILogger<LegacyDataMigrator> logger) : ILegacyDataMigrator
{
    public const string MigrationReceiptFileName = ".migrated-from-droidlab.json";

    public async Task<DataMigrationReport> EnsureMigratedAsync(CancellationToken cancellationToken = default)
    {
        var legacyDir = platformService.LegacyApplicationDataDirectory;
        var targetDir = platformService.ApplicationDataDirectory;

        if (string.IsNullOrWhiteSpace(legacyDir)
            || string.Equals(
                Path.TrimEndingDirectorySeparator(legacyDir),
                Path.TrimEndingDirectorySeparator(targetDir),
                StringComparison.OrdinalIgnoreCase)
            || !Directory.Exists(legacyDir))
        {
            return new DataMigrationReport
            {
                Status = DataMigrationStatus.NotNeeded,
                TargetDirectory = targetDir,
            };
        }

        var receiptPath = Path.Combine(targetDir, MigrationReceiptFileName);
        if (File.Exists(receiptPath))
        {
            return new DataMigrationReport
            {
                Status = DataMigrationStatus.AlreadyMigrated,
                LegacySourceDirectory = legacyDir,
                TargetDirectory = targetDir,
            };
        }

        var legacyDbPath = Path.Combine(legacyDir, PlatformServiceBase.LegacyDatabaseFileName);
        var legacySettingsPath = Path.Combine(legacyDir, "settings.json");
        var legacyLogsDir = Path.Combine(legacyDir, "logs");

        var hasLegacyDb = File.Exists(legacyDbPath);
        var hasLegacySettings = File.Exists(legacySettingsPath);
        var legacyLogFiles = Directory.Exists(legacyLogsDir)
            ? Directory.GetFiles(legacyLogsDir, "*.log", SearchOption.TopDirectoryOnly)
            : [];

        if (!hasLegacyDb && !hasLegacySettings && legacyLogFiles.Length == 0)
        {
            return new DataMigrationReport
            {
                Status = DataMigrationStatus.NotNeeded,
                LegacySourceDirectory = legacyDir,
                TargetDirectory = targetDir,
            };
        }

        var targetDbPath = Path.Combine(targetDir, PlatformServiceBase.PrimaryDatabaseFileName);
        var targetSettingsPath = Path.Combine(targetDir, "settings.json");

        // Do not overwrite an already populated DroidForge database or settings file.
        if (File.Exists(targetDbPath))
        {
            return new DataMigrationReport
            {
                Status = DataMigrationStatus.AlreadyMigrated,
                LegacySourceDirectory = legacyDir,
                TargetDirectory = targetDir,
            };
        }

        var tempDbPath = targetDbPath + ".migrating";
        try
        {
            Directory.CreateDirectory(targetDir);
            var dbMigrated = false;
            var settingsMigrated = false;
            var copiedLogs = 0;

            if (hasLegacyDb)
            {
                await CopyAndVerifySqliteDatabaseAsync(legacyDbPath, tempDbPath, cancellationToken).ConfigureAwait(false);
                File.Move(tempDbPath, targetDbPath, overwrite: false);
                dbMigrated = true;
            }

            if (hasLegacySettings && !File.Exists(targetSettingsPath))
            {
                var rawSettings = await File.ReadAllTextAsync(legacySettingsPath, cancellationToken).ConfigureAwait(false);
                // Validate JSON readability before copying so corrupt legacy files never break DroidForge.
                using var _ = JsonDocument.Parse(rawSettings);
                var tempSettings = targetSettingsPath + ".migrating";
                await File.WriteAllTextAsync(tempSettings, rawSettings, cancellationToken).ConfigureAwait(false);
                File.Move(tempSettings, targetSettingsPath, overwrite: false);
                settingsMigrated = true;
            }

            if (legacyLogFiles.Length > 0)
            {
                var targetLogsDir = Path.Combine(targetDir, "logs");
                Directory.CreateDirectory(targetLogsDir);
                foreach (var logFile in legacyLogFiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var dest = Path.Combine(targetLogsDir, Path.GetFileName(logFile));
                    if (!File.Exists(dest))
                    {
                        File.Copy(logFile, dest, overwrite: false);
                        copiedLogs++;
                    }
                }
            }

            var receipt = new
            {
                migratedAtUtc = DateTimeOffset.UtcNow.ToString("O"),
                sourceBrand = "DroidLab",
                targetBrand = "DroidForge",
                legacyDirectory = legacyDir,
                databaseMigrated = dbMigrated,
                settingsMigrated,
                logFilesCopied = copiedLogs,
                note = "Original DroidLab files were preserved untouched as a backup.",
            };

            var receiptJson = JsonSerializer.Serialize(receipt, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(receiptPath, receiptJson, cancellationToken).ConfigureAwait(false);

            logger.LogInformation(
                "Migrated existing DroidLab data safely to DroidForge (Database={DbMigrated}, Settings={SettingsMigrated}, Logs={LogCount}). Original legacy directory was preserved.",
                dbMigrated,
                settingsMigrated,
                copiedLogs);

            return new DataMigrationReport
            {
                Status = DataMigrationStatus.Migrated,
                LegacySourceDirectory = legacyDir,
                TargetDirectory = targetDir,
                DatabaseMigrated = dbMigrated,
                SettingsMigrated = settingsMigrated,
                LogFilesCopied = copiedLogs,
                UserMessage = "Imported existing DroidLab database and settings into DroidForge. Original legacy files were kept intact as a backup.",
            };
        }
        catch (Exception ex)
        {
            TryDeleteFile(tempDbPath);
            logger.LogWarning(
                ex,
                "Failed to migrate legacy DroidLab data into DroidForge; falling back safely to legacy paths in place.");

            runtimeStoragePaths.UseLegacyPaths(
                legacyDir,
                hasLegacyDb ? legacyDbPath : targetDbPath,
                hasLegacySettings ? legacySettingsPath : targetSettingsPath);

            return new DataMigrationReport
            {
                Status = DataMigrationStatus.FallbackToLegacy,
                LegacySourceDirectory = legacyDir,
                TargetDirectory = targetDir,
                UserMessage = "Existing DroidLab data could not be copied to the new DroidForge folder. DroidForge is safely reading your existing DroidLab data in place.",
                TechnicalDetails = ex.Message,
            };
        }
    }

    private static async Task CopyAndVerifySqliteDatabaseAsync(
        string sourceDbPath,
        string destinationTempPath,
        CancellationToken cancellationToken)
    {
        TryDeleteFile(destinationTempPath);

        var srcBuilder = new SqliteConnectionStringBuilder
        {
            DataSource = sourceDbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 15,
        };

        var dstBuilder = new SqliteConnectionStringBuilder
        {
            DataSource = destinationTempPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 15,
        };

        await using (var source = new SqliteConnection(srcBuilder.ToString()))
        await using (var destination = new SqliteConnection(dstBuilder.ToString()))
        {
            await source.OpenAsync(cancellationToken).ConfigureAwait(false);
            await destination.OpenAsync(cancellationToken).ConfigureAwait(false);

            // SQLite Online Backup API safely consolidates WAL frames into the standalone destination file.
            source.BackupDatabase(destination);

            await using var verifyCmd = destination.CreateCommand();
            verifyCmd.CommandText = "PRAGMA integrity_check;";
            var integrity = Convert.ToString(await verifyCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
            if (!string.Equals(integrity, "ok", StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException($"Migrated SQLite database failed integrity check ({integrity ?? "null"}).");
            }
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore best-effort temp cleanup failure.
        }
    }
}
