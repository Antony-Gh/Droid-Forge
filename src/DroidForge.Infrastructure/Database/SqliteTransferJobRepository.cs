using System.Globalization;
using Dapper;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;

namespace DroidForge.Infrastructure.Database;

/// <summary>Transactional SQLite implementation of <see cref="ITransferJobRepository"/> backed by <c>transfer_jobs</c>.</summary>
public sealed class SqliteTransferJobRepository(ISqliteConnectionFactory connectionFactory) : ITransferJobRepository
{
    public async Task<bool> SaveAsync(TransferJob job, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);

        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Conditional upsert: inserts new rows or updates ONLY rows that have not yet reached a terminal state,
            // guaranteeing that a late worker update can never overwrite a terminal Completed/Failed/Cancelled/Interrupted row.
            var affected = await connection.ExecuteAsync(
                new CommandDefinition(
                    """
                    INSERT INTO transfer_jobs (
                        id, device_serial, direction, source_path, destination_path,
                        total_bytes, transferred_bytes, state, error_message,
                        created_at, completed_at,
                        conflict_policy, integrity_status, local_sha256, expected_sha256,
                        operation_id, partial_file_state, updated_at)
                    VALUES (
                        @Id, @DeviceSerial, @Direction, @SourcePath, @DestinationPath,
                        @TotalBytes, @TransferredBytes, @State, @ErrorMessage,
                        @CreatedAt, @CompletedAt,
                        @ConflictPolicy, @IntegrityStatus, @LocalSha256, @ExpectedSha256,
                        @OperationId, @PartialFileState, @UpdatedAt)
                    ON CONFLICT(id) DO UPDATE SET
                        destination_path   = excluded.destination_path,
                        total_bytes        = excluded.total_bytes,
                        transferred_bytes  = excluded.transferred_bytes,
                        state              = excluded.state,
                        error_message      = excluded.error_message,
                        completed_at       = excluded.completed_at,
                        conflict_policy    = excluded.conflict_policy,
                        integrity_status   = excluded.integrity_status,
                        local_sha256       = excluded.local_sha256,
                        expected_sha256    = excluded.expected_sha256,
                        operation_id       = excluded.operation_id,
                        partial_file_state = excluded.partial_file_state,
                        updated_at         = excluded.updated_at
                    WHERE transfer_jobs.state NOT IN ('Completed', 'Failed', 'Cancelled', 'Interrupted');
                    """,
                    new
                    {
                        Id = job.Id.ToString("D"),
                        job.DeviceSerial,
                        Direction = job.Direction.ToString(),
                        job.SourcePath,
                        job.DestinationPath,
                        job.TotalBytes,
                        job.TransferredBytes,
                        State = job.State.ToString(),
                        job.ErrorMessage,
                        CreatedAt = job.CreatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                        CompletedAt = job.CompletedAt?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                        ConflictPolicy = job.ConflictPolicy.ToString(),
                        IntegrityStatus = job.IntegrityStatus.ToString(),
                        job.LocalSha256,
                        job.ExpectedSha256,
                        OperationId = job.OperationId?.ToString("D"),
                        job.PartialFileState,
                        UpdatedAt = (job.UpdatedAt ?? job.CreatedAt).UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                    },
                    transaction: tx,
                    cancellationToken: cancellationToken)).ConfigureAwait(false);

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return affected > 0;
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<bool> TryRequeueForRetryAsync(TransferJob retriedJob, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(retriedJob);

        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var affected = await connection.ExecuteAsync(
                new CommandDefinition(
                    """
                    UPDATE transfer_jobs
                    SET destination_path   = @DestinationPath,
                        total_bytes        = @TotalBytes,
                        transferred_bytes  = 0,
                        state              = 'Queued',
                        error_message      = NULL,
                        completed_at       = NULL,
                        conflict_policy    = @ConflictPolicy,
                        integrity_status   = 'None',
                        local_sha256       = NULL,
                        expected_sha256    = @ExpectedSha256,
                        operation_id       = NULL,
                        partial_file_state = @PartialFileState,
                        updated_at         = @UpdatedAt
                    WHERE id = @Id
                      AND state IN ('Failed', 'Cancelled', 'Interrupted');
                    """,
                    new
                    {
                        Id = retriedJob.Id.ToString("D"),
                        retriedJob.DestinationPath,
                        retriedJob.TotalBytes,
                        ConflictPolicy = retriedJob.ConflictPolicy.ToString(),
                        retriedJob.ExpectedSha256,
                        retriedJob.PartialFileState,
                        UpdatedAt = (retriedJob.UpdatedAt ?? retriedJob.CreatedAt).UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                    },
                    transaction: tx,
                    cancellationToken: cancellationToken)).ConfigureAwait(false);

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return affected > 0;
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<TransferJob?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var row = await connection.QuerySingleOrDefaultAsync<TransferJobRow>(
            new CommandDefinition(
                """
                SELECT id AS Id,
                       device_serial AS DeviceSerial,
                       direction AS Direction,
                       source_path AS SourcePath,
                       destination_path AS DestinationPath,
                       total_bytes AS TotalBytes,
                       transferred_bytes AS TransferredBytes,
                       state AS State,
                       error_message AS ErrorMessage,
                       created_at AS CreatedAt,
                       completed_at AS CompletedAt,
                       conflict_policy AS ConflictPolicy,
                       integrity_status AS IntegrityStatus,
                       local_sha256 AS LocalSha256,
                       expected_sha256 AS ExpectedSha256,
                       operation_id AS OperationId,
                       partial_file_state AS PartialFileState,
                       updated_at AS UpdatedAt
                FROM transfer_jobs
                WHERE id = @Id;
                """,
                new { Id = id.ToString("D") },
                cancellationToken: cancellationToken)).ConfigureAwait(false);

        return row is null ? null : Map(row);
    }

