using System.Collections.Concurrent;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using Microsoft.Extensions.Logging;

namespace DroidForge.Application.Operations;

/// <summary>Thread-safe implementation of <see cref="IOperationEngine"/> with serialized, awaited SQLite persistence.</summary>
public sealed class OperationEngine : IOperationEngine, IDisposable
{
    public const int MaxInMemoryOperations = 200;

    private readonly IOperationRepository _repository;
    private readonly IConfirmationService _confirmationService;
    private readonly DeviceLockManager _lockManager;
    private readonly ILogger<OperationEngine> _logger;
    private readonly TimeProvider _timeProvider;

    private readonly Lock _listLock = new();
    private readonly SemaphoreSlim _persistenceGate = new(1, 1);
    private readonly List<OperationRecord> _operations = [];
    private readonly ConcurrentDictionary<Guid, ActiveCancellationEntry> _activeCancellations = new();

    private sealed class ActiveCancellationEntry(CancellationTokenSource cts)
    {
        public CancellationTokenSource Cts { get; } = cts;
        private int _requested;
        public bool IsRequested => Volatile.Read(ref _requested) != 0;
        public void MarkRequested() => Volatile.Write(ref _requested, 1);
    }

    private int _persistenceFailureCount;
    private OperationPersistenceFailure? _lastPersistenceFailure;

    public OperationEngine(
        IOperationRepository repository,
        IConfirmationService confirmationService,
        DeviceLockManager lockManager,
        ILogger<OperationEngine> logger,
        TimeProvider? timeProvider = null)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _confirmationService = confirmationService ?? throw new ArgumentNullException(nameof(confirmationService));
        _lockManager = lockManager ?? throw new ArgumentNullException(nameof(lockManager));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public IReadOnlyList<OperationRecord> Operations
    {
        get
        {
            lock (_listLock)
            {
                return _operations.ToArray();
            }
        }
    }

    public int PersistenceFailureCount => Volatile.Read(ref _persistenceFailureCount);

    public OperationPersistenceFailure? LastPersistenceFailure
    {
        get
        {
            lock (_listLock)
            {
                return _lastPersistenceFailure;
            }
        }
    }

    public event EventHandler<OperationRecord>? OperationUpdated;

    public event EventHandler? HistoryCleared;

    public event EventHandler<OperationPersistenceFailure>? PersistenceFailed;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _persistenceGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var interrupted = await _repository.MarkInterruptedAsync(_timeProvider.GetUtcNow(), cancellationToken).ConfigureAwait(false);
            if (interrupted > 0)
            {
                _logger.LogWarning("Marked {InterruptedCount} unfinished operations from a previous session as failed.", interrupted);
            }

