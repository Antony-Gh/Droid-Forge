using System.Globalization;
using System.Text.Json;
using Dapper;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;

namespace DroidForge.Infrastructure.Database;

/// <summary>SQLite/Dapper repository backed by the <c>diagnostic_reports</c> table.</summary>
public sealed class SqliteDiagnosticReportRepository(ISqliteConnectionFactory connectionFactory) : IDiagnosticReportRepository
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public async Task<IReadOnlyList<DeviceHealthReport>> GetRecentAsync(int limit = 50, CancellationToken cancellationToken = default)
    {
        await using var conn = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var rows = await conn.QueryAsync<DiagnosticReportRow>(
            new CommandDefinition(
                """
                SELECT id, device_serial, summary_json, created_at
                FROM diagnostic_reports
                ORDER BY created_at DESC
                LIMIT @Limit;
                """,
                new { Limit = Math.Clamp(limit, 1, 200) },
                cancellationToken: cancellationToken)).ConfigureAwait(false);

        var list = new List<DeviceHealthReport>();
        foreach (var row in rows)
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<DeviceHealthReport>(row.summary_json, JsonOptions);
                if (parsed is not null)
                {
                    list.Add(parsed);
                }
            }
            catch
            {
            }
        }

        return list;
    }

    public async Task SaveAsync(DeviceHealthReport report, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        var json = JsonSerializer.Serialize(report, JsonOptions);

        await using var conn = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await conn.ExecuteAsync(
            new CommandDefinition(
                """
                INSERT INTO diagnostic_reports (id, device_serial, summary_json, created_at)
                VALUES (@Id, @DeviceSerial, @SummaryJson, @CreatedAt)
                ON CONFLICT(id) DO UPDATE SET
                    device_serial = excluded.device_serial,
                    summary_json = excluded.summary_json,
                    created_at = excluded.created_at;
                """,
                new
                {
                    report.Id,
                    report.DeviceSerial,
                    SummaryJson = json,
                    CreatedAt = report.CreatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                },
                cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string reportId, CancellationToken cancellationToken = default)
    {
        await using var conn = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await conn.ExecuteAsync(
            new CommandDefinition(
                "DELETE FROM diagnostic_reports WHERE id = @Id;",
                new { Id = reportId },
                cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    private sealed class DiagnosticReportRow
    {
        public string id { get; set; } = string.Empty;
        public string? device_serial { get; set; }
        public string summary_json { get; set; } = string.Empty;
        public string created_at { get; set; } = string.Empty;
    }
}
