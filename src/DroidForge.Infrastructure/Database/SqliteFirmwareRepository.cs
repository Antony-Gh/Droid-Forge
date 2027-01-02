using System.Globalization;
using Dapper;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;

namespace DroidForge.Infrastructure.Database;

/// <summary>SQLite/Dapper repository backed by <c>firmware_packages</c> and <c>firmware_history</c>.</summary>
public sealed class SqliteFirmwareRepository(ISqliteConnectionFactory connectionFactory) : IFirmwareRepository
{
    public async Task<IReadOnlyList<FirmwarePackageRecord>> GetAllPackagesAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var rows = await conn.QueryAsync<PackageRow>(
            new CommandDefinition(
                """
                SELECT id, manufacturer, model, hardware_variant, region, build_number,
                       archive_path, size_bytes, sha256, imported_at
                FROM firmware_packages
                ORDER BY imported_at DESC;
                """,
                cancellationToken: cancellationToken)).ConfigureAwait(false);

        return rows.Select(MapPackage).ToList();
    }

    public async Task<FirmwarePackageRecord?> GetPackageByIdAsync(string packageId, CancellationToken cancellationToken = default)
    {
        await using var conn = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var row = await conn.QuerySingleOrDefaultAsync<PackageRow>(
            new CommandDefinition(
                """
                SELECT id, manufacturer, model, hardware_variant, region, build_number,
                       archive_path, size_bytes, sha256, imported_at
                FROM firmware_packages
                WHERE id = @Id;
                """,
                new { Id = packageId },
                cancellationToken: cancellationToken)).ConfigureAwait(false);

        return row is null ? null : MapPackage(row);
    }

    public async Task UpsertPackageAsync(FirmwarePackageRecord package, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        await using var conn = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await conn.ExecuteAsync(
            new CommandDefinition(
                """
                INSERT INTO firmware_packages (
                    id, manufacturer, model, hardware_variant, region, build_number,
                    archive_path, size_bytes, sha256, imported_at)
                VALUES (
                    @Id, @Manufacturer, @Model, @HardwareVariant, @Region, @BuildNumber,
                    @ArchivePath, @SizeBytes, @Sha256, @ImportedAt)
                ON CONFLICT(id) DO UPDATE SET
                    manufacturer = excluded.manufacturer,
                    model = excluded.model,
                    hardware_variant = excluded.hardware_variant,
                    region = excluded.region,
                    build_number = excluded.build_number,
                    archive_path = excluded.archive_path,
                    size_bytes = excluded.size_bytes,
                    sha256 = excluded.sha256,
                    imported_at = excluded.imported_at;
                """,
                new
                {
                    package.Id,
                    package.Manufacturer,
                    package.Model,
                    package.HardwareVariant,
                    package.Region,
                    package.BuildNumber,
                    package.ArchivePath,
                    package.SizeBytes,
                    package.Sha256,
                    ImportedAt = package.ImportedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                },
                cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    public async Task DeletePackageAsync(string packageId, CancellationToken cancellationToken = default)
    {
        await using var conn = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await conn.ExecuteAsync(
            new CommandDefinition("DELETE FROM firmware_history WHERE package_id = @Id;", new { Id = packageId }, transaction: tx, cancellationToken: cancellationToken)).ConfigureAwait(false);
        await conn.ExecuteAsync(
            new CommandDefinition("DELETE FROM firmware_packages WHERE id = @Id;", new { Id = packageId }, transaction: tx, cancellationToken: cancellationToken)).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<FirmwareHistoryEntry>> GetHistoryAsync(string? packageId = null, int limit = 100, CancellationToken cancellationToken = default)
    {
        await using var conn = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var sql = string.IsNullOrWhiteSpace(packageId)
            ? "SELECT id, package_id, device_serial, action, outcome, recorded_at FROM firmware_history ORDER BY recorded_at DESC LIMIT @Limit;"
            : "SELECT id, package_id, device_serial, action, outcome, recorded_at FROM firmware_history WHERE package_id = @PackageId ORDER BY recorded_at DESC LIMIT @Limit;";

        var rows = await conn.QueryAsync<HistoryRow>(
            new CommandDefinition(sql, new { PackageId = packageId, Limit = Math.Clamp(limit, 1, 500) }, cancellationToken: cancellationToken)).ConfigureAwait(false);

        return rows.Select(r => new FirmwareHistoryEntry(
            r.id,
            r.package_id,
            r.device_serial,
            r.action,
            r.outcome,
            DateTimeOffset.TryParse(r.recorded_at, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt) ? dt : DateTimeOffset.UtcNow)).ToList();
    }

    public async Task RecordHistoryAsync(FirmwareHistoryEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        await using var conn = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await conn.ExecuteAsync(
            new CommandDefinition(
                """
                INSERT INTO firmware_history (id, package_id, device_serial, action, outcome, recorded_at)
                VALUES (@Id, @PackageId, @DeviceSerial, @Action, @Outcome, @RecordedAt);
                """,
                new
                {
                    entry.Id,
                    entry.PackageId,
                    entry.DeviceSerial,
                    entry.Action,
                    entry.Outcome,
                    RecordedAt = entry.RecordedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                },
                cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    private static FirmwarePackageRecord MapPackage(PackageRow r) => new(
        r.id,
        r.manufacturer,
        r.model,
        r.hardware_variant,
        r.region,
        r.build_number,
        r.archive_path,
        r.size_bytes,
        r.sha256,
        DateTimeOffset.TryParse(r.imported_at, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt) ? dt : DateTimeOffset.UtcNow);

    private sealed class PackageRow
    {
        public string id { get; set; } = string.Empty;
        public string manufacturer { get; set; } = string.Empty;
        public string model { get; set; } = string.Empty;
        public string? hardware_variant { get; set; }
        public string? region { get; set; }
        public string build_number { get; set; } = string.Empty;
        public string archive_path { get; set; } = string.Empty;
        public long size_bytes { get; set; }
        public string sha256 { get; set; } = string.Empty;
        public string imported_at { get; set; } = string.Empty;
    }

    private sealed class HistoryRow
    {
        public string id { get; set; } = string.Empty;
        public string package_id { get; set; } = string.Empty;
        public string device_serial { get; set; } = string.Empty;
        public string action { get; set; } = string.Empty;
        public string outcome { get; set; } = string.Empty;
        public string recorded_at { get; set; } = string.Empty;
    }
}
