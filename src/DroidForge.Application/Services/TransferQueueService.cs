using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Threading.Channels;
using DroidForge.Application.Operations;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using Microsoft.Extensions.Logging;

namespace DroidForge.Application.Services;

/// <summary>
/// Persistent per-device transfer queue coordinating Android uploads and downloads over <see cref="IAdbSyncClient"/>
/// with independent FIFO queues per device, atomic host downloads, explicit conflict policies, honest integrity
/// status reporting, crash-interruption recovery, and full <see cref="IOperationEngine"/> integration.
/// </summary>
public interface ITransferQueueService : IDisposable, IAsyncDisposable
{
    IReadOnlyList<TransferJob> Jobs { get; }

    event EventHandler<TransferJob>? JobUpdated;

    /// <summary>
    /// Recovers persisted jobs from SQLite, marking any previously <c>Running</c> jobs as <c>Interrupted</c>
    /// (never silently resuming or completing them) while preserving <c>Queued</c> and terminal jobs.
    /// </summary>
    Task InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>Dispatches any persisted <c>Queued</c> jobs onto their respective per-device FIFO workers.</summary>
    void StartQueuedJobs();

    Task<Result<TransferJob>> EnqueueDownloadAsync(
        string serial,
        RemotePath remoteSource,
        string hostDestinationDirectory,
        string? hostFileNameOverride = null,
        TransferConflictPolicy conflictPolicy = TransferConflictPolicy.Skip,
        string? expectedSha256 = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Validates and creates host subdirectories beneath <paramref name="hostDestinationRoot"/> using
    /// <see cref="LocalDestinationGuard"/> so empty or nested downloaded folders exist safely.
    /// </summary>
    Task<Result<int>> EnsureDownloadDirectoriesAsync(
        string hostDestinationRoot,
        IReadOnlyList<IReadOnlyList<string>> relativeDirectories,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<int>.Success(relativeDirectories?.Count ?? 0));

    Task<Result<TransferJob>> EnqueueUploadAsync(
        string serial,
        string hostSourceFile,
        RemotePath remoteDestinationDirectory,
        string? remoteFileNameOverride = null,
        TransferConflictPolicy conflictPolicy = TransferConflictPolicy.Skip,
        CancellationToken cancellationToken = default);

    Task<bool> CancelJobAsync(Guid jobId, CancellationToken cancellationToken = default);

    Task<bool> PauseJobAsync(Guid jobId, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    Task<Result<TransferJob>> ResumeJobAsync(Guid jobId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<TransferJob>.Failure(ErrorCode.ValidationFailed, "Pause/resume is not supported by this provider."));

    Task<int> PauseAllAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(0);

    Task<int> ResumeAllAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(0);

    Task<Result<TransferJob>> RetryJobAsync(Guid jobId, CancellationToken cancellationToken = default);

    Task<int> ClearTerminalJobsAsync(CancellationToken cancellationToken = default);

    /// <summary>Awaits until the specified job reaches any terminal state (Completed, Failed, Cancelled, Interrupted).</summary>
    Task<TransferJob?> WaitForJobAsync(Guid jobId, CancellationToken cancellationToken = default);
}

public sealed class TransferQueueService(
    IAdbSyncClient syncClient,
    IAdbFileMutationClient mutationClient,
    ITransferJobRepository repository,
    IOperationEngine operationEngine,
    ILogger<TransferQueueService> logger,
    TimeProvider? timeProvider = null,
    TimeSpan? shutdownDrainTimeout = null) : ITransferQueueService
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly TimeSpan _shutdownDrainTimeout = shutdownDrainTimeout ?? TimeSpan.FromSeconds(3);
    private readonly Lock _stateLock = new();
    private readonly ReaderWriterLockSlim _finalizationGate = new(LockRecursionPolicy.NoRecursion);
    private readonly SemaphoreSlim _persistGate = new(1, 1);
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly Dictionary<Guid, TransferJob> _jobs = new();
    private readonly Dictionary<Guid, long> _jobVersions = new();
    private readonly List<Guid> _jobOrder = [];
    private readonly ConcurrentDictionary<string, Lazy<DeviceQueueWorker>> _deviceWorkers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _jobCancellations = new();
    private readonly HashSet<CancellationTokenSource> _activeJobCts = new(ReferenceEqualityComparer.Instance);
    private readonly ConcurrentDictionary<Guid, byte> _pauseRequestedJobs = new();
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<TransferJob>> _jobWaiters = new();

    private int _disposed;
    private int _activeApiCalls;
    private bool _shutdownIntakeSealed;
    private bool _shutdownInterruptedSealed;
    private int _workersStartedCount;

    /// <summary>Total device worker loops started during this service lifetime (for concurrency verification).</summary>
    public int WorkersStartedCount => Volatile.Read(ref _workersStartedCount);

    public IReadOnlyList<TransferJob> Jobs
    {
        get
        {
            lock (_stateLock)
            {
                return _jobOrder.Select(id => _jobs[id]).ToArray();
            }
        }
    }

    public event EventHandler<TransferJob>? JobUpdated;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _persistGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = _timeProvider.GetUtcNow();
            var previouslyRunning = await repository.GetByStateAsync(TransferJobState.Running, cancellationToken)
                .ConfigureAwait(false);

            var recovered = await repository.MarkRunningAsInterruptedAsync(now, cancellationToken)
                .ConfigureAwait(false);
            if (recovered > 0)
            {
                logger.LogWarning("Marked {Count} in-flight transfer job(s) from a previous session as Interrupted.", recovered);
            }

            // Safely identify and remove orphaned .droidforge.part files left behind by interrupted downloads.
            foreach (var crashedJob in previouslyRunning)
            {
                if (crashedJob.Direction == TransferDirection.Download)
                {
                    LocalDestinationGuard.TryCleanupOrphanPartFiles(
                        crashedJob.DestinationPath,
                        out _,
                        out var cleanupSummary);
                    await repository.UpdateInterruptedPartialFileStateAsync(crashedJob.Id, cleanupSummary, now, cancellationToken)
                        .ConfigureAwait(false);
                }
            }

            var persisted = await repository.GetRecentAsync(500, cancellationToken).ConfigureAwait(false);
            lock (_stateLock)
            {
                _jobs.Clear();
                _jobOrder.Clear();
                foreach (var job in persisted)
                {
                    _jobs[job.Id] = job;
                    _jobOrder.Add(job.Id);
                }
            }
        }
        finally
        {
            _persistGate.Release();
        }
    }

    public void StartQueuedJobs()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        TransferJob[] queued;
        lock (_stateLock)
        {
            queued = _jobOrder
                .Select(id => _jobs[id])
                .Where(j => j.State == TransferJobState.Queued)
                .ToArray();
        }

        foreach (var job in queued)
        {
            DispatchToDeviceWorker(job);
        }
    }

    public async Task<Result<TransferJob>> EnqueueDownloadAsync(
        string serial,
        RemotePath remoteSource,
        string hostDestinationDirectory,
        string? hostFileNameOverride = null,
        TransferConflictPolicy conflictPolicy = TransferConflictPolicy.Skip,
        string? expectedSha256 = null,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return Result<TransferJob>.Failure(ErrorCode.Cancelled, "Transfer queue is shutting down and no longer accepts new jobs.");
        }

        if (!DeviceSerial.TryCreate(serial, out var validatedSerial))
        {
            return Result<TransferJob>.Failure(ErrorCode.InvalidArgument, "Target device serial is invalid.");
        }

        if (remoteSource.IsRoot)
        {
            return Result<TransferJob>.Failure(ErrorCode.ValidationFailed, "Cannot download the device root directory '/' as a file.");
        }

        var targetName = string.IsNullOrWhiteSpace(hostFileNameOverride) ? remoteSource.FileName : hostFileNameOverride.Trim();
        if (!LocalDestinationGuard.TryResolveContainedPath(hostDestinationDirectory, [targetName], out var resolvedDest, out var destError))
        {
            return Result<TransferJob>.Failure(ErrorCode.ValidationFailed, destError ?? "Host destination path is invalid.");
        }

        if (!LocalDestinationGuard.TryEnsureNoReparsePointEscape(hostDestinationDirectory, resolvedDest, out var reparseError))
        {
            return Result<TransferJob>.Failure(ErrorCode.ValidationFailed, reparseError ?? "Host destination contains a disallowed reparse point.");
        }

        string? normalizedExpectedHash = null;
        if (!string.IsNullOrWhiteSpace(expectedSha256))
        {
            normalizedExpectedHash = expectedSha256.Trim().ToUpperInvariant();
            if (normalizedExpectedHash.Length != 64 || !normalizedExpectedHash.All(Uri.IsHexDigit))
            {
                return Result<TransferJob>.Failure(ErrorCode.ValidationFailed, "Expected SHA-256 digest must be a 64-character hexadecimal string.");
            }
        }

        var now = _timeProvider.GetUtcNow();
        var job = new TransferJob
        {
            Id = Guid.NewGuid(),
            DeviceSerial = validatedSerial.Value.Value,
            Direction = TransferDirection.Download,
            SourcePath = remoteSource.Value,
            DestinationPath = resolvedDest,
            State = TransferJobState.Queued,
            ConflictPolicy = conflictPolicy,
            IntegrityStatus = TransferIntegrityStatus.None,
            ExpectedSha256 = normalizedExpectedHash,
            CreatedAt = now,
            UpdatedAt = now,
        };

        Interlocked.Increment(ref _activeApiCalls);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return Result<TransferJob>.Failure(ErrorCode.Cancelled, "Transfer queue is shutting down and no longer accepts new jobs.");
            }

            await SaveAndPublishAsync(job, cancellationToken).ConfigureAwait(false);
            DispatchToDeviceWorker(job);
            return Result<TransferJob>.Success(job);
        }
        finally
        {
            Interlocked.Decrement(ref _activeApiCalls);
        }
    }

    public Task<Result<int>> EnsureDownloadDirectoriesAsync(
        string hostDestinationRoot,
        IReadOnlyList<IReadOnlyList<string>> relativeDirectories,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return Task.FromResult(Result<int>.Failure(ErrorCode.Cancelled, "Transfer queue is shutting down."));
        }

        if (!LocalDestinationGuard.TryValidateRootDirectory(hostDestinationRoot, out var validatedRoot, out var rootErr))
        {
            return Task.FromResult(Result<int>.Failure(ErrorCode.ValidationFailed, rootErr ?? "Host destination root is invalid."));
        }

        if (relativeDirectories is null || relativeDirectories.Count == 0)
        {
            return Task.FromResult(Result<int>.Success(0));
        }

        var ensured = 0;
        foreach (var segments in relativeDirectories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (segments is null || segments.Count == 0)
            {
                continue;
            }

            if (!LocalDestinationGuard.TryResolveContainedPath(validatedRoot, segments, out var resolvedDir, out var dirErr))
            {
                return Task.FromResult(Result<int>.Failure(ErrorCode.ValidationFailed, dirErr ?? "Folder path failed containment validation."));
            }

            if (!LocalDestinationGuard.TryEnsureNoReparsePointEscape(validatedRoot, resolvedDir, out var reparseErr))
            {
                return Task.FromResult(Result<int>.Failure(ErrorCode.ValidationFailed, reparseErr ?? "Folder path failed reparse-point check."));
            }

            try
            {
                Directory.CreateDirectory(resolvedDir);
                ensured++;
            }
            catch (Exception ex)
            {
                return Task.FromResult(Result<int>.Failure(ErrorCode.StorageError, $"Could not create destination folder '{Path.GetFileName(resolvedDir)}': {ex.Message}"));
            }
        }

        return Task.FromResult(Result<int>.Success(ensured));
    }

    public async Task<Result<TransferJob>> EnqueueUploadAsync(
        string serial,
        string hostSourceFile,
        RemotePath remoteDestinationDirectory,
        string? remoteFileNameOverride = null,
        TransferConflictPolicy conflictPolicy = TransferConflictPolicy.Skip,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return Result<TransferJob>.Failure(ErrorCode.Cancelled, "Transfer queue is shutting down and no longer accepts new jobs.");
        }

        if (!DeviceSerial.TryCreate(serial, out var validatedSerial))
        {
            return Result<TransferJob>.Failure(ErrorCode.InvalidArgument, "Target device serial is invalid.");
        }

        if (string.IsNullOrWhiteSpace(hostSourceFile) || !Path.IsPathFullyQualified(hostSourceFile))
        {
            return Result<TransferJob>.Failure(ErrorCode.ValidationFailed, "Host source file must be a fully qualified path.");
        }

        if (!File.Exists(hostSourceFile))
        {
            return Result<TransferJob>.Failure(ErrorCode.ValidationFailed, "Host source file does not exist.");
        }

        var remoteName = string.IsNullOrWhiteSpace(remoteFileNameOverride)
            ? Path.GetFileName(hostSourceFile)
            : remoteFileNameOverride.Trim();

        if (!remoteDestinationDirectory.TryCombine(remoteName, out var remoteTarget, out var remoteError))
        {
            return Result<TransferJob>.Failure(ErrorCode.ValidationFailed, remoteError ?? "Remote destination file name is invalid.");
        }

        if (remoteTarget.Value.IsProtectedSystemRoot)
        {
            return Result<TransferJob>.Failure(ErrorCode.ValidationFailed, $"Uploading to protected root '{remoteTarget.Value.Value}' is prohibited.");
        }

        if (AndroidStoragePolicy.IsSystemReadOnlyHierarchy(remoteTarget.Value.Parent))
        {
            return Result<TransferJob>.Failure(ErrorCode.PermissionDenied, $"Path '{remoteTarget.Value.Parent.Value}' lies within a protected read-only system hierarchy.");
        }

        if (AndroidStoragePolicy.IsAppSandboxRestricted(remoteTarget.Value.Parent))
        {
            return Result<TransferJob>.Failure(ErrorCode.PermissionDenied, $"Path '{remoteTarget.Value.Parent.Value}' lies within a restricted Android app sandbox.");
        }

        var fileInfo = new FileInfo(hostSourceFile);
        var now = _timeProvider.GetUtcNow();
        var job = new TransferJob
        {
            Id = Guid.NewGuid(),
            DeviceSerial = validatedSerial.Value.Value,
            Direction = TransferDirection.Upload,
            SourcePath = Path.GetFullPath(hostSourceFile),
            DestinationPath = remoteTarget.Value.Value,
            TotalBytes = fileInfo.Length,
            State = TransferJobState.Queued,
            ConflictPolicy = conflictPolicy,
            IntegrityStatus = TransferIntegrityStatus.None,
            CreatedAt = now,
            UpdatedAt = now,
        };

        Interlocked.Increment(ref _activeApiCalls);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return Result<TransferJob>.Failure(ErrorCode.Cancelled, "Transfer queue is shutting down and no longer accepts new jobs.");
            }

            await SaveAndPublishAsync(job, cancellationToken).ConfigureAwait(false);
            DispatchToDeviceWorker(job);
            return Result<TransferJob>.Success(job);
        }
        finally
        {
            Interlocked.Decrement(ref _activeApiCalls);
        }
    }

    public async Task<bool> CancelJobAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        _pauseRequestedJobs.TryRemove(jobId, out _);
        TransferJob? existing;
        TransferJob? cancelledImmediate = null;
        long cancelledVersion = 0;
        CancellationTokenSource? immediateDisposeCts = null;
        CancellationTokenSource? ctsToCancel = null;
        lock (_stateLock)
        {
            if (!_jobs.TryGetValue(jobId, out existing) || existing.IsTerminal)
            {
                return false;
            }

            if (existing.State is TransferJobState.Queued or TransferJobState.Paused)
            {
                var now = _timeProvider.GetUtcNow();
                cancelledImmediate = existing with
                {
                    State = TransferJobState.Cancelled,
                    ErrorMessage = "Transfer cancelled before completion.",
                    PartialFileState = existing.State == TransferJobState.Paused
                        ? "Cancelled while paused."
                        : "Cancelled while queued; no partial file was created.",
                    UpdatedAt = now,
                    CompletedAt = now,
                };
                _jobs[jobId] = cancelledImmediate;
                cancelledVersion = BumpJobVersionLocked(jobId);

                if (_jobCancellations.TryGetValue(jobId, out var queuedCts) && !_activeJobCts.Contains(queuedCts))
                {
                    _jobCancellations.TryRemove(new KeyValuePair<Guid, CancellationTokenSource>(jobId, queuedCts));
                    immediateDisposeCts = queuedCts;
                }
            }

            _jobCancellations.TryGetValue(jobId, out ctsToCancel);
        }

        if (ctsToCancel is not null)
        {
            try
            {
                await ctsToCancel.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // Already finished.
            }
        }

        if (immediateDisposeCts is not null)
        {
            try
            {
                await immediateDisposeCts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }

            immediateDisposeCts.Dispose();
        }

        if (existing.OperationId is { } opId)
        {
            operationEngine.CancelOperation(opId);
        }

        if (cancelledImmediate is not null)
        {
            await SaveAndPublishAsync(cancelledImmediate, cancellationToken, expectedVersion: cancelledVersion).ConfigureAwait(false);
            SignalWaiter(cancelledImmediate);
        }

        return true;
    }

    public async Task<bool> PauseJobAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        TransferJob? existing;
        TransferJob? pausedQueued = null;
        long pausedVersion = 0;
        CancellationTokenSource? immediateDisposeCts = null;
        CancellationTokenSource? ctsToCancel = null;
        lock (_stateLock)
        {
            if (!_jobs.TryGetValue(jobId, out existing)
                || existing.State is not (TransferJobState.Queued or TransferJobState.Running))
            {
                return false;
            }

            if (existing.State == TransferJobState.Queued)
            {
                var now = _timeProvider.GetUtcNow();
                pausedQueued = existing with
                {
                    State = TransferJobState.Paused,
                    ErrorMessage = null,
                    PartialFileState = "Paused while queued; click Resume to continue.",
                    UpdatedAt = now,
                    CompletedAt = null,
                };
                _jobs[jobId] = pausedQueued;
                pausedVersion = BumpJobVersionLocked(jobId);

                if (_jobCancellations.TryGetValue(jobId, out var queuedCts) && !_activeJobCts.Contains(queuedCts))
                {
                    _jobCancellations.TryRemove(new KeyValuePair<Guid, CancellationTokenSource>(jobId, queuedCts));
                    immediateDisposeCts = queuedCts;
                }
            }
            else
            {
                _pauseRequestedJobs[jobId] = 1;
                _jobCancellations.TryGetValue(jobId, out ctsToCancel);
            }
        }

        if (pausedQueued is not null)
        {
            if (immediateDisposeCts is not null)
            {
                try { await immediateDisposeCts.CancelAsync().ConfigureAwait(false); } catch (ObjectDisposedException) { }
                immediateDisposeCts.Dispose();
            }

            await SaveAndPublishAsync(pausedQueued, cancellationToken, expectedVersion: pausedVersion).ConfigureAwait(false);
            return true;
        }

        if (ctsToCancel is not null)
        {
            try { await ctsToCancel.CancelAsync().ConfigureAwait(false); } catch (ObjectDisposedException) { }
        }

        if (existing.OperationId is { } opId)
        {
            operationEngine.CancelOperation(opId);
        }

        return true;
    }

    public async Task<Result<TransferJob>> ResumeJobAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return Result<TransferJob>.Failure(ErrorCode.Cancelled, "Transfer queue is shutting down and cannot resume jobs.");
        }

        _pauseRequestedJobs.TryRemove(jobId, out _);

        TransferJob? existing;
        TransferJob? resumed;
        long resumedVersion;
        lock (_stateLock)
        {
            if (!_jobs.TryGetValue(jobId, out existing))
            {
                return Result<TransferJob>.Failure(ErrorCode.ValidationFailed, "Transfer job not found.");
            }

            if (existing.State != TransferJobState.Paused)
            {
                return Result<TransferJob>.Failure(ErrorCode.ValidationFailed, $"Only Paused transfers can be resumed (current state: {existing.State}).");
            }

            var now = _timeProvider.GetUtcNow();
            resumed = existing with
            {
                State = TransferJobState.Queued,
                TransferredBytes = 0,
                ErrorMessage = null,
                PartialFileState = "Resumed by user; waiting in device queue.",
                UpdatedAt = now,
                CompletedAt = null,
            };
            _jobs[jobId] = resumed;
            resumedVersion = BumpJobVersionLocked(jobId);
        }

        Interlocked.Increment(ref _activeApiCalls);
        try
        {
            await SaveAndPublishAsync(resumed, cancellationToken, expectedVersion: resumedVersion).ConfigureAwait(false);
            DispatchToDeviceWorker(resumed);
            return Result<TransferJob>.Success(resumed);
        }
        finally
        {
            Interlocked.Decrement(ref _activeApiCalls);
        }
    }

    public async Task<int> PauseAllAsync(CancellationToken cancellationToken = default)
    {
        Guid[] targets;
        lock (_stateLock)
        {
            targets = _jobOrder
                .Where(id => _jobs[id].State is TransferJobState.Queued or TransferJobState.Running)
                .ToArray();
        }

        var count = 0;
        foreach (var id in targets)
        {
            if (await PauseJobAsync(id, cancellationToken).ConfigureAwait(false))
            {
                count++;
            }
        }

        return count;
    }

    public async Task<int> ResumeAllAsync(CancellationToken cancellationToken = default)
    {
        Guid[] targets;
        lock (_stateLock)
        {
            targets = _jobOrder
                .Where(id => _jobs[id].State == TransferJobState.Paused)
                .ToArray();
        }

        var count = 0;
        foreach (var id in targets)
        {
            var res = await ResumeJobAsync(id, cancellationToken).ConfigureAwait(false);
            if (res.IsSuccess)
            {
                count++;
            }
        }

        return count;
    }

    public async Task<Result<TransferJob>> RetryJobAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return Result<TransferJob>.Failure(ErrorCode.Cancelled, "Transfer queue is shutting down and no longer accepts retries.");
        }

        TransferJob? existing;
        lock (_stateLock)
        {
            _jobs.TryGetValue(jobId, out existing);
        }

        if (existing is null)
        {
            return Result<TransferJob>.Failure(ErrorCode.ValidationFailed, "Transfer job not found.");
        }

        if (existing.State is not (TransferJobState.Failed or TransferJobState.Cancelled or TransferJobState.Interrupted))
        {
            return Result<TransferJob>.Failure(ErrorCode.ValidationFailed, $"Only Failed, Cancelled, or Interrupted transfers can be retried (current state: {existing.State}).");
        }

        var now = _timeProvider.GetUtcNow();
        var retried = existing with
        {
            State = TransferJobState.Queued,
            TotalBytes = existing.Direction == TransferDirection.Download ? null : existing.TotalBytes,
            TransferredBytes = 0,
            IntegrityStatus = TransferIntegrityStatus.None,
            LocalSha256 = null,
            OperationId = null,
            ErrorMessage = null,
            PartialFileState = "Re-queued for fresh transfer attempt.",
            UpdatedAt = now,
            CompletedAt = null,
        };

        Interlocked.Increment(ref _activeApiCalls);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return Result<TransferJob>.Failure(ErrorCode.Cancelled, "Transfer queue is shutting down and no longer accepts retries.");
            }

            await _persistGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            bool requeued;
            try
            {
                requeued = await repository.TryRequeueForRetryAsync(retried, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _persistGate.Release();
            }

            if (!requeued)
            {
                return Result<TransferJob>.Failure(ErrorCode.ValidationFailed, "Transfer job is no longer in a retryable terminal state.");
            }

            _pauseRequestedJobs.TryRemove(jobId, out _);

            lock (_stateLock)
            {
                _jobs[jobId] = retried;
                BumpJobVersionLocked(jobId);
            }

            _jobWaiters.TryRemove(jobId, out _);
            JobUpdated?.Invoke(this, retried);
            DispatchToDeviceWorker(retried);
            return Result<TransferJob>.Success(retried);
        }
        finally
        {
            Interlocked.Decrement(ref _activeApiCalls);
        }
    }

    public async Task<int> ClearTerminalJobsAsync(CancellationToken cancellationToken = default)
    {
        await _persistGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var deleted = await repository.DeleteTerminalAsync(cancellationToken).ConfigureAwait(false);
            lock (_stateLock)
            {
                var toRemove = _jobOrder.Where(id => _jobs[id].IsTerminal).ToArray();
                foreach (var id in toRemove)
                {
                    _jobs.Remove(id);
                    _jobVersions.Remove(id);
                    _jobOrder.Remove(id);
                    _jobWaiters.TryRemove(id, out _);
                }
            }

            return deleted;
        }
        finally
        {
            _persistGate.Release();
        }
    }

    public Task<TransferJob?> WaitForJobAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        lock (_stateLock)
        {
            if (!_jobs.TryGetValue(jobId, out var current))
            {
                return Task.FromResult<TransferJob?>(null);
            }

            if (current.IsTerminal)
            {
                return Task.FromResult<TransferJob?>(current);
            }
        }

        var tcs = _jobWaiters.GetOrAdd(jobId, _ => new TaskCompletionSource<TransferJob>(TaskCreationOptions.RunContinuationsAsynchronously));

        // Re-check after registering waiter to prevent race with immediate completion.
        lock (_stateLock)
        {
            if (_jobs.TryGetValue(jobId, out var latest) && latest.IsTerminal)
            {
                tcs.TrySetResult(latest);
            }
        }

        return WaitWithCancellationAsync(tcs.Task, cancellationToken);
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        // 1. Stop accepting new enqueues/retries immediately and synchronize with any in-flight DispatchToDeviceWorker
        // via _finalizationGate write lock so no new worker task can spawn after we snapshot active tasks.
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Task[] tasks;
        _finalizationGate.EnterWriteLock();
        try
        {
            _shutdownIntakeSealed = true;
            foreach (var lazyWorker in _deviceWorkers.Values)
            {
                if (lazyWorker.IsValueCreated)
                {
                    lazyWorker.Value.Channel.Writer.TryComplete();
                }
            }

            tasks = _deviceWorkers.Values
                .Where(l => l.IsValueCreated)
                .Select(l => l.Value.WorkerTask)
                .ToArray();
        }
        finally
        {
            _finalizationGate.ExitWriteLock();
        }

        await _shutdownCts.CancelAsync().ConfigureAwait(false);

        var allDrained = true;
        if (tasks.Length > 0)
        {
            try
            {
                await Task.WhenAll(tasks).WaitAsync(_shutdownDrainTimeout).ConfigureAwait(false);
            }
            catch
            {
                allDrained = false;
            }
        }

        // 2. Establish a mutual-exclusion boundary with late worker finalization:
        // workers hold a shared read lock (so unrelated devices never block each other),
        // while shutdown takes the exclusive write lock once to seal _shutdownInterruptedSealed = true.
        var interruptTime = _timeProvider.GetUtcNow();
        var sealedInterrupted = new List<TransferJob>();
        _finalizationGate.EnterWriteLock();
        try
        {
            lock (_stateLock)
        {
            _shutdownInterruptedSealed = true;
            foreach (var id in _jobOrder)
            {
                var current = _jobs[id];
                if (current.State == TransferJobState.Running)
                {
                    var interrupted = current with
                    {
                        State = TransferJobState.Interrupted,
                        ErrorMessage = "Transfer interrupted during application shutdown.",
                        PartialFileState = "Shutdown sealed active transfer as Interrupted; late finalization blocked.",
                        UpdatedAt = interruptTime,
                        CompletedAt = interruptTime,
                    };
                    _jobs[id] = interrupted;
                    sealedInterrupted.Add(interrupted);
                }
            }
        }
        }
        finally
        {
            _finalizationGate.ExitWriteLock();
        }

        foreach (var interrupted in sealedInterrupted)
        {
            SignalWaiter(interrupted);
        }

        try
        {
            await _persistGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                await repository.MarkRunningAsInterruptedAsync(interruptTime, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            finally
            {
                _persistGate.Release();
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to persist Interrupted state for active transfers during shutdown.");
        }

        foreach (var cts in _jobCancellations.Values)
        {
            cts.Dispose();
        }

        _jobCancellations.Clear();
        _shutdownCts.Dispose();

        // NOTE: _persistGate (SemaphoreSlim without AvailableWaitHandle) holds no unmanaged OS handles;
        // intentionally not disposing it prevents the classic .NET race where Dispose() while a caller is
        // inside WaitAsync()/Release() causes Release() to throw ObjectDisposedException and hang queued waiters.
        // Only dispose _finalizationGate when all workers AND in-flight intake calls have exited cleanly.
        if (allDrained && Volatile.Read(ref _activeApiCalls) == 0)
        {
            _finalizationGate.Dispose();
        }
    }

    private void DispatchToDeviceWorker(TransferJob job)
    {
        if (!TryEnterFinalizationReadLock())
        {
            return;
        }

        try
        {
            if (_shutdownIntakeSealed || _shutdownInterruptedSealed || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            var jobCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
            CancellationTokenSource? replacedCtsToDispose = null;
            lock (_stateLock)
            {
                if (_jobCancellations.TryGetValue(job.Id, out var oldCts) && !_activeJobCts.Contains(oldCts))
                {
                    replacedCtsToDispose = oldCts;
                }

                _jobCancellations[job.Id] = jobCts;
            }

            replacedCtsToDispose?.Dispose();

            // LazyThreadSafetyMode.ExecutionAndPublication guarantees StartDeviceWorker executes at most once per serial
            // even under simultaneous concurrent enqueues for the same device.
            var lazyWorker = _deviceWorkers.GetOrAdd(
                job.DeviceSerial,
                static (serial, self) => new Lazy<DeviceQueueWorker>(
                    () => self.StartDeviceWorker(serial),
                    LazyThreadSafetyMode.ExecutionAndPublication),
                this);

            lazyWorker.Value.Channel.Writer.TryWrite(job.Id);
        }
        finally
        {
            _finalizationGate.ExitReadLock();
        }
    }

    private DeviceQueueWorker StartDeviceWorker(string serial)
    {
        Interlocked.Increment(ref _workersStartedCount);
        var channel = Channel.CreateUnbounded<Guid>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
        });

        var workerTask = Task.Run(() => RunDeviceWorkerLoopAsync(serial, channel.Reader));
        return new DeviceQueueWorker(channel, workerTask);
    }

    private async Task RunDeviceWorkerLoopAsync(string serial, ChannelReader<Guid> reader)
    {
        try
        {
            await foreach (var jobId in reader.ReadAllAsync(_shutdownCts.Token).ConfigureAwait(false))
            {
                try
                {
                    await ProcessJobAsync(jobId).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Unhandled exception processing transfer job {JobId} on device {Serial}.", jobId, SerialMasker.Mask(serial));
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    private async Task ProcessJobAsync(Guid jobId)
    {
        CancellationTokenSource? ownedCts = null;
        CancellationToken jobToken = _shutdownCts.Token;
        TransferJob? running = null;
        TransferJob? cancelledBeforeStart = null;
        long transitionVersion = 0;

        lock (_stateLock)
        {
            if (!_jobs.TryGetValue(jobId, out var job) || job.State != TransferJobState.Queued)
            {
                return;
            }

            if (_shutdownInterruptedSealed || Volatile.Read(ref _disposed) != 0)
            {
                if (_jobCancellations.TryGetValue(jobId, out var stalledCts) && !_activeJobCts.Contains(stalledCts))
                {
                    _jobCancellations.TryRemove(new KeyValuePair<Guid, CancellationTokenSource>(jobId, stalledCts));
                    ownedCts = stalledCts;
                }

                goto CleanupOnly;
            }

            if (_jobCancellations.TryGetValue(jobId, out ownedCts))
            {
                jobToken = ownedCts.Token;
                _activeJobCts.Add(ownedCts);
            }

            if (jobToken.IsCancellationRequested)
            {
                if (!_shutdownCts.IsCancellationRequested)
                {
                    var now = _timeProvider.GetUtcNow();
                    cancelledBeforeStart = job with
                    {
                        State = TransferJobState.Cancelled,
                        ErrorMessage = "Transfer cancelled before starting.",
                        PartialFileState = "Cancelled before starting; no partial file was created.",
                        UpdatedAt = now,
                        CompletedAt = now,
                    };
                    _jobs[jobId] = cancelledBeforeStart;
                    transitionVersion = BumpJobVersionLocked(jobId);
                }
            }
            else
            {
                _pauseRequestedJobs.TryRemove(jobId, out _);
                running = job with
                {
                    State = TransferJobState.Running,
                    UpdatedAt = _timeProvider.GetUtcNow(),
                };
                _jobs[jobId] = running;
                transitionVersion = BumpJobVersionLocked(jobId);
            }
        }

        goto AfterInitialLock;

    CleanupOnly:
        CleanupJobCts(jobId, ownedCts);
        return;

    AfterInitialLock:
        if (cancelledBeforeStart is not null)
        {
            await SaveAndPublishAsync(cancelledBeforeStart, CancellationToken.None, expectedVersion: transitionVersion).ConfigureAwait(false);
            SignalWaiter(cancelledBeforeStart);
            CleanupJobCts(jobId, ownedCts);
            return;
        }

        if (running is null)
        {
            CleanupJobCts(jobId, ownedCts);
            return;
        }

        try
        {
            await SaveAndPublishAsync(running, CancellationToken.None, expectedVersion: transitionVersion).ConfigureAwait(false);

            TransferJob finalJob;
            try
            {
                finalJob = running.Direction == TransferDirection.Download
                    ? await ExecuteDownloadJobAsync(running, jobToken).ConfigureAwait(false)
                    : await ExecuteUploadJobAsync(running, jobToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                var now = _timeProvider.GetUtcNow();
                if (_shutdownCts.IsCancellationRequested)
                {
                    finalJob = running with
                    {
                        State = TransferJobState.Interrupted,
                        ErrorMessage = "Transfer interrupted during application shutdown.",
                        PartialFileState = "Shutdown occurred mid-transfer; incomplete part files were not promoted.",
                        UpdatedAt = now,
                        CompletedAt = now,
                    };
                }
                else if (_pauseRequestedJobs.TryRemove(jobId, out _))
                {
                    finalJob = running with
                    {
                        State = TransferJobState.Paused,
                        TransferredBytes = 0,
                        ErrorMessage = null,
                        PartialFileState = "Paused by user; incomplete bytes cleaned up safely.",
                        UpdatedAt = now,
                        CompletedAt = null,
                    };
                }
                else
                {
                    finalJob = running with
                    {
                        State = TransferJobState.Cancelled,
                        ErrorMessage = "Transfer was cancelled by user.",
                        PartialFileState = "Cancelled mid-transfer; no partial file was promoted.",
                        UpdatedAt = now,
                        CompletedAt = now,
                    };
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Unexpected failure during transfer job {JobId}.", jobId);
                finalJob = FailJob(running, $"Unexpected transfer error: {ex.Message}", "Transfer aborted before completion.");
            }
            finally
            {
                _pauseRequestedJobs.TryRemove(jobId, out _);
            }

            await SaveAndPublishAsync(finalJob, CancellationToken.None).ConfigureAwait(false);
            SignalWaiter(finalJob);
        }
        finally
        {
            CleanupJobCts(jobId, ownedCts);
        }
    }

    private async Task<TransferJob> ExecuteDownloadJobAsync(TransferJob job, CancellationToken jobToken)
    {
        // Re-validate serial, remote path, and host destination at the transfer execution boundary
        // (protects against stale or externally modified persisted rows after restart).
        if (!DeviceSerial.TryCreate(job.DeviceSerial, out var validatedSerial))
        {
            return FailJob(job, "Persisted device serial is invalid.", "No partial file created.");
        }

        if (!RemotePath.TryCreate(job.SourcePath, out var parsedRemoteSource, out var remotePathErr) || parsedRemoteSource.Value.IsRoot)
        {
            return FailJob(job, remotePathErr ?? "Persisted remote source path is invalid.", "No partial file created.");
        }

        var serial = validatedSerial.Value;
        var remoteSource = parsedRemoteSource.Value;
        var destDir = Path.GetDirectoryName(job.DestinationPath);
        var destFileName = Path.GetFileName(job.DestinationPath);
        string? containErr = null;
        if (string.IsNullOrWhiteSpace(destDir)
            || !LocalDestinationGuard.TryResolveContainedPath(destDir, [destFileName], out _, out containErr))
        {
            return FailJob(job, containErr ?? "Host destination path failed validation at execution boundary.", "No partial file created.");
        }

        // 1. Re-verify destination containment & reparse-point safety before opening any transport or file.
        if (!LocalDestinationGuard.TryEnsureNoReparsePointEscape(destDir, job.DestinationPath, out var reparseErr))
        {
            return FailJob(job, reparseErr ?? "Host destination failed reparse-point check.", "No partial file created.");
        }

        // 2. Stat remote source via ADB Sync to obtain expected size and confirm it is a regular file.
        var statRes = await syncClient.StatAsync(serial, remoteSource, followSymlinks: true, jobToken).ConfigureAwait(false);
        if (!statRes.IsSuccess)
        {
            return ClassifyFailureJob(job, statRes.Error, "No partial file created.", jobToken);
        }

        if (!statRes.Value.Exists)
        {
            return FailJob(job, $"Remote file '{remoteSource.Value}' does not exist.", "No partial file created.");
        }

        if (!statRes.Value.IsRegularFile)
        {
            return FailJob(job, $"Remote path '{remoteSource.Value}' is not a regular file (kind: {statRes.Value.Kind}).", "No partial file created.");
        }

        var expectedTotalBytes = statRes.Value.Size;
        job = job with { TotalBytes = expectedTotalBytes, UpdatedAt = _timeProvider.GetUtcNow() };
        await SaveAndPublishAsync(job, CancellationToken.None).ConfigureAwait(false);

        // 3. Explicit host conflict resolution (never silently overwrite).
        var effectiveDest = job.DestinationPath;
        ConfirmationRequest? overwriteConfirmation = null;
        HostFileIdentity? confirmedHostTargetIdentity = null;
        if (File.Exists(effectiveDest))
        {
            switch (job.ConflictPolicy)
            {
                case TransferConflictPolicy.Skip:
                {
                    var now = _timeProvider.GetUtcNow();
                    return job with
                    {
                        State = TransferJobState.Completed,
                        TransferredBytes = 0,
                        IntegrityStatus = TransferIntegrityStatus.None,
                        PartialFileState = "Skipped: host destination already exists (policy: Skip).",
                        UpdatedAt = now,
                        CompletedAt = now,
                    };
                }

                case TransferConflictPolicy.Rename:
                {
                    var renamed = ResolveUniqueHostPath(effectiveDest);
                    if (renamed is null)
                    {
                        return FailJob(job, "Could not generate a unique non-colliding host filename.", "No partial file created.");
                    }

                    effectiveDest = renamed;
                    job = job with { DestinationPath = effectiveDest, UpdatedAt = _timeProvider.GetUtcNow() };
                    await SaveAndPublishAsync(job, CancellationToken.None).ConfigureAwait(false);
                    break;
                }

                case TransferConflictPolicy.OverwriteWithConfirmation:
                {
                    confirmedHostTargetIdentity = TryCaptureHostFileIdentity(effectiveDest);
                    if (confirmedHostTargetIdentity is null)
                    {
                        return FailJob(job, $"Could not snapshot existing destination '{Path.GetFileName(effectiveDest)}' prior to overwrite confirmation.", "No partial file created.");
                    }

                    overwriteConfirmation = new ConfirmationRequest
                    {
                        Title = "Confirm File Overwrite",
                        Message = $"Destination file '{Path.GetFileName(effectiveDest)}' already exists on this computer. Overwrite it?",
                        Risk = RiskLevel.Medium,
                        DataLossPossible = true,
                        ConfirmButtonText = "Overwrite File",
                        DeviceSerial = job.DeviceSerial,
                        Details =
                        [
                            $"Remote source: {remoteSource.Value}",
                            $"Host destination: {effectiveDest}",
                            "Data loss: The existing host file will be replaced only after the new download completes and passes size/hash checks.",
                        ],
                    };
                    break;
                }
            }
        }

        // 4. Execute atomic download inside central OperationEngine (holds per-device Exclusive lock).
        // Use a fresh per-attempt ID so retries can never collide with an old part file from an interrupted attempt.
        var partPath = LocalDestinationGuard.BuildAtomicPartPath(effectiveDest, Guid.NewGuid());
        var overwriteConfirmed = overwriteConfirmation is not null;
        string? computedSha256 = null;
        var integrity = TransferIntegrityStatus.None;
        long bytesWritten = 0;
        string? partialNote = null;

        var definition = new OperationDefinition<TransferJob>
        {
            Name = $"Download '{remoteSource.FileName}'",
            Category = OperationCategory.FileTransfer,
            Risk = overwriteConfirmation is not null ? RiskLevel.Medium : RiskLevel.None,
            DeviceSerial = job.DeviceSerial,
            LockMode = DeviceLockMode.Exclusive,
            Confirmation = overwriteConfirmation,
            ExecuteAsync = async ctx =>
            {
                job = job with { OperationId = ctx.OperationId, UpdatedAt = _timeProvider.GetUtcNow() };
                await SaveAndPublishAsync(job, CancellationToken.None).ConfigureAwait(false);

                Directory.CreateDirectory(destDir);

                if (!LocalDestinationGuard.TryEnsureNoReparsePointEscape(destDir, partPath, out var partReparseErr))
                {
                    partialNote = "Aborted before creating temporary part file due to reparse-point check.";
                    return Result<TransferJob>.Failure(ErrorCode.ValidationFailed, partReparseErr ?? "Reparse-point escape blocked.");
                }

                try
                {
                    var progress = new SyncProgressAdapter(p =>
                    {
                        bytesWritten = p.BytesTransferred;
                        ctx.ReportProgress(p.Percentage, $"Downloading {remoteSource.FileName} ({p.BytesTransferred:N0} B)...");
                        PublishProgressInMemory(job.Id, p.BytesTransferred);
                    });

                    Result<long> recvRes;
                    await using (var fs = new FileStream(partPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                    {
                        recvRes = await syncClient.ReceiveFileAsync(
                            serial,
                            remoteSource,
                            fs,
                            expectedTotalBytes,
                            progress,
                            ctx.CancellationToken).ConfigureAwait(false);

                        if (recvRes.IsSuccess)
                        {
                            await fs.FlushAsync(ctx.CancellationToken).ConfigureAwait(false);
                            fs.Flush(flushToDisk: true);
                        }
                    }

                    if (!recvRes.IsSuccess)
                    {
                        partialNote = CleanupPartFile(partPath, recvRes.Error.Code == ErrorCode.Cancelled ? "cancellation" : "transfer failure");
                        return Result<TransferJob>.Failure(recvRes.Error);
                    }

                    bytesWritten = recvRes.Value;
                    var actualSize = new FileInfo(partPath).Length;
                    if (actualSize != expectedTotalBytes || bytesWritten != expectedTotalBytes)
                    {
                        integrity = TransferIntegrityStatus.VerificationFailed;
                        partialNote = CleanupPartFile(partPath, $"size mismatch (expected {expectedTotalBytes} B, got {actualSize} B)");
                        return Result<TransferJob>.Failure(
                            ErrorCode.VerificationFailed,
                            $"Downloaded file size mismatch: expected {expectedTotalBytes} byte(s) from remote metadata, received {actualSize} byte(s).");
                    }

                    // Compute local SHA-256 fingerprint on flushed part file before promoting.
                    await using (var readFs = new FileStream(partPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true))
                    {
                        var hashBytes = await SHA256.HashDataAsync(readFs, ctx.CancellationToken).ConfigureAwait(false);
                        computedSha256 = Convert.ToHexString(hashBytes);
                    }

                    if (!string.IsNullOrWhiteSpace(job.ExpectedSha256))
                    {
                        if (!string.Equals(computedSha256, job.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                        {
                            integrity = TransferIntegrityStatus.VerificationFailed;
                            partialNote = CleanupPartFile(partPath, "expected SHA-256 mismatch");
                            return Result<TransferJob>.Failure(
                                ErrorCode.VerificationFailed,
                                "Downloaded file SHA-256 did not match the supplied expected digest.");
                        }

                        integrity = TransferIntegrityStatus.HashVerified;
                    }
                    else
                    {
                        integrity = TransferIntegrityStatus.HashCalculated;
                    }

                    if (!LocalDestinationGuard.TryEnsureNoReparsePointEscape(destDir, effectiveDest, out var finalReparseErr))
                    {
                        partialNote = CleanupPartFile(partPath, "final destination reparse-point check failure");
                        return Result<TransferJob>.Failure(ErrorCode.ValidationFailed, finalReparseErr ?? "Final destination blocked.");
                    }

                    // Pre-verify full confirmed overwrite identity OUTSIDE _finalizationGate so hashing a large existing
                    // host file never holds any lock during shutdown or across devices; then re-check O(1) metadata
                    // (and full hash for small files <= 4 MiB) inside the shared read lock immediately before File.Move.
                    if (overwriteConfirmed)
                    {
                        var preLockIdentity = TryCaptureHostFileIdentity(effectiveDest);
                        if (preLockIdentity is null || preLockIdentity != confirmedHostTargetIdentity)
                        {
                            partialNote = CleanupPartFile(partPath, "destination changed after overwrite confirmation");
                            return Result<TransferJob>.Failure(
                                ErrorCode.ValidationFailed,
                                $"Confirmed overwrite aborted: host destination '{Path.GetFileName(effectiveDest)}' changed or disappeared after confirmation.");
                        }
                    }

                    // Atomic promotion only after DONE + flush + size check + SHA-256 check!
                    // Synchronized with DisposeAsync via _finalizationGate (shared read lock across devices, exclusive
                    // write lock on shutdown) so unrelated devices never block each other while late workers can NEVER
                    // promote a file after shutdown has sealed active jobs as Interrupted.
                    TransferJob completedSnapshot;
                    if (!TryEnterFinalizationReadLock())
                    {
                        partialNote = CleanupPartFile(partPath, "shutdown/cancellation before finalization");
                        return Result<TransferJob>.Failure(
                            ErrorCode.Cancelled,
                            "Transfer was cancelled or interrupted before atomic file promotion.");
                    }

                    try
                    {
                        if (_shutdownInterruptedSealed
                            || Volatile.Read(ref _disposed) != 0
                            || _shutdownCts.IsCancellationRequested
                            || ctx.CancellationToken.IsCancellationRequested)
                        {
                            partialNote = CleanupPartFile(partPath, "shutdown/cancellation before finalization");
                            return Result<TransferJob>.Failure(
                                ErrorCode.Cancelled,
                                "Transfer was cancelled or interrupted before atomic file promotion.");
                        }

                        if (overwriteConfirmed)
                        {
                            if (!MatchesConfirmedHostIdentityFast(effectiveDest, confirmedHostTargetIdentity!))
                            {
                                partialNote = CleanupPartFile(partPath, "destination changed after overwrite confirmation");
                                return Result<TransferJob>.Failure(
                                    ErrorCode.ValidationFailed,
                                    $"Confirmed overwrite aborted: host destination '{Path.GetFileName(effectiveDest)}' changed or disappeared after confirmation.");
                            }
                        }

                        try
                        {
                            File.Move(partPath, effectiveDest, overwrite: overwriteConfirmed);
                        }
                        catch (IOException) when (!overwriteConfirmed && File.Exists(effectiveDest))
                        {
                            partialNote = CleanupPartFile(partPath, "destination appeared during download");
                            return Result<TransferJob>.Failure(
                                ErrorCode.StorageError,
                                $"Host destination '{Path.GetFileName(effectiveDest)}' appeared while download was in progress; atomic promotion was aborted without overwriting it.");
                        }

                        partialNote = "Atomic download completed and promoted from temporary part file.";
                        var now = _timeProvider.GetUtcNow();
                        completedSnapshot = job with
                        {
                            OperationId = ctx.OperationId,
                            DestinationPath = effectiveDest,
                            TransferredBytes = bytesWritten,
                            State = TransferJobState.Completed,
                            IntegrityStatus = integrity,
                            LocalSha256 = computedSha256,
                            PartialFileState = partialNote,
                            UpdatedAt = now,
                            CompletedAt = now,
                        };

                        // Record Completed in memory BEFORE releasing _finalizationGate so a concurrent DisposeAsync
                        // cannot subsequently mark this already-promoted file as Interrupted.
                        lock (_stateLock)
                        {
                            if (_jobs.TryGetValue(job.Id, out var existingInMem) && !existingInMem.IsTerminal)
                            {
                                _jobs[job.Id] = completedSnapshot;
                            }
                        }
                    }
                    finally
                    {
                        _finalizationGate.ExitReadLock();
                    }

                    ctx.LogInfo($"Downloaded '{remoteSource.Value}' ({bytesWritten} B, {integrity}, SHA-256={computedSha256}).");
                    return Result<TransferJob>.Success(completedSnapshot);
                }
                catch (OperationCanceledException)
                {
                    partialNote = CleanupPartFile(partPath, "cancellation");
                    throw;
                }
                catch (Exception ex)
                {
                    partialNote = CleanupPartFile(partPath, "unexpected I/O error");
                    return Result<TransferJob>.Failure(ErrorCode.StorageError, $"Download I/O error: {ex.Message}");
                }
            },
        };

        var (opRecord, outcome) = await operationEngine.RunAsync(definition, jobToken).ConfigureAwait(false);
        return FinalizeJobFromOperation(job, opRecord, outcome, bytesWritten, integrity, computedSha256, partialNote, jobToken);
    }

    private async Task<TransferJob> ExecuteUploadJobAsync(TransferJob job, CancellationToken jobToken)
    {
        // Re-validate serial, remote path, and protected-root/system-hierarchy policy at the execution boundary.
        if (!DeviceSerial.TryCreate(job.DeviceSerial, out var validatedSerial))
        {
            return FailJob(job, "Persisted device serial is invalid.", "No remote upload started.");
        }

        if (!RemotePath.TryCreate(job.DestinationPath, out var parsedRemoteDest, out var remoteDestErr))
        {
            return FailJob(job, remoteDestErr ?? "Persisted remote destination path is invalid.", "No remote upload started.");
        }

        var serial = validatedSerial.Value;
        var remoteDest = parsedRemoteDest.Value;

        if (remoteDest.IsProtectedSystemRoot)
        {
            return FailJob(job, $"Uploading to protected root '{remoteDest.Value}' is prohibited.", "No remote file modified.");
        }

        if (AndroidStoragePolicy.IsSystemReadOnlyHierarchy(remoteDest.Parent))
        {
            return FailJob(job, $"Path '{remoteDest.Parent.Value}' lies within a protected read-only system hierarchy.", "No remote file modified.");
        }

        if (AndroidStoragePolicy.IsAppSandboxRestricted(remoteDest.Parent))
        {
            return FailJob(job, $"Path '{remoteDest.Parent.Value}' lies within a restricted Android app sandbox.", "No remote file modified.");
        }

        if (string.IsNullOrWhiteSpace(job.SourcePath) || !Path.IsPathFullyQualified(job.SourcePath) || !File.Exists(job.SourcePath))
        {
            return FailJob(job, "Host source file no longer exists.", "No remote upload started.");
        }

        var sourceInfo = new FileInfo(job.SourcePath);
        var totalBytes = sourceInfo.Length;

        // 1. Check mount restrictions using the exact same mount-matching rules as FileManagerService.
        var mountsRes = await mutationClient.GetMountsAsync(serial, jobToken).ConfigureAwait(false);
        if (mountsRes.IsSuccess)
        {
            var mount = AndroidStoragePolicy.FindMountForPath(mountsRes.Value, remoteDest.Parent);
            if (mount is not null)
            {
                if (mount.IsReadOnly)
                {
                    return FailJob(job, $"Target mount '{mount.MountPoint}' ({mount.FilesystemType}) is mounted read-only.", "No remote file modified.");
                }

                if (!mount.SupportsFilesOver4Gb && totalBytes > AndroidStoragePolicy.Fat32MaxFileBytes)
                {
                    return FailJob(job, $"Target mount '{mount.MountPoint}' uses {mount.FilesystemType}, which does not support files larger than 4 GiB.", "No remote file modified.");
                }
            }
        }

        // 2. Compute local SHA-256 of host source before streaming.
        string localSha256;
        await using (var hashFs = new FileStream(job.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true))
        {
            var hash = await SHA256.HashDataAsync(hashFs, jobToken).ConfigureAwait(false);
            localSha256 = Convert.ToHexString(hash);
        }

        job = job with { TotalBytes = totalBytes, LocalSha256 = localSha256, UpdatedAt = _timeProvider.GetUtcNow() };
        await SaveAndPublishAsync(job, CancellationToken.None).ConfigureAwait(false);

        // 3. Explicit remote conflict resolution (never silently overwrite).
        var effectiveRemote = remoteDest;
        ConfirmationRequest? overwriteConfirmation = null;
        RemoteFileIdentity? confirmedRemoteIdentity = null;
        var remoteStat = await syncClient.StatAsync(serial, effectiveRemote, followSymlinks: false, jobToken).ConfigureAwait(false);
        if (!remoteStat.IsSuccess)
        {
            return ClassifyFailureJob(job, remoteStat.Error, "No remote file modified.", jobToken);
        }

        if (remoteStat.Value.Exists)
        {
            switch (job.ConflictPolicy)
            {
                case TransferConflictPolicy.Skip:
                {
                    var now = _timeProvider.GetUtcNow();
                    return job with
                    {
                        State = TransferJobState.Completed,
                        TransferredBytes = 0,
                        IntegrityStatus = TransferIntegrityStatus.None,
                        PartialFileState = "Skipped: remote destination already exists (policy: Skip).",
                        UpdatedAt = now,
                        CompletedAt = now,
                    };
                }

                case TransferConflictPolicy.Rename:
                {
                    var uniqueRemote = await ResolveUniqueRemotePathAsync(serial, effectiveRemote, jobToken).ConfigureAwait(false);
                    if (uniqueRemote is null)
                    {
                        return FailJob(job, "Could not generate a unique non-colliding remote filename.", "No remote file modified.");
                    }

                    effectiveRemote = uniqueRemote.Value;
                    job = job with { DestinationPath = effectiveRemote.Value, UpdatedAt = _timeProvider.GetUtcNow() };
                    await SaveAndPublishAsync(job, CancellationToken.None).ConfigureAwait(false);
                    break;
                }

                case TransferConflictPolicy.OverwriteWithConfirmation:
                {
                    if (remoteStat.Value.IsDirectory)
                    {
                        return FailJob(job, $"Remote destination '{effectiveRemote.Value}' is a directory and cannot be overwritten by a file.", "No remote file modified.");
                    }

                    confirmedRemoteIdentity = new RemoteFileIdentity(remoteStat.Value.Size, remoteStat.Value.ModifiedAt, remoteStat.Value.Inode);
                    overwriteConfirmation = new ConfirmationRequest
                    {
                        Title = "Confirm Remote File Overwrite",
                        Message = $"Remote file '{effectiveRemote.FileName}' already exists on the device. Overwrite it?",
                        Risk = RiskLevel.Medium,
                        DataLossPossible = true,
                        ConfirmButtonText = "Overwrite Remote File",
                        DeviceSerial = job.DeviceSerial,
                        Details =
                        [
                            $"Host source: {job.SourcePath}",
                            $"Remote destination: {effectiveRemote.Value}",
                            "Data loss: Existing remote file content will be replaced.",
                        ],
                    };
                    break;
                }
            }
        }

        // 4. Execute upload through central OperationEngine.
        long bytesSent = 0;
        var integrity = TransferIntegrityStatus.None;
        string? partialNote = null;

        var definition = new OperationDefinition<TransferJob>
        {
            Name = $"Upload '{Path.GetFileName(job.SourcePath)}'",
            Category = OperationCategory.FileTransfer,
            Risk = overwriteConfirmation is not null ? RiskLevel.Medium : RiskLevel.None,
            DeviceSerial = job.DeviceSerial,
            LockMode = DeviceLockMode.Exclusive,
            Confirmation = overwriteConfirmation,
            ExecuteAsync = async ctx =>
            {
                job = job with { OperationId = ctx.OperationId, UpdatedAt = _timeProvider.GetUtcNow() };
                await SaveAndPublishAsync(job, CancellationToken.None).ConfigureAwait(false);

                // Synchronized boundary: block starting remote SEND if shutdown has already sealed active jobs as Interrupted.
                if (!TryEnterFinalizationReadLock())
                {
                    partialNote = "Upload aborted before remote write due to shutdown or cancellation.";
                    return Result<TransferJob>.Failure(ErrorCode.Cancelled, "Transfer was cancelled or interrupted before remote upload.");
                }

                try
                {
                    if (_shutdownInterruptedSealed
                        || Volatile.Read(ref _disposed) != 0
                        || _shutdownCts.IsCancellationRequested
                        || ctx.CancellationToken.IsCancellationRequested)
                    {
                        partialNote = "Upload aborted before remote write due to shutdown or cancellation.";
                        return Result<TransferJob>.Failure(ErrorCode.Cancelled, "Transfer was cancelled or interrupted before remote upload.");
                    }
                }
                finally
                {
                    _finalizationGate.ExitReadLock();
                }

                // For confirmed remote overwrites, re-verify the remote target has not changed or vanished since confirmation.
                if (confirmedRemoteIdentity is not null)
                {
                    var recheck = await syncClient.StatAsync(serial, effectiveRemote, followSymlinks: false, ctx.CancellationToken)
                        .ConfigureAwait(false);
                    if (!recheck.IsSuccess)
                    {
                        partialNote = "Could not re-verify remote destination identity before confirmed overwrite.";
                        return Result<TransferJob>.Failure(recheck.Error);
                    }

                    var currentRemoteId = recheck.Value.Exists && !recheck.Value.IsDirectory
                        ? new RemoteFileIdentity(recheck.Value.Size, recheck.Value.ModifiedAt, recheck.Value.Inode)
                        : null;
                    if (currentRemoteId != confirmedRemoteIdentity)
                    {
                        partialNote = "Confirmed overwrite aborted before sending bytes because remote destination changed.";
                        return Result<TransferJob>.Failure(
                            ErrorCode.ValidationFailed,
                            $"Confirmed overwrite aborted: remote destination '{effectiveRemote.Value}' changed or disappeared after confirmation.");
                    }
                }

                var progress = new SyncProgressAdapter(p =>
                {
                    bytesSent = p.BytesTransferred;
                    ctx.ReportProgress(p.Percentage, $"Uploading {effectiveRemote.FileName} ({p.BytesTransferred:N0} B)...");
                    PublishProgressInMemory(job.Id, p.BytesTransferred);
                });

                await using var srcFs = new FileStream(job.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
                var sendRes = await syncClient.SendFileAsync(
                    serial,
                    srcFs,
                    totalBytes,
                    effectiveRemote,
                    unixMode: 0x81A4,
                    modifiedAt: sourceInfo.LastWriteTimeUtc,
                    progress: progress,
                    cancellationToken: ctx.CancellationToken).ConfigureAwait(false);

                if (!sendRes.IsSuccess)
                {
                    partialNote = sendRes.Error.Code == ErrorCode.Cancelled
                        ? "Upload cancelled mid-stream; remote destination may contain incomplete bytes until overwritten or removed."
                        : "Upload failed before device OKAY acknowledgement; remote destination should be treated as incomplete.";
                    return Result<TransferJob>.Failure(sendRes.Error);
                }

                bytesSent = sendRes.Value;
                if (bytesSent != totalBytes)
                {
                    integrity = TransferIntegrityStatus.VerificationFailed;
                    partialNote = "Host source file size changed during upload; remote file should be treated as inconsistent.";
                    return Result<TransferJob>.Failure(
                        ErrorCode.VerificationFailed,
                        $"Uploaded byte count mismatch: expected {totalBytes} B from host file, sent {bytesSent} B.");
                }

                // Post-upload size and file-kind verification via ADB Sync Stat.
                var verifyStat = await syncClient.StatAsync(serial, effectiveRemote, followSymlinks: true, ctx.CancellationToken)
                    .ConfigureAwait(false);
                if (!verifyStat.IsSuccess || !verifyStat.Value.Exists || !verifyStat.Value.IsRegularFile || verifyStat.Value.Size != totalBytes)
                {
                    integrity = TransferIntegrityStatus.VerificationFailed;
                    partialNote = "Remote size verification failed after upload.";
                    return Result<TransferJob>.Failure(
                        ErrorCode.VerificationFailed,
                        $"Remote file size verification failed after upload (expected {totalBytes} B, remote reported {(verifyStat.IsSuccess ? verifyStat.Value.Size.ToString() : "unavailable")}).");
                }

                integrity = TransferIntegrityStatus.HashCalculated;
                partialNote = "Upload acknowledged with OKAY and remote size verified.";
                ctx.LogInfo($"Uploaded '{effectiveRemote.Value}' ({bytesSent} B, {integrity}, local SHA-256={localSha256}).");

                TransferJob completedUpload;
                if (!TryEnterFinalizationReadLock())
                {
                    return Result<TransferJob>.Failure(
                        ErrorCode.Cancelled,
                        "Transfer was sealed as Interrupted during shutdown before completion was recorded.");
                }

                try
                {
                    if (_shutdownInterruptedSealed)
                    {
                        return Result<TransferJob>.Failure(
                            ErrorCode.Cancelled,
                            "Transfer was sealed as Interrupted during shutdown before completion was recorded.");
                    }

                    var now = _timeProvider.GetUtcNow();
                    completedUpload = job with
                    {
                        OperationId = ctx.OperationId,
                        DestinationPath = effectiveRemote.Value,
                        TransferredBytes = bytesSent,
                        State = TransferJobState.Completed,
                        IntegrityStatus = integrity,
                        LocalSha256 = localSha256,
                        PartialFileState = partialNote,
                        UpdatedAt = now,
                        CompletedAt = now,
                    };

                    lock (_stateLock)
                    {
                        if (_jobs.TryGetValue(job.Id, out var existingInMem) && !existingInMem.IsTerminal)
                        {
                            _jobs[job.Id] = completedUpload;
                        }
                    }
                }
                finally
                {
                    _finalizationGate.ExitReadLock();
                }

                return Result<TransferJob>.Success(completedUpload);
            },
        };

        var (opRecord, outcome) = await operationEngine.RunAsync(definition, jobToken).ConfigureAwait(false);
        return FinalizeJobFromOperation(job, opRecord, outcome, bytesSent, integrity, localSha256, partialNote, jobToken);
    }

    private TransferJob FinalizeJobFromOperation(
        TransferJob job,
        OperationRecord opRecord,
        Result<TransferJob> outcome,
        long bytesTransferred,
        TransferIntegrityStatus integrity,
        string? localSha256,
        string? partialNote,
        CancellationToken jobToken)
    {
        if (outcome.IsSuccess)
        {
            return outcome.Value;
        }

        var now = _timeProvider.GetUtcNow();
        if (outcome.Error.Code == ErrorCode.ConfirmationDeclined)
        {
            return job with
            {
                OperationId = opRecord.Id,
                State = TransferJobState.Cancelled,
                ErrorMessage = "Overwrite declined by user.",
                PartialFileState = "Overwrite declined; existing destination was preserved untouched.",
                UpdatedAt = now,
                CompletedAt = now,
            };
        }

        if (_shutdownCts.IsCancellationRequested)
        {
            return job with
            {
                OperationId = opRecord.Id,
                TransferredBytes = bytesTransferred,
                State = TransferJobState.Interrupted,
                IntegrityStatus = integrity,
                LocalSha256 = localSha256,
                ErrorMessage = "Transfer interrupted during application shutdown.",
                PartialFileState = partialNote ?? "Shutdown occurred mid-transfer; incomplete part file cleaned up.",
                UpdatedAt = now,
                CompletedAt = now,
            };
        }

        if (outcome.Error.Code == ErrorCode.Cancelled || jobToken.IsCancellationRequested)
        {
            if (_pauseRequestedJobs.TryRemove(job.Id, out _))
            {
                return job with
                {
                    OperationId = opRecord.Id,
                    TransferredBytes = 0,
                    State = TransferJobState.Paused,
                    IntegrityStatus = TransferIntegrityStatus.None,
                    LocalSha256 = null,
                    ErrorMessage = null,
                    PartialFileState = "Paused by user; click Resume to continue.",
                    UpdatedAt = now,
                    CompletedAt = null,
                };
            }

            return job with
            {
                OperationId = opRecord.Id,
                TransferredBytes = bytesTransferred,
                State = TransferJobState.Cancelled,
                IntegrityStatus = integrity,
                LocalSha256 = localSha256,
                ErrorMessage = "Transfer was cancelled by user.",
                PartialFileState = partialNote ?? "Cancelled mid-transfer; temporary part file cleaned up.",
                UpdatedAt = now,
                CompletedAt = now,
            };
        }

        return job with
        {
            OperationId = opRecord.Id,
            TransferredBytes = bytesTransferred,
            State = TransferJobState.Failed,
            IntegrityStatus = integrity,
            LocalSha256 = localSha256,
            ErrorMessage = outcome.Error.Message,
            PartialFileState = partialNote ?? "Transfer failed before completion.",
            UpdatedAt = now,
            CompletedAt = now,
        };
    }

    private TransferJob ClassifyFailureJob(TransferJob job, ErrorInfo error, string partialNote, CancellationToken jobToken)
    {
        var now = _timeProvider.GetUtcNow();
        if (_shutdownCts.IsCancellationRequested)
        {
            return job with
            {
                State = TransferJobState.Interrupted,
                ErrorMessage = "Transfer interrupted during application shutdown.",
                PartialFileState = partialNote,
                UpdatedAt = now,
                CompletedAt = now,
            };
        }

        if (error.Code == ErrorCode.Cancelled || jobToken.IsCancellationRequested)
        {
            if (_pauseRequestedJobs.TryRemove(job.Id, out _))
            {
                return job with
                {
                    State = TransferJobState.Paused,
                    TransferredBytes = 0,
                    ErrorMessage = null,
                    PartialFileState = "Paused by user; click Resume to continue.",
                    UpdatedAt = now,
                    CompletedAt = null,
                };
            }

            return job with
            {
                State = TransferJobState.Cancelled,
                ErrorMessage = "Transfer was cancelled.",
                PartialFileState = partialNote,
                UpdatedAt = now,
                CompletedAt = now,
            };
        }

        return FailJob(job, error.Message, partialNote);
    }

    private TransferJob FailJob(TransferJob job, string errorMessage, string partialNote)
    {
        var now = _timeProvider.GetUtcNow();
        return job with
        {
            State = TransferJobState.Failed,
            ErrorMessage = errorMessage,
            PartialFileState = partialNote,
            UpdatedAt = now,
            CompletedAt = now,
        };
    }

    private static string CleanupPartFile(string partPath, string reason)
    {
        try
        {
            if (File.Exists(partPath))
            {
                File.Delete(partPath);
                return $"Temporary part file deleted after {reason}.";
            }

            return $"No temporary part file remained after {reason}.";
        }
        catch (Exception ex)
        {
            return $"Warning: failed to delete temporary part file after {reason} ({ex.Message}).";
        }
    }

    private static string? ResolveUniqueHostPath(string originalPath)
    {
        var dir = Path.GetDirectoryName(originalPath);
        if (string.IsNullOrWhiteSpace(dir))
        {
            return null;
        }

        var fileName = Path.GetFileName(originalPath);
        if (string.IsNullOrEmpty(fileName))
        {
            return null;
        }

        // Preserve leading-dot names (e.g. ".AME" -> ".AME (1)" rather than " (1).AME").
        var dot = fileName.LastIndexOf('.');
        var stem = dot > 0 ? fileName[..dot] : fileName;
        var ext = dot > 0 ? fileName[dot..] : string.Empty;

        for (var i = 1; i <= 9999; i++)
        {
            var candidateName = $"{stem} ({i}){ext}";
            if (LocalDestinationGuard.TryResolveContainedPath(dir, [candidateName], out var candidate, out _)
                && !File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private async Task<RemotePath?> ResolveUniqueRemotePathAsync(
        DeviceSerial serial,
        RemotePath original,
        CancellationToken cancellationToken)
    {
        var name = original.FileName;
        var dot = name.LastIndexOf('.');
        var stem = dot > 0 ? name[..dot] : name;
        var ext = dot > 0 ? name[dot..] : string.Empty;

        for (var i = 1; i <= 9999; i++)
        {
            var candidateName = $"{stem} ({i}){ext}";
            if (!original.Parent.TryCombine(candidateName, out var candidate, out _))
            {
                continue;
            }

            var stat = await syncClient.StatAsync(serial, candidate.Value, followSymlinks: false, cancellationToken).ConfigureAwait(false);
            if (stat.IsSuccess && !stat.Value.Exists)
            {
                return candidate.Value;
            }
        }

        return null;
    }

    private async Task SaveAndPublishAsync(TransferJob job, CancellationToken cancellationToken, long? expectedVersion = null)
    {
        long saveVersion;
        lock (_stateLock)
        {
            if ((_shutdownInterruptedSealed || Volatile.Read(ref _disposed) != 0) && job.State == TransferJobState.Running)
            {
                return;
            }

            if (_jobs.TryGetValue(job.Id, out var existing) && existing.IsTerminal && !ReferenceEquals(existing, job))
            {
                // Never allow a late worker write to overwrite an already-terminal job;
                // retries transition explicitly through RetryJobAsync -> TryRequeueForRetryAsync.
                return;
            }

            if (expectedVersion is long requiredVer)
            {
                if (!_jobVersions.TryGetValue(job.Id, out var currentVer) || currentVer != requiredVer)
                {
                    return;
                }

                saveVersion = requiredVer;
            }
            else
            {
                if (!_jobs.ContainsKey(job.Id))
                {
                    _jobOrder.Add(job.Id);
                }

                _jobs[job.Id] = job;
                saveVersion = BumpJobVersionLocked(job.Id);
            }
        }

        bool saved;
        try
        {
            await _persistGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                lock (_stateLock)
                {
                    if ((_shutdownInterruptedSealed || Volatile.Read(ref _disposed) != 0) && job.State == TransferJobState.Running)
                    {
                        return;
                    }

                    if (_jobs.TryGetValue(job.Id, out var latest) && latest.IsTerminal && !ReferenceEquals(latest, job))
                    {
                        return;
                    }

                    if (_jobVersions.TryGetValue(job.Id, out var latestVer) && latestVer != saveVersion)
                    {
                        return;
                    }
                }

                saved = await repository.SaveAsync(job, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _persistGate.Release();
            }
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (saved)
        {
            JobUpdated?.Invoke(this, job);
        }
    }

    private long BumpJobVersionLocked(Guid jobId)
    {
        var next = _jobVersions.GetValueOrDefault(jobId) + 1;
        _jobVersions[jobId] = next;
        return next;
    }

    private void PublishProgressInMemory(Guid jobId, long transferredBytes)
    {
        TransferJob? updated = null;
        lock (_stateLock)
        {
            if (_jobs.TryGetValue(jobId, out var existing) && existing.State == TransferJobState.Running)
            {
                updated = existing with
                {
                    TransferredBytes = transferredBytes,
                    UpdatedAt = _timeProvider.GetUtcNow(),
                };
                _jobs[jobId] = updated;
            }
        }

        if (updated is not null)
        {
            JobUpdated?.Invoke(this, updated);
        }
    }

    private void SignalWaiter(TransferJob terminalJob)
    {
        if (_jobWaiters.TryGetValue(terminalJob.Id, out var tcs))
        {
            tcs.TrySetResult(terminalJob);
        }
    }

    private void CleanupJobCts(Guid jobId, CancellationTokenSource? expectedCts)
    {
        if (expectedCts is null)
        {
            return;
        }

        lock (_stateLock)
        {
            _activeJobCts.Remove(expectedCts);
            if (_jobCancellations.TryGetValue(jobId, out var current) && ReferenceEquals(current, expectedCts))
            {
                _jobCancellations.TryRemove(new KeyValuePair<Guid, CancellationTokenSource>(jobId, expectedCts));
            }
        }

        expectedCts.Dispose();
    }

    private static async Task<TransferJob?> WaitWithCancellationAsync(Task<TransferJob> task, CancellationToken cancellationToken)
    {
        return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private bool TryEnterFinalizationReadLock()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        try
        {
            _finalizationGate.EnterReadLock();
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    private static bool MatchesConfirmedHostIdentityFast(string path, HostFileIdentity expected)
    {
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            var info = new FileInfo(path);
            if (info.Length != expected.Length || new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero) != expected.LastWriteTimeUtc)
            {
                return false;
            }

            // For files <= 4 MiB, re-verify full SHA-256 directly inside the shared read lock (< 2 ms on SSD)
            // to catch even same-length, same-mtime-tick replacements; larger files already passed full identity
            // check immediately prior to acquiring the read lock.
            if (info.Length <= 4L * 1024 * 1024)
            {
                var recheck = TryCaptureHostFileIdentity(path);
                return recheck == expected;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static HostFileIdentity? TryCaptureHostFileIdentity(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var info = new FileInfo(path);
            var length = info.Length;
            var mtime = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            string fingerprint;
            if (length <= 128L * 1024 * 1024)
            {
                fingerprint = Convert.ToHexString(SHA256.HashData(fs));
            }
            else
            {
                const int sampleSize = 64 * 1024;
                var head = new byte[sampleSize];
                var tail = new byte[sampleSize];
                var headRead = fs.Read(head, 0, sampleSize);
                fs.Seek(Math.Max(0, length - sampleSize), SeekOrigin.Begin);
                var tailRead = fs.Read(tail, 0, sampleSize);

                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                hasher.AppendData(BitConverter.GetBytes(length));
                hasher.AppendData(head.AsSpan(0, headRead));
                hasher.AppendData(tail.AsSpan(0, tailRead));
                fingerprint = Convert.ToHexString(hasher.GetHashAndReset());
            }

            return new HostFileIdentity(length, mtime, fingerprint);
        }
        catch
        {
            return null;
        }
    }

    private sealed record HostFileIdentity(long Length, DateTimeOffset LastWriteTimeUtc, string FingerprintSha256);

    private sealed record RemoteFileIdentity(long Size, DateTimeOffset? ModifiedAt, ulong? Inode);

    private sealed record DeviceQueueWorker(Channel<Guid> Channel, Task WorkerTask);

    private sealed class SyncProgressAdapter(Action<TransferProgress> callback) : IProgress<TransferProgress>
    {
        public void Report(TransferProgress value) => callback(value);
    }
}
