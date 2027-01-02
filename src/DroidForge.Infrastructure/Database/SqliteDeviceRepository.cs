using System.Globalization;
using Dapper;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;

namespace DroidForge.Infrastructure.Database;

public sealed class SqliteDeviceRepository(ISqliteConnectionFactory connectionFactory) : IDeviceRepository
{
    public async Task UpsertAsync(KnownDevice device, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(device);

        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await connection.ExecuteAsync(
            new CommandDefinition(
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
                    FirstSeen = device.FirstSeen.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                    LastSeen = device.LastSeen.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                },
                cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    public async Task<KnownDevice?> GetAsync(string serial, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);

        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var row = await connection.QuerySingleOrDefaultAsync<DeviceRow>(
            new CommandDefinition(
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
                new { Serial = serial },
                cancellationToken: cancellationToken)).ConfigureAwait(false);

        return row is null ? null : Map(row);
    }

    public async Task<IReadOnlyList<KnownDevice>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var rows = await connection.QueryAsync<DeviceRow>(
            new CommandDefinition(
                """
                SELECT serial AS Serial,
                       model AS Model,
                       manufacturer AS Manufacturer,
                       android_version AS AndroidVersion,
                       first_seen AS FirstSeen,
                       last_seen AS LastSeen
                FROM devices
                ORDER BY last_seen DESC;
                """,
                cancellationToken: cancellationToken)).ConfigureAwait(false);

        return rows.Select(Map).ToArray();
    }

    public async Task RecordSessionStartAsync(DeviceSession session, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);

        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var connectedIso = session.ConnectedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

        await connection.ExecuteAsync(
            new CommandDefinition(
                """
                INSERT OR IGNORE INTO devices (serial, first_seen, last_seen)
                VALUES (@Serial, @ConnectedAt, @ConnectedAt);

                INSERT INTO device_sessions (id, serial, connected_at, disconnected_at, last_status, last_mode, connection_type)
                VALUES (@Id, @Serial, @ConnectedAt, @DisconnectedAt, @LastStatus, @LastMode, @ConnectionType)
                ON CONFLICT(id) DO UPDATE SET
                    disconnected_at = excluded.disconnected_at,
                    last_status     = excluded.last_status,
                    last_mode       = excluded.last_mode,
                    connection_type = excluded.connection_type;
                """,
                new
                {
                    Id = session.Id.ToString("D"),
                    session.Serial,
                    ConnectedAt = connectedIso,
                    DisconnectedAt = session.DisconnectedAt?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                    LastStatus = session.LastStatus.ToString(),
                    LastMode = session.LastMode.ToString(),
                    ConnectionType = session.ConnectionType.ToString(),
                },
                cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    public async Task UpdateSessionStateAsync(DeviceSession session, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);

        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await connection.ExecuteAsync(
            new CommandDefinition(
                """
                UPDATE device_sessions
                SET last_status = @LastStatus,
                    last_mode = @LastMode,
                    connection_type = @ConnectionType
                WHERE id = @Id;
                """,
                new
                {
                    Id = session.Id.ToString("D"),
                    LastStatus = session.LastStatus.ToString(),
                    LastMode = session.LastMode.ToString(),
                    ConnectionType = session.ConnectionType.ToString(),
                },
                cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    public async Task RecordSessionEndAsync(
        Guid sessionId,
        DateTimeOffset disconnectedAt,
        DeviceStatus lastStatus,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await connection.ExecuteAsync(
            new CommandDefinition(
                """
                UPDATE device_sessions
                SET disconnected_at = @DisconnectedAt,
                    last_status = @LastStatus
                WHERE id = @Id;
                """,
                new
                {
                    Id = sessionId.ToString("D"),
                    DisconnectedAt = disconnectedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                    LastStatus = lastStatus.ToString(),
                },
                cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<DeviceSession>> GetRecentSessionsAsync(int limit = 50, CancellationToken cancellationToken = default)
    {
        var boundedLimit = Math.Clamp(limit, 1, 500);
        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var rows = await connection.QueryAsync<SessionRow>(
            new CommandDefinition(
                """
                SELECT id AS Id,
                       serial AS Serial,
                       connected_at AS ConnectedAt,
                       disconnected_at AS DisconnectedAt,
                       last_status AS LastStatus,
                       last_mode AS LastMode,
                       connection_type AS ConnectionType
                FROM device_sessions
                ORDER BY connected_at DESC
                LIMIT @Limit;
                """,
                new { Limit = boundedLimit },
                cancellationToken: cancellationToken)).ConfigureAwait(false);

        return rows.Select(MapSession).ToArray();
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

    private static DeviceSession MapSession(SessionRow row) => new()
    {
        Id = Guid.Parse(row.Id),
        Serial = row.Serial,
        ConnectedAt = DateTimeOffset.Parse(row.ConnectedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
        DisconnectedAt = string.IsNullOrWhiteSpace(row.DisconnectedAt)
            ? null
            : DateTimeOffset.Parse(row.DisconnectedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
        LastStatus = Enum.TryParse<DeviceStatus>(row.LastStatus, ignoreCase: true, out var status) ? status : DeviceStatus.Unknown,
        LastMode = Enum.TryParse<DeviceMode>(row.LastMode, ignoreCase: true, out var mode) ? mode : DeviceMode.Unknown,
        ConnectionType = Enum.TryParse<ConnectionType>(row.ConnectionType, ignoreCase: true, out var connType) ? connType : ConnectionType.Unknown,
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

    private sealed class SessionRow
    {
        public string Id { get; set; } = string.Empty;
        public string Serial { get; set; } = string.Empty;
        public string ConnectedAt { get; set; } = string.Empty;
        public string? DisconnectedAt { get; set; }
        public string LastStatus { get; set; } = string.Empty;
        public string LastMode { get; set; } = string.Empty;
        public string ConnectionType { get; set; } = string.Empty;
    }
}
