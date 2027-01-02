using System.Globalization;
using Dapper;
using DroidForge.Core.Entities;
using DroidForge.Core.Interfaces;

namespace DroidForge.Infrastructure.Database;

public sealed class SqliteUndoJournalRepository(ISqliteConnectionFactory connectionFactory) : IUndoJournalRepository
{
    public async Task RecordAsync(UndoRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await connection.ExecuteAsync(
            new CommandDefinition(
                """
                INSERT INTO undo_records
                    (id, batch_id, device_identity, device_serial, action_kind, target, previous_state, applied_state, notes, recorded_at, rolled_back_at)
                VALUES
                    (@Id, @BatchId, @DeviceIdentity, @DeviceSerial, @ActionKind, @Target, @PreviousState, @AppliedState, @Notes, @RecordedAt, @RolledBackAt);
                """,
                new
                {
                    Id = record.Id.ToString("D"),
                    BatchId = record.BatchId?.ToString("D"),
                    record.DeviceIdentity,
                    record.DeviceSerial,
                    ActionKind = record.ActionKind.ToString(),
                    record.Target,
                    record.PreviousState,
                    record.AppliedState,
                    record.Notes,
                    RecordedAt = record.RecordedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                    RolledBackAt = record.RolledBackAt?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                },
                cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    public async Task MarkRolledBackAsync(Guid id, DateTimeOffset rolledBackAt, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await connection.ExecuteAsync(
            new CommandDefinition(
                """
                UPDATE undo_records
                SET rolled_back_at = @RolledBackAt
                WHERE id = @Id;
                """,
                new
                {
                    Id = id.ToString("D"),
                    RolledBackAt = rolledBackAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                },
                cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    public async Task<UndoRecord?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var row = await connection.QuerySingleOrDefaultAsync<UndoRow>(
            new CommandDefinition(
                """
                SELECT id AS Id,
                       batch_id AS BatchId,
                       device_identity AS DeviceIdentity,
                       device_serial AS DeviceSerial,
                       action_kind AS ActionKind,
                       target AS Target,
                       previous_state AS PreviousState,
                       applied_state AS AppliedState,
                       notes AS Notes,
                       recorded_at AS RecordedAt,
                       rolled_back_at AS RolledBackAt
                FROM undo_records
                WHERE id = @Id;
                """,
                new { Id = id.ToString("D") },
                cancellationToken: cancellationToken)).ConfigureAwait(false);

        return row is null ? null : Map(row);
    }

    public async Task<IReadOnlyList<UndoRecord>> GetRecentAsync(
        string? deviceIdentity = null,
        int limit = 100,
        CancellationToken cancellationToken = default)
    {
        var boundedLimit = Math.Clamp(limit, 1, 500);
        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var rows = await connection.QueryAsync<UndoRow>(
            new CommandDefinition(
                """
                SELECT id AS Id,
                       batch_id AS BatchId,
                       device_identity AS DeviceIdentity,
                       device_serial AS DeviceSerial,
                       action_kind AS ActionKind,
                       target AS Target,
                       previous_state AS PreviousState,
                       applied_state AS AppliedState,
                       notes AS Notes,
                       recorded_at AS RecordedAt,
                       rolled_back_at AS RolledBackAt
                FROM undo_records
                WHERE (@DeviceIdentity IS NULL OR device_identity = @DeviceIdentity)
                ORDER BY recorded_at DESC
                LIMIT @Limit;
                """,
                new { DeviceIdentity = deviceIdentity, Limit = boundedLimit },
                cancellationToken: cancellationToken)).ConfigureAwait(false);

        return rows.Select(Map).ToArray();
    }

    private static UndoRecord Map(UndoRow row) => new()
    {
        Id = Guid.Parse(row.Id),
        BatchId = string.IsNullOrWhiteSpace(row.BatchId) ? null : Guid.Parse(row.BatchId),
        DeviceIdentity = row.DeviceIdentity,
        DeviceSerial = row.DeviceSerial,
        ActionKind = Enum.TryParse<UndoActionKind>(row.ActionKind, ignoreCase: true, out var kind)
            ? kind
            : UndoActionKind.DisablePackage,
        Target = row.Target,
        PreviousState = row.PreviousState,
        AppliedState = row.AppliedState,
        Notes = row.Notes,
        RecordedAt = DateTimeOffset.Parse(row.RecordedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
        RolledBackAt = string.IsNullOrWhiteSpace(row.RolledBackAt)
            ? null
            : DateTimeOffset.Parse(row.RolledBackAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
    };

    private sealed class UndoRow
    {
        public string Id { get; set; } = string.Empty;
        public string? BatchId { get; set; }
        public string DeviceIdentity { get; set; } = string.Empty;
        public string DeviceSerial { get; set; } = string.Empty;
        public string ActionKind { get; set; } = string.Empty;
        public string Target { get; set; } = string.Empty;
        public string PreviousState { get; set; } = string.Empty;
        public string AppliedState { get; set; } = string.Empty;
        public string? Notes { get; set; }
        public string RecordedAt { get; set; } = string.Empty;
        public string? RolledBackAt { get; set; }
    }
}