            var recent = await _repository.GetRecentAsync(MaxInMemoryOperations, cancellationToken).ConfigureAwait(false);
            lock (_listLock)
            {
                _operations.Clear();
                _operations.AddRange(recent);
            }
        }
        catch (Exception ex)
        {
            RecordPersistenceFailure(Guid.Empty, OperationState.Created, ex);
        }
        finally
        {
            _persistenceGate.Release();
        }
    }

    public async Task<(OperationRecord Record, Result Outcome)> RunAsync(
        OperationDefinition definition,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(definition);

        var typed = new OperationDefinition<bool>
        {
            Name = definition.Name,
            Category = definition.Category,
            Risk = definition.Risk,
            DeviceSerial = definition.DeviceSerial,
            LockMode = definition.LockMode,
            Timeout = definition.Timeout,
            Confirmation = definition.Confirmation,
            ValidateAsync = definition.ValidateAsync,
            ExecuteAsync = async ctx =>
            {
                var res = await definition.ExecuteAsync(ctx).ConfigureAwait(false);
                return res.IsSuccess ? Result<bool>.Success(true) : Result<bool>.Failure(res.Error);
            },
            VerifyAsync = definition.VerifyAsync is null
                ? null
                : (ctx, _) => definition.VerifyAsync(ctx),
        };

        var (record, outcome) = await RunAsync(typed, cancellationToken).ConfigureAwait(false);
        return (record, outcome.ToResult());
    }

    public async Task<(OperationRecord Record, Result<T> Outcome)> RunAsync<T>(
        OperationDefinition<T> definition,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(definition);

        var id = Guid.NewGuid();
        var now = _timeProvider.GetUtcNow();
        var logs = new List<OperationLogEntry>
        {
            new(now, OperationLogLevel.Information, $"Operation '{definition.Name}' created."),
        };

        var record = new OperationRecord
        {
            Id = id,
            Name = definition.Name,
            Category = definition.Category,
            Risk = definition.Risk,
            DeviceSerial = definition.DeviceSerial,
            State = OperationState.Created,
            StatusMessage = "Created",
            CreatedAt = now,
            Log = logs.ToArray(),
        };

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (definition.Timeout is { } timeout && timeout > TimeSpan.Zero)
        {
            linkedCts.CancelAfter(timeout);
        }

        var cancelEntry = new ActiveCancellationEntry(linkedCts);
        _activeCancellations[id] = cancelEntry;
        var timedOutFlag = false;

        record = await PublishAndPersistAsync(record, logs).ConfigureAwait(false);
        _logger.LogInformation(
            "Operation {OperationId} ({OperationName}, Category={Category}, Risk={Risk}, Device={MaskedDevice}) created.",
            id,
            definition.Name,
            definition.Category,
            definition.Risk,
            SerialMasker.Mask(definition.DeviceSerial));

        IDisposable? deviceLock = null;
        try
        {
            // 1. VALIDATING
            record = Transition(record, logs, OperationState.Validating, "Validating prerequisites...");
            record = await PublishAndPersistAsync(record, logs).ConfigureAwait(false);

            if (definition.DeviceSerial is not null && !DeviceSerial.IsValid(definition.DeviceSerial))
            {
                var invalidSerial = new ErrorInfo(ErrorCode.InvalidArgument, "Target device serial is invalid.");
                record = Fail(record, logs, invalidSerial);
                record = await PublishAndPersistAsync(record, logs).ConfigureAwait(false);
                return (record, Result<T>.Failure(invalidSerial));
            }

            if (!_lockManager.TryAcquire(definition.DeviceSerial, definition.LockMode, out deviceLock))
            {
                var conflict = new ErrorInfo(
                    ErrorCode.OperationConflict,
                    "Another incompatible operation is currently running on the selected device.");
                record = Fail(record, logs, conflict);
                record = await PublishAndPersistAsync(record, logs).ConfigureAwait(false);
                return (record, Result<T>.Failure(conflict));
            }

            if (definition.ValidateAsync is not null)
            {
                var validation = await definition.ValidateAsync(linkedCts.Token).ConfigureAwait(false);
                if (!validation.IsSuccess)
                {
                    record = Fail(record, logs, validation.Error);
                    record = await PublishAndPersistAsync(record, logs).ConfigureAwait(false);
                    return (record, Result<T>.Failure(validation.Error));
                }
            }

            // 2. WAITING_FOR_CONFIRMATION (required when Confirmation is supplied or Risk >= Medium)
            var confirmationRequest = definition.Confirmation ?? (definition.Risk >= RiskLevel.Medium
                ? new Core.Models.ConfirmationRequest
                {
                    Title = $"Confirm {definition.Name}",
                    Message = $"Proceed with '{definition.Name}'?",
                    Risk = definition.Risk,
                    DataLossPossible = definition.Risk >= RiskLevel.High,
                    DeviceSerial = definition.DeviceSerial,
                }
                : null);

            if (confirmationRequest is not null)
            {
                record = Transition(record, logs, OperationState.WaitingForConfirmation, "Waiting for user confirmation...");
                record = await PublishAndPersistAsync(record, logs).ConfigureAwait(false);

                var confirmed = await _confirmationService.ConfirmAsync(confirmationRequest, linkedCts.Token).ConfigureAwait(false);
                if (!confirmed)
                {
                    lock (_listLock)
                    {
                        AppendLog(logs, OperationLogLevel.Warning, "Operation cancelled: user declined confirmation.");
                    }

                    record = Transition(record, logs, OperationState.Cancelled, "Cancelled by user", ended: true);
                    record = await PublishAndPersistAsync(record, logs).ConfigureAwait(false);
                    return (record, Result<T>.Failure(ErrorCode.ConfirmationDeclined, "Operation was cancelled by the user."));
                }

                lock (_listLock)
                {
                    AppendLog(logs, OperationLogLevel.Information, "User explicitly confirmed the operation.");
                }
            }

            // 3. RUNNING
            var startTime = _timeProvider.GetUtcNow();
            record = Transition(record with { StartedAt = startTime }, logs, OperationState.Running, "Running...");
            record = await PublishAndPersistAsync(record, logs).ConfigureAwait(false);

            var context = new OperationContext(
                id,
                linkedCts.Token,
                (pct, msg) =>
                {
                    lock (_listLock)
                    {
                        record = record with
                        {
                            Progress = pct is null ? record.Progress : Math.Clamp(pct.Value, 0.0, 100.0),
                            StatusMessage = msg ?? record.StatusMessage,
                            Log = logs.ToArray(),
                        };
                    }

                    PublishInMemory(record);
                },
                (level, message) =>
                {
                    lock (_listLock)
                    {
                        AppendLog(logs, level, message);
                        record = record with { Log = logs.ToArray() };
                    }

                    PublishInMemory(record);
                });

            var execution = await definition.ExecuteAsync(context).ConfigureAwait(false);
            if (!execution.IsSuccess)
            {
                if (execution.Error.Code == ErrorCode.Cancelled || linkedCts.IsCancellationRequested && !IsTimeout(definition.Timeout, startTime))
                {
                    record = Cancel(record, logs, "Operation cancelled.");
                    record = await PublishAndPersistAsync(record, logs).ConfigureAwait(false);
                    return (record, Result<T>.Failure(ErrorCode.Cancelled, "Operation was cancelled."));
                }

                record = Fail(record, logs, execution.Error);
                record = await PublishAndPersistAsync(record, logs).ConfigureAwait(false);
                return (record, execution);
            }

            // 4. VERIFYING
            if (definition.VerifyAsync is not null)
            {
                record = Transition(record, logs, OperationState.Verifying, "Verifying operation outcome...");
                record = await PublishAndPersistAsync(record, logs).ConfigureAwait(false);

                var verification = await definition.VerifyAsync(context, execution.Value).ConfigureAwait(false);
                if (!verification.IsSuccess)
                {
                    record = Fail(record, logs, verification.Error);
                    record = await PublishAndPersistAsync(record, logs).ConfigureAwait(false);
                    return (record, Result<T>.Failure(verification.Error));
                }
            }

            // 5. COMPLETED
            lock (_listLock)
            {
                AppendLog(logs, OperationLogLevel.Information, "Operation completed successfully.");
            }

            record = Transition(
                record with { Progress = 100.0 },
                logs,
                OperationState.Completed,
                "Completed",
                ended: true);
            record = await PublishAndPersistAsync(record, logs).ConfigureAwait(false);

            _logger.LogInformation(
                "Operation {OperationId} ({OperationName}) completed in {DurationMs} ms.",
                id,
                definition.Name,
                record.Duration?.TotalMilliseconds ?? 0);

            return (record, execution);
        }
        catch (OperationCanceledException)
        {
            timedOutFlag = !cancellationToken.IsCancellationRequested
                && !cancelEntry.IsRequested
                && !record.CancellationRequested
                && definition.Timeout is not null;

            if (timedOutFlag)
            {
                var timeoutError = new ErrorInfo(
                    ErrorCode.Timeout,
                    $"Operation '{definition.Name}' timed out after {definition.Timeout!.Value.TotalSeconds:0.#}s.");
                record = Fail(record, logs, timeoutError);
                record = await PublishAndPersistAsync(record, logs).ConfigureAwait(false);
                return (record, Result<T>.Failure(timeoutError));
            }

            record = Cancel(record, logs, "Operation was cancelled.");
            record = await PublishAndPersistAsync(record, logs).ConfigureAwait(false);
            return (record, Result<T>.Failure(ErrorCode.Cancelled, "Operation was cancelled."));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled exception during operation {OperationId} ({OperationName}).", id, definition.Name);
            var unexpected = ErrorInfo.From(ex, ErrorCode.Unexpected, $"Operation '{definition.Name}' failed unexpectedly.");
            record = Fail(record, logs, unexpected);
            record = await PublishAndPersistAsync(record, logs).ConfigureAwait(false);
            return (record, Result<T>.Failure(unexpected));
        }
        finally
        {
            _activeCancellations.TryRemove(id, out _);
            deviceLock?.Dispose();
        }
    }

    public bool CancelOperation(Guid operationId)
    {
        if (!_activeCancellations.TryGetValue(operationId, out var entry))
        {
            return false;
        }

        entry.MarkRequested();
        lock (_listLock)
        {
            var idx = _operations.FindIndex(o => o.Id == operationId);
            if (idx >= 0 && !_operations[idx].IsTerminal)
            {
                _operations[idx] = _operations[idx] with { CancellationRequested = true };
                OperationUpdated?.Invoke(this, _operations[idx]);
            }
        }

        try
        {
            entry.Cts.Cancel();
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    public async Task ClearHistoryAsync(CancellationToken cancellationToken = default)
    {
        await _persistenceGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _repository.DeleteAllAsync(cancellationToken).ConfigureAwait(false);
            lock (_listLock)
            {
                _operations.RemoveAll(o => o.IsTerminal);
            }

            HistoryCleared?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _persistenceGate.Release();
        }
    }

    public void Dispose() => _persistenceGate.Dispose();

    private bool IsTimeout(TimeSpan? timeout, DateTimeOffset startedAt) =>
        timeout is { } limit && (_timeProvider.GetUtcNow() - startedAt) >= limit;

    private OperationRecord Transition(
        OperationRecord current,
        List<OperationLogEntry> logs,
        OperationState next,
        string statusMessage,
        bool ended = false)
    {
        if (!OperationStateMachine.CanTransition(current.State, next))
        {
            throw new InvalidOperationException($"Invalid operation state transition from {current.State} to {next}.");
        }

        lock (_listLock)
        {
            return current with
            {
                State = next,
                StatusMessage = statusMessage,
                EndedAt = ended ? _timeProvider.GetUtcNow() : current.EndedAt,
                Log = logs.ToArray(),
            };
        }
    }

    private OperationRecord Fail(OperationRecord current, List<OperationLogEntry> logs, ErrorInfo error)
    {
        lock (_listLock)
        {
            AppendLog(logs, OperationLogLevel.Error, $"{error.Code}: {error.Message}");
        }

        _logger.LogWarning(
            "Operation {OperationId} ({OperationName}) failed with {ErrorCode}: {ErrorMessage}",
            current.Id,
            current.Name,
            error.Code,
            error.Message);

        return Transition(current with { Error = error }, logs, OperationState.Failed, error.Message, ended: true);
    }

    private OperationRecord Cancel(OperationRecord current, List<OperationLogEntry> logs, string message)
    {
        lock (_listLock)
        {
            AppendLog(logs, OperationLogLevel.Warning, message);
        }

        return Transition(current with { CancellationRequested = true }, logs, OperationState.Cancelled, message, ended: true);
    }

    private void AppendLog(List<OperationLogEntry> logs, OperationLogLevel level, string message)
    {
        logs.Add(new OperationLogEntry(_timeProvider.GetUtcNow(), level, message));
    }

    private void PublishInMemory(OperationRecord record)
    {
        lock (_listLock)
        {
            var idx = _operations.FindIndex(o => o.Id == record.Id);
            if (idx >= 0)
            {
                _operations[idx] = record;
            }
            else
            {
                _operations.Insert(0, record);
                if (_operations.Count > MaxInMemoryOperations)
                {
                    _operations.RemoveAt(_operations.Count - 1);
                }
            }
        }

        OperationUpdated?.Invoke(this, record);
    }

    /// <summary>
    /// Publishes <paramref name="record"/> to in-memory observers and persists it sequentially to durable storage.
    /// Guarantees strict chronological ordering of SQLite writes and surfaces persistence failures explicitly.
    /// </summary>
    private async Task<OperationRecord> PublishAndPersistAsync(OperationRecord record, List<OperationLogEntry> logs)
    {
        PublishInMemory(record);

        await _persistenceGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await _repository.SaveAsync(record, CancellationToken.None).ConfigureAwait(false);
            return record;
        }
        catch (Exception ex)
        {
            RecordPersistenceFailure(record.Id, record.State, ex);
            lock (_listLock)
            {
                AppendLog(logs, OperationLogLevel.Warning, $"Audit persistence warning ({record.State}): {ex.Message}");
                record = record with { Log = logs.ToArray() };
            }

            PublishInMemory(record);
            return record;
        }
        finally
        {
            _persistenceGate.Release();
        }
    }

    private void RecordPersistenceFailure(Guid operationId, OperationState attemptedState, Exception ex)
    {
        _logger.LogError(
            ex,
            "Failed to persist operation {OperationId} in state {State} to durable storage.",
            operationId,
            attemptedState);

        var failure = new OperationPersistenceFailure(
            operationId,
            attemptedState,
            ex.Message,
            _timeProvider.GetUtcNow());

        Interlocked.Increment(ref _persistenceFailureCount);
        lock (_listLock)
        {
            _lastPersistenceFailure = failure;
        }

        try
        {
            PersistenceFailed?.Invoke(this, failure);
        }
        catch (Exception subscriberEx)
        {
            _logger.LogWarning(subscriberEx, "PersistenceFailed subscriber threw an unhandled exception.");
        }
    }

    private sealed class OperationContext(
        Guid id,
        CancellationToken cancellationToken,
        Action<double?, string?> onProgress,
        Action<OperationLogLevel, string> onLog) : IOperationContext
    {
        public Guid OperationId { get; } = id;

        public CancellationToken CancellationToken { get; } = cancellationToken;

        public void ReportProgress(double? percent, string? statusMessage = null) => onProgress(percent, statusMessage);

        public void LogInfo(string message) => onLog(OperationLogLevel.Information, message);

        public void LogWarning(string message) => onLog(OperationLogLevel.Warning, message);

        public void LogError(string message) => onLog(OperationLogLevel.Error, message);
    }
}
