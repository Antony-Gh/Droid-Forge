using System.Globalization;
using Dapper;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Results;

namespace DroidForge.Infrastructure.Database;

public sealed class SqliteOperationRepository(ISqliteConnectionFactory connectionFactory) : IOperationRepository
{
    public async Task SaveAsync(OperationRecord operation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);

        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        const string upsertOperationSql = """
            INSERT INTO operations (
                id, name, category, risk, device_serial, state, progress, status_message,
                created_at, started_at, ended_at, error_code, error_message, error_details, cancellation_requested
            )
            VALUES (
                @Id, @Name, @Category, @Risk, @DeviceSerial, @State, @Progress, @StatusMessage,
                @CreatedAt, @StartedAt, @EndedAt, @ErrorCode, @ErrorMessage, @ErrorDetails, @CancellationRequested
            )
            ON CONFLICT(id) DO UPDATE SET
                state                  = excluded.state,
                progress               = excluded.progress,
                status_message         = excluded.status_message,
                started_at             = excluded.started_at,
                ended_at               = excluded.ended_at,
                error_code             = excluded.error_code,
                error_message          = excluded.error_message,
                error_details          = excluded.error_details,
                cancellation_requested = excluded.cancellation_requested;
            """;

        var opId = operation.Id.ToString("D");
        await connection.ExecuteAsync(
            new CommandDefinition(
                upsertOperationSql,
                new
                {
                    Id = opId,
                    operation.Name,
                    Category = operation.Category.ToString(),
                    Risk = operation.Risk.ToString(),
                    operation.DeviceSerial,
                    State = operation.State.ToString(),
                    operation.Progress,
                    operation.StatusMessage,
                    CreatedAt = operation.CreatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                    StartedAt = operation.StartedAt?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                    EndedAt = operation.EndedAt?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                    ErrorCode = operation.Error?.Code.ToString(),
                    ErrorMessage = operation.Error?.Message,
                    ErrorDetails = operation.Error?.TechnicalDetails,
                    CancellationRequested = operation.CancellationRequested ? 1 : 0,
                },
                transaction: transaction,
                cancellationToken: cancellationToken)).ConfigureAwait(false);

        var existingCount = await connection.ExecuteScalarAsync<int>(
            new CommandDefinition(
                "SELECT COUNT(1) FROM operation_logs WHERE operation_id = @OpId;",
                new { OpId = opId },
                transaction: transaction,
                cancellationToken: cancellationToken)).ConfigureAwait(false);

        if (existingCount < operation.Log.Count)
        {
            var newEntries = new List<object>(operation.Log.Count - existingCount);
            for (var i = existingCount; i < operation.Log.Count; i++)
            {
                var entry = operation.Log[i];
                newEntries.Add(new
                {
                    OpId = opId,
                    Seq = i,
                    Timestamp = entry.Timestamp.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                    Level = entry.Level.ToString(),
                    entry.Message,
                });
            }

            await connection.ExecuteAsync(
                new CommandDefinition(
                    """
                    INSERT INTO operation_logs (operation_id, seq, timestamp, level, message)
                    VALUES (@OpId, @Seq, @Timestamp, @Level, @Message);
                    """,
                    newEntries,
                    transaction: transaction,
                    cancellationToken: cancellationToken)).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<OperationRecord>> GetRecentAsync(int limit, CancellationToken cancellationToken = default)
    {
        var safeLimit = Math.Clamp(limit, 1, 1000);
        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        var rows = (await connection.QueryAsync<OperationRow>(
            new CommandDefinition(
                """
                SELECT id AS Id,
                       name AS Name,
                       category AS Category,
                       risk AS Risk,
                       device_serial AS DeviceSerial,
                       state AS State,
                       progress AS Progress,
                       status_message AS StatusMessage,
                       created_at AS CreatedAt,
                       started_at AS StartedAt,
                       ended_at AS EndedAt,
                       error_code AS ErrorCode,
                       error_message AS ErrorMessage,
                       error_details AS ErrorDetails,
                       cancellation_requested AS CancellationRequested
                FROM operations
                ORDER BY created_at DESC
                LIMIT @Limit;
                """,
                new { Limit = safeLimit },
                cancellationToken: cancellationToken)).ConfigureAwait(false)).ToArray();

        if (rows.Length == 0)
        {
            return [];
        }

        var ids = rows.Select(r => r.Id).ToArray();
        var logRows = await connection.QueryAsync<LogRow>(
            new CommandDefinition(
                """
                SELECT operation_id AS OperationId,
                       seq AS Seq,
                       timestamp AS Timestamp,
                       level AS Level,
                       message AS Message
                FROM operation_logs
                WHERE operation_id IN @Ids
                ORDER BY operation_id, seq;
                """,
                new { Ids = ids },
                cancellationToken: cancellationToken)).ConfigureAwait(false);

        var logsByOp = logRows
            .GroupBy(l => l.OperationId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<OperationLogEntry>)g.Select(MapLog).ToArray(), StringComparer.Ordinal);

        return rows.Select(r => MapOperation(r, logsByOp.GetValueOrDefault(r.Id) ?? [])).ToArray();
    }

