using DroidForge.Infrastructure.Storage;
using DroidForge.Platform.Abstractions;
using Microsoft.Data.Sqlite;

namespace DroidForge.Infrastructure.Database;

public interface ISqliteConnectionFactory
{
    string DatabasePath { get; }

    Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken = default);
}

public sealed class SqliteConnectionFactory : ISqliteConnectionFactory
{
    private readonly Func<string> _databasePathProvider;

    public SqliteConnectionFactory(IRuntimeStoragePaths runtimeStoragePaths)
    {
        ArgumentNullException.ThrowIfNull(runtimeStoragePaths);
        _databasePathProvider = () => runtimeStoragePaths.EffectiveDatabasePath;
    }

    public SqliteConnectionFactory(IPlatformService platformService)
    {
        ArgumentNullException.ThrowIfNull(platformService);
        _databasePathProvider = () => platformService.DatabasePath;
    }

    public SqliteConnectionFactory(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        _databasePathProvider = () => databasePath;
    }

    public string DatabasePath => _databasePathProvider();

    public async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
    {
        var dbPath = DatabasePath;
        var dir = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = true,
            Pooling = true,
            DefaultTimeout = 5,
        };

        var connection = new SqliteConnection(builder.ToString());
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;";
        await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        return connection;
    }
}