    public async Task<IReadOnlyList<TransferJob>> GetRecentAsync(int limit = 200, CancellationToken cancellationToken = default)
    {
        var clamped = Math.Clamp(limit, 1, 2000);
        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var rows = await connection.QueryAsync<TransferJobRow>(
            new CommandDefinition(
                """
                SELECT * FROM (
                    SELECT id AS Id,
                           device_serial AS DeviceSerial,
                           direction AS Direction,
                           source_path AS SourcePath,
                           destination_path AS DestinationPath,
                           total_bytes AS TotalBytes,
                           transferred_bytes AS TransferredBytes,
                           state AS State,
                           error_message AS ErrorMessage,
                           created_at AS CreatedAt,
                           completed_at AS CompletedAt,
                           conflict_policy AS ConflictPolicy,
                           integrity_status AS IntegrityStatus,
                           local_sha256 AS LocalSha256,
                           expected_sha256 AS ExpectedSha256,
                           operation_id AS OperationId,
                           partial_file_state AS PartialFileState,
                           updated_at AS UpdatedAt
                    FROM transfer_jobs
                    ORDER BY created_at DESC
                    LIMIT @Limit
                )
                ORDER BY CreatedAt ASC;
                """,
                new { Limit = clamped },
                cancellationToken: cancellationToken)).ConfigureAwait(false);

        return rows.Select(Map).ToArray();
    }

    public async Task<IReadOnlyList<TransferJob>> GetByStateAsync(TransferJobState state, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var rows = await connection.QueryAsync<TransferJobRow>(
            new CommandDefinition(
                """
                SELECT id AS Id,
                       device_serial AS DeviceSerial,
                       direction AS Direction,
                       source_path AS SourcePath,
                       destination_path AS DestinationPath,
                       total_bytes AS TotalBytes,
                       transferred_bytes AS TransferredBytes,
                       state AS State,
                       error_message AS ErrorMessage,
                       created_at AS CreatedAt,
                       completed_at AS CompletedAt,
                       conflict_policy AS ConflictPolicy,
                       integrity_status AS IntegrityStatus,
                       local_sha256 AS LocalSha256,
                       expected_sha256 AS ExpectedSha256,
                       operation_id AS OperationId,
                       partial_file_state AS PartialFileState,
                       updated_at AS UpdatedAt
                FROM transfer_jobs
                WHERE state = @State
                ORDER BY created_at ASC;
                """,
                new { State = state.ToString() },
                cancellationToken: cancellationToken)).ConfigureAwait(false);

        return rows.Select(Map).ToArray();
    }