    public async Task<OperationRecord?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var opId = id.ToString("D");
        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        var row = await connection.QuerySingleOrDefaultAsync<OperationRow>(
            new CommandDefinition(
                """
                SELECT id AS Id,
                       name AS Name,
                       category AS Category,
                       risk AS Risk,
                       device_serial AS DeviceSerial,
                       state AS State,
                       progress AS Progress,
                       status_message AS StatusMessage,
                       created_at AS CreatedAt,
                       started_at AS StartedAt,
                       ended_at AS EndedAt,
                       error_code AS ErrorCode,
                       error_message AS ErrorMessage,
                       error_details AS ErrorDetails,
                       cancellation_requested AS CancellationRequested
                FROM operations
                WHERE id = @Id;
                """,
                new { Id = opId },
                cancellationToken: cancellationToken)).ConfigureAwait(false);

        if (row is null)
        {
            return null;
        }

        var logRows = await connection.QueryAsync<LogRow>(
            new CommandDefinition(
                """
                SELECT operation_id AS OperationId, seq AS Seq, timestamp AS Timestamp, level AS Level, message AS Message
                FROM operation_logs
                WHERE operation_id = @Id
                ORDER BY seq;
                """,
                new { Id = opId },
                cancellationToken: cancellationToken)).ConfigureAwait(false);

        return MapOperation(row, logRows.Select(MapLog).ToArray());
    }

    public async Task<int> MarkInterruptedAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await connection.ExecuteAsync(
            new CommandDefinition(
                """
                UPDATE operations
                SET state = 'Failed',
                    ended_at = @EndedAt,
                    status_message = 'Interrupted by unexpected application exit.',
                    error_code = 'Unexpected',
                    error_message = 'Operation was interrupted before completion.'
                WHERE state NOT IN ('Completed', 'Failed', 'Cancelled');
                """,
                new { EndedAt = now.UtcDateTime.ToString("O", CultureInfo.InvariantCulture) },
                cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    public async Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await connection.ExecuteAsync(
            new CommandDefinition(
                "DELETE FROM operations WHERE created_at < @Cutoff AND state IN ('Completed', 'Failed', 'Cancelled');",
                new { Cutoff = cutoff.UtcDateTime.ToString("O", CultureInfo.InvariantCulture) },
                cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    public async Task<int> DeleteAllAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await connection.ExecuteAsync(
            new CommandDefinition(
                "DELETE FROM operations WHERE state IN ('Completed', 'Failed', 'Cancelled');",
                cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    private static OperationRecord MapOperation(OperationRow row, IReadOnlyList<OperationLogEntry> logs)
    {
        ErrorInfo? error = null;
        if (!string.IsNullOrWhiteSpace(row.ErrorMessage))
        {
            var code = Enum.TryParse<ErrorCode>(row.ErrorCode, true, out var parsedCode)
                ? parsedCode
                : ErrorCode.Unexpected;
            error = new ErrorInfo(code, row.ErrorMessage, row.ErrorDetails);
        }

        return new OperationRecord
        {
            Id = Guid.Parse(row.Id),
            Name = row.Name,
            Category = Enum.TryParse<OperationCategory>(row.Category, true, out var cat) ? cat : OperationCategory.Diagnostics,
            Risk = Enum.TryParse<RiskLevel>(row.Risk, true, out var risk) ? risk : RiskLevel.None,
            DeviceSerial = row.DeviceSerial,
            State = Enum.TryParse<OperationState>(row.State, true, out var st) ? st : OperationState.Failed,
            Progress = row.Progress,
            StatusMessage = row.StatusMessage,
            CreatedAt = ParseTimestamp(row.CreatedAt),
            StartedAt = row.StartedAt is null ? null : ParseTimestamp(row.StartedAt),
            EndedAt = row.EndedAt is null ? null : ParseTimestamp(row.EndedAt),
            Error = error,
            CancellationRequested = row.CancellationRequested != 0,
            Log = logs,
        };
    }

    private static OperationLogEntry MapLog(LogRow row) =>
        new(
            ParseTimestamp(row.Timestamp),
            Enum.TryParse<OperationLogLevel>(row.Level, true, out var lv) ? lv : OperationLogLevel.Information,
            row.Message);

    private static DateTimeOffset ParseTimestamp(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private sealed class OperationRow
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty;
        public string Risk { get; set; } = string.Empty;
        public string? DeviceSerial { get; set; }
        public string State { get; set; } = string.Empty;
        public double? Progress { get; set; }
        public string? StatusMessage { get; set; }
        public string CreatedAt { get; set; } = string.Empty;
        public string? StartedAt { get; set; }
        public string? EndedAt { get; set; }
        public string? ErrorCode { get; set; }
        public string? ErrorMessage { get; set; }
        public string? ErrorDetails { get; set; }
        public int CancellationRequested { get; set; }
    }

    private sealed class LogRow
    {
        public string OperationId { get; set; } = string.Empty;
        public int Seq { get; set; }
        public string Timestamp { get; set; } = string.Empty;
        public string Level { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
    }
}
