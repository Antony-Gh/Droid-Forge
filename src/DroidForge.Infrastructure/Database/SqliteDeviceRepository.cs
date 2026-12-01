using System.Globalization;
using Dapper;
using DroidForge.Core.Entities;
using DroidForge.Core.Interfaces;

namespace DroidForge.Infrastructure.Database;

public sealed class SqliteDeviceRepository(ISqliteConnectionFactory connectionFactory) : IDeviceRepository
{
    public async Task UpsertAsync(KnownDevice device, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(device);

        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await connection.ExecuteAsync(
            """
            INSERT INTO devices (serial, model, manufacturer, android_version, first_seen, last_seen)
            VALUES (@Serial, @Model, @Manufacturer, @AndroidVersion, @FirstSeen, @LastSeen)
            ON CONFLICT(serial) DO UPDATE SET
                model           = COALESCE(excluded.model, devices.model),
                manufacturer    = COALESCE(excluded.manufacturer, devices.manufacturer),
                android_version = COALESCE(excluded.android_version, devices.android_version),
                last_seen       = excluded.last_seen;
            """,
            new
            {
                device.Serial,
                device.Model,
                device.Manufacturer,
                device.AndroidVersion,
                FirstSeen = device.FirstSeen.ToString("O"),
                LastSeen = device.LastSeen.ToString("O"),
            }).ConfigureAwait(false);
    }

    public async Task<KnownDevice?> GetAsync(string serial, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);

        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var row = await connection.QuerySingleOrDefaultAsync<DeviceRow>(
            """
            SELECT serial AS Serial,
                   model AS Model,
                   manufacturer AS Manufacturer,
                   android_version AS AndroidVersion,
                   first_seen AS FirstSeen,
                   last_seen AS LastSeen
            FROM devices
            WHERE serial = @Serial;
            """,
            new { Serial = serial }).ConfigureAwait(false);

        return row is null ? null : Map(row);
    }

    public async Task<IReadOnlyList<KnownDevice>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var rows = await connection.QueryAsync<DeviceRow>(
            """
            SELECT serial AS Serial,
                   model AS Model,
                   manufacturer AS Manufacturer,
                   android_version AS AndroidVersion,
                   first_seen AS FirstSeen,
                   last_seen AS LastSeen
            FROM devices
            ORDER BY last_seen DESC;
            """).ConfigureAwait(false);

        return rows.Select(Map).ToArray();
    }

    private static KnownDevice Map(DeviceRow row) => new()
    {
        Serial = row.Serial,
        Model = row.Model,
        Manufacturer = row.Manufacturer,
        AndroidVersion = row.AndroidVersion,
        FirstSeen = DateTimeOffset.Parse(row.FirstSeen, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
        LastSeen = DateTimeOffset.Parse(row.LastSeen, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
    };

    private sealed class DeviceRow
    {
        public string Serial { get; set; } = string.Empty;
        public string? Model { get; set; }
        public string? Manufacturer { get; set; }
        public string? AndroidVersion { get; set; }
        public string FirstSeen { get; set; } = string.Empty;
        public string LastSeen { get; set; } = string.Empty;
    }
}