    public async Task<int> MarkRunningAsInterruptedAsync(DateTimeOffset recoveredAt, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var affected = await connection.ExecuteAsync(
                new CommandDefinition(
                    """
                    UPDATE transfer_jobs
                    SET state = 'Interrupted',
                        error_message = COALESCE(error_message, 'Transfer was interrupted when DroidForge closed; retry to transfer cleanly.'),
                        partial_file_state = COALESCE(partial_file_state, 'Previous process ended mid-transfer; incomplete temporary part files are never promoted to final destinations.'),
                        completed_at = @Now,
                        updated_at = @Now
                    WHERE state = 'Running';
                    """,
                    new { Now = recoveredAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture) },
                    transaction: tx,
                    cancellationToken: cancellationToken)).ConfigureAwait(false);

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return affected;
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    public async Task UpdateInterruptedPartialFileStateAsync(Guid id, string partialFileState, DateTimeOffset updatedAt, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await connection.ExecuteAsync(
                new CommandDefinition(
                    """
                    UPDATE transfer_jobs
                    SET partial_file_state = @PartialFileState,
                        updated_at = @UpdatedAt
                    WHERE id = @Id AND state = 'Interrupted';
                    """,
                    new
                    {
                        Id = id.ToString("D"),
                        PartialFileState = partialFileState,
                        UpdatedAt = updatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                    },
                    transaction: tx,
                    cancellationToken: cancellationToken)).ConfigureAwait(false);

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<int> DeleteTerminalAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var affected = await connection.ExecuteAsync(
                new CommandDefinition(
                    """
                    DELETE FROM transfer_jobs
                    WHERE state IN ('Completed', 'Failed', 'Cancelled', 'Interrupted');
                    """,
                    transaction: tx,
                    cancellationToken: cancellationToken)).ConfigureAwait(false);

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return affected;
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private static TransferJob Map(TransferJobRow row) => new()
    {
        Id = Guid.Parse(row.Id),
        DeviceSerial = row.DeviceSerial,
        Direction = Enum.TryParse<TransferDirection>(row.Direction, out var dir) ? dir : TransferDirection.Download,
        SourcePath = row.SourcePath,
        DestinationPath = row.DestinationPath,
        TotalBytes = row.TotalBytes,
        TransferredBytes = row.TransferredBytes,
        State = Enum.TryParse<TransferJobState>(row.State, out var st) ? st : TransferJobState.Failed,
        ConflictPolicy = Enum.TryParse<TransferConflictPolicy>(row.ConflictPolicy, out var cp) ? cp : TransferConflictPolicy.Skip,
        IntegrityStatus = Enum.TryParse<TransferIntegrityStatus>(row.IntegrityStatus, out var integrity) ? integrity : TransferIntegrityStatus.None,
        LocalSha256 = row.LocalSha256,
        ExpectedSha256 = row.ExpectedSha256,
        OperationId = string.IsNullOrWhiteSpace(row.OperationId) ? null : Guid.Parse(row.OperationId),
        ErrorMessage = row.ErrorMessage,
        PartialFileState = row.PartialFileState,
        CreatedAt = ParseIso(row.CreatedAt),
        UpdatedAt = string.IsNullOrWhiteSpace(row.UpdatedAt) ? null : ParseIso(row.UpdatedAt),
        CompletedAt = string.IsNullOrWhiteSpace(row.CompletedAt) ? null : ParseIso(row.CompletedAt),
    };

    private static DateTimeOffset ParseIso(string raw) =>
        DateTimeOffset.Parse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private sealed class TransferJobRow
    {
        public string Id { get; set; } = string.Empty;
        public string DeviceSerial { get; set; } = string.Empty;
        public string Direction { get; set; } = string.Empty;
        public string SourcePath { get; set; } = string.Empty;
        public string DestinationPath { get; set; } = string.Empty;
        public long? TotalBytes { get; set; }
        public long TransferredBytes { get; set; }
        public string State { get; set; } = string.Empty;
        public string? ErrorMessage { get; set; }
        public string CreatedAt { get; set; } = string.Empty;
        public string? CompletedAt { get; set; }
        public string ConflictPolicy { get; set; } = string.Empty;
        public string IntegrityStatus { get; set; } = string.Empty;
        public string? LocalSha256 { get; set; }
        public string? ExpectedSha256 { get; set; }
        public string? OperationId { get; set; }
        public string? PartialFileState { get; set; }
        public string? UpdatedAt { get; set; }
    }
}
