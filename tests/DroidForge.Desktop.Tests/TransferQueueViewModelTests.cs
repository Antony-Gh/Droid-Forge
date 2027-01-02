using DroidForge.Application.Services;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;
using DroidForge.Desktop.ViewModels;
using DroidForge.Modules;
using Xunit;

namespace DroidForge.Desktop.Tests;

public sealed class TransferQueueViewModelTests
{
    [Fact]
    public void InitialQueueLoading_LoadsAllSixPersistedStatesDistinctly()
    {
        var t0 = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        var queue = new ObservableFakeTransferQueueService();
        queue.Seed(
            MakeJob("DEV_A", TransferDirection.Download, TransferJobState.Queued, t0),
            MakeJob("DEV_A", TransferDirection.Upload, TransferJobState.Running, t0.AddSeconds(1), totalBytes: 2048, transferredBytes: 1024),
            MakeJob("DEV_A", TransferDirection.Download, TransferJobState.Completed, t0.AddSeconds(2), totalBytes: 4096, transferredBytes: 4096, integrity: TransferIntegrityStatus.HashCalculated),
            MakeJob("DEV_A", TransferDirection.Upload, TransferJobState.Failed, t0.AddSeconds(3), error: "Connection dropped"),
            MakeJob("DEV_A", TransferDirection.Download, TransferJobState.Cancelled, t0.AddSeconds(4), error: "User cancelled"),
            MakeJob("DEV_A", TransferDirection.Download, TransferJobState.Interrupted, t0.AddSeconds(5), error: "App closed mid-transfer", partialNote: "Orphaned part file removed."));

        var registry = new QueueTestDeviceRegistry();
        registry.SetDevices(MakeDevice("DEV_A", "Galaxy S20 FE"));
        var workspace = new WorkspaceContext { MaskSerialNumbers = false };

        using var vm = new TransferQueueViewModel(queue, registry, workspace, new DirectDispatcher());

        Assert.Equal(6, vm.VisibleJobs.Count);
        Assert.Equal(1, vm.RunningCount);
        Assert.Equal(1, vm.QueuedCount);
        Assert.Equal(2, vm.ActiveCount);
        Assert.Equal(1, vm.CompletedCount);
        Assert.Equal(2, vm.AttentionCount); // Failed + Interrupted
        Assert.True(vm.HasTerminalJobs);
        Assert.True(vm.HasPendingQueuedJobs);

        // Verify strict visual distinction across all 6 states
        Assert.Single(vm.VisibleJobs, j => j.IsQueued && j.StateLabel == "Queued");
        Assert.Single(vm.VisibleJobs, j => j.IsRunning && j.StateLabel == "Running");
        Assert.Single(vm.VisibleJobs, j => j.IsCompleted && j.StateLabel == "Completed");
        Assert.Single(vm.VisibleJobs, j => j.IsFailed && !j.IsInterrupted && !j.IsCancelled && j.StateLabel == "Failed");
        Assert.Single(vm.VisibleJobs, j => j.IsCancelled && !j.IsFailed && j.StateLabel == "Cancelled");
        Assert.Single(vm.VisibleJobs, j => j.IsInterrupted && !j.IsFailed && j.StateLabel == "Interrupted");
    }

    [Fact]
    public void ProgressUpdates_NeverReport100PercentWhileRunning_AndComputeSpeedOnlyFromObservedDelta()
    {
        var t0 = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var queue = new ObservableFakeTransferQueueService();
        var job = MakeJob("DEV_A", TransferDirection.Download, TransferJobState.Running, t0, totalBytes: 4 * 1024 * 1024, transferredBytes: 0);
        queue.Seed(job);

        var registry = new QueueTestDeviceRegistry();
        registry.SetDevices(MakeDevice("DEV_A", "Pixel 9"));
        using var vm = new TransferQueueViewModel(queue, registry, new WorkspaceContext(), new DirectDispatcher());

        var item = Assert.Single(vm.VisibleJobs);
        Assert.False(item.HasSpeed); // No simulated speed on initial sample!

        // Advance 1 MiB in 0.5 s -> observed speed ~2.0 MB/s
        queue.EmitUpdate(job with { TransferredBytes = 1024 * 1024, UpdatedAt = t0.AddMilliseconds(500) });
        Assert.True(item.HasSpeed);
        Assert.Contains("MB/s", item.SpeedDisplay, StringComparison.Ordinal);
        Assert.Equal(25.0, item.DisplayProgressValue);
        Assert.Equal("25%", item.ProgressPercentDisplay);

        // Even when TransferredBytes == TotalBytes while STILL Running (flushing/hashing/waiting for DONE),
        // UI MUST NOT claim 100% completion!
        queue.EmitUpdate(job with { TransferredBytes = 4 * 1024 * 1024, UpdatedAt = t0.AddSeconds(2) });
        Assert.True(item.IsRunning);
        Assert.Equal(99.0, item.DisplayProgressValue);
        Assert.Equal("Verifying (99%)", item.ProgressPercentDisplay);

        // Once verified Completed -> NOW reports 100% and clears active speed!
        queue.EmitUpdate(job with
        {
            State = TransferJobState.Completed,
            TransferredBytes = 4 * 1024 * 1024,
            IntegrityStatus = TransferIntegrityStatus.HashCalculated,
            LocalSha256 = new string('A', 64),
            CompletedAt = t0.AddSeconds(2.2),
            UpdatedAt = t0.AddSeconds(2.2),
        });
        Assert.True(item.IsCompleted);
        Assert.Equal(100.0, item.DisplayProgressValue);
        Assert.Equal("100%", item.ProgressPercentDisplay);
        Assert.False(item.HasSpeed);
    }

    [Fact]
    public void IntegrityStatuses_AccuratelyDistinguishSizeVerifiedHashCalculatedHashVerifiedAndFailed()
    {
        var t0 = DateTimeOffset.UtcNow;
        var hash = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";
        var queue = new ObservableFakeTransferQueueService();
        queue.Seed(
            MakeJob("DEV_A", TransferDirection.Download, TransferJobState.Completed, t0, integrity: TransferIntegrityStatus.SizeVerified),
            MakeJob("DEV_A", TransferDirection.Download, TransferJobState.Completed, t0.AddSeconds(1), integrity: TransferIntegrityStatus.HashCalculated, sha256: hash),
            MakeJob("DEV_A", TransferDirection.Download, TransferJobState.Completed, t0.AddSeconds(2), integrity: TransferIntegrityStatus.HashVerified, sha256: hash),
            MakeJob("DEV_A", TransferDirection.Download, TransferJobState.Failed, t0.AddSeconds(3), integrity: TransferIntegrityStatus.VerificationFailed, error: "SHA-256 mismatch"));

        using var vm = new TransferQueueViewModel(queue, new QueueTestDeviceRegistry(), new WorkspaceContext(), new DirectDispatcher());

        var sizeOnly = vm.VisibleJobs.Single(j => j.IntegrityStatus == TransferIntegrityStatus.SizeVerified);
        Assert.True(sizeOnly.IsIntegritySizeVerified);
        Assert.Equal("Size Verified", sizeOnly.IntegrityBadgeText);

        var hashCalc = vm.VisibleJobs.Single(j => j.IntegrityStatus == TransferIntegrityStatus.HashCalculated);
        Assert.True(hashCalc.IsIntegrityHashCalculated);
        Assert.False(hashCalc.IsIntegrityHashVerified);
        Assert.Equal("SHA-256 Calculated (Local)", hashCalc.IntegrityBadgeText);
        Assert.Contains("0123456789ABCDEF", hashCalc.ShortSha256Display, StringComparison.Ordinal);

        var hashVer = vm.VisibleJobs.Single(j => j.IntegrityStatus == TransferIntegrityStatus.HashVerified);
        Assert.True(hashVer.IsIntegrityHashVerified);
        Assert.Equal("SHA-256 Verified", hashVer.IntegrityBadgeText);

        var verFail = vm.VisibleJobs.Single(j => j.IntegrityStatus == TransferIntegrityStatus.VerificationFailed);
        Assert.True(verFail.IsIntegrityVerificationFailed);
        Assert.Equal("Verification Failed", verFail.IntegrityBadgeText);
    }

    [Fact]
    public async Task CancelAndRetryEligibility_EnforceServiceStateTransitions()
    {
        var t0 = DateTimeOffset.UtcNow;
        var queued = MakeJob("DEV_A", TransferDirection.Download, TransferJobState.Queued, t0);
        var running = MakeJob("DEV_A", TransferDirection.Download, TransferJobState.Running, t0.AddSeconds(1));
        var completed = MakeJob("DEV_A", TransferDirection.Download, TransferJobState.Completed, t0.AddSeconds(2));
        var failed = MakeJob("DEV_A", TransferDirection.Upload, TransferJobState.Failed, t0.AddSeconds(3), error: "EOF");
        var cancelled = MakeJob("DEV_A", TransferDirection.Download, TransferJobState.Cancelled, t0.AddSeconds(4));
        var interrupted = MakeJob("DEV_A", TransferDirection.Download, TransferJobState.Interrupted, t0.AddSeconds(5), partialNote: "Cleaned up 1 orphaned part file.");

        var queue = new ObservableFakeTransferQueueService();
        queue.Seed(queued, running, completed, failed, cancelled, interrupted);

        using var vm = new TransferQueueViewModel(queue, new QueueTestDeviceRegistry(), new WorkspaceContext(), new DirectDispatcher());

        // Cancel eligibility: ONLY Queued & Running
        Assert.True(vm.VisibleJobs.Single(j => j.JobId == queued.Id).CanCancel);
        Assert.True(vm.VisibleJobs.Single(j => j.JobId == running.Id).CanCancel);
        Assert.False(vm.VisibleJobs.Single(j => j.JobId == completed.Id).CanCancel);
        Assert.False(vm.VisibleJobs.Single(j => j.JobId == failed.Id).CanCancel);
        Assert.False(vm.VisibleJobs.Single(j => j.JobId == cancelled.Id).CanCancel);
        Assert.False(vm.VisibleJobs.Single(j => j.JobId == interrupted.Id).CanCancel);

        // Retry eligibility: ONLY Failed, Cancelled, Interrupted
        Assert.False(vm.VisibleJobs.Single(j => j.JobId == queued.Id).CanRetry);
        Assert.False(vm.VisibleJobs.Single(j => j.JobId == running.Id).CanRetry);
        Assert.False(vm.VisibleJobs.Single(j => j.JobId == completed.Id).CanRetry);
        Assert.True(vm.VisibleJobs.Single(j => j.JobId == failed.Id).CanRetry);
        Assert.True(vm.VisibleJobs.Single(j => j.JobId == cancelled.Id).CanRetry);
        Assert.True(vm.VisibleJobs.Single(j => j.JobId == interrupted.Id).CanRetry);

        // Execute Cancel & Retry commands
        await vm.VisibleJobs.Single(j => j.JobId == running.Id).CancelCommand.ExecuteAsync(null);
        Assert.Contains(running.Id, queue.CancelledIds);

        await vm.VisibleJobs.Single(j => j.JobId == interrupted.Id).RetryCommand.ExecuteAsync(null);
        Assert.Contains(interrupted.Id, queue.RetriedIds);

        // Execute StartQueuedJobs
        vm.StartQueuedJobsCommand.Execute(null);
        Assert.Equal(1, queue.StartQueuedCalls);
    }

    [Fact]
    public void MultiDeviceIsolation_DistinguishesDevicesAndFiltersCleanly()
    {
        var t0 = DateTimeOffset.UtcNow;
        var jobA = MakeJob("DEV_A", TransferDirection.Download, TransferJobState.Running, t0);
        var jobB = MakeJob("DEV_B", TransferDirection.Upload, TransferJobState.Queued, t0.AddSeconds(1));

        var queue = new ObservableFakeTransferQueueService();
        queue.Seed(jobA, jobB);

        var registry = new QueueTestDeviceRegistry();
        registry.SetDevices(MakeDevice("DEV_A", "Galaxy S20 FE"), MakeDevice("DEV_B", "Pixel 9"));
        registry.SelectDevice("DEV_A");
        var workspace = new WorkspaceContext { MaskSerialNumbers = false };

        using var vm = new TransferQueueViewModel(queue, registry, workspace, new DirectDispatcher());

        Assert.Equal(2, vm.VisibleJobs.Count);
        Assert.Contains(vm.VisibleJobs, j => j.DeviceSerial == "DEV_A" && j.DeviceDisplay.Contains("Galaxy S20 FE", StringComparison.Ordinal));
        Assert.Contains(vm.VisibleJobs, j => j.DeviceSerial == "DEV_B" && j.DeviceDisplay.Contains("Pixel 9", StringComparison.Ordinal));

        // Filter to selected device only -> shows only DEV_A
        vm.ShowSelectedDeviceOnly = true;
        var onlyA = Assert.Single(vm.VisibleJobs);
        Assert.Equal("DEV_A", onlyA.DeviceSerial);

        // Switch selected device to DEV_B -> updates filter automatically
        registry.SelectDevice("DEV_B");
        var onlyB = Assert.Single(vm.VisibleJobs);
        Assert.Equal("DEV_B", onlyB.DeviceSerial);

        // Unfilter -> both devices remain isolated and intact
        vm.ShowSelectedDeviceOnly = false;
        queue.EmitUpdate(jobA with { State = TransferJobState.Failed, ErrorMessage = "DEV_A unplugged" });
        Assert.Equal(TransferJobState.Failed, vm.VisibleJobs.Single(j => j.JobId == jobA.Id).State);
        Assert.Equal(TransferJobState.Queued, vm.VisibleJobs.Single(j => j.JobId == jobB.Id).State);
    }

    [Fact]
    public void ReopeningPageAndDuplicateSubscriptionPrevention_MaintainSingleSubscriberAndReloadPersistedJobs()
    {
        var queue = new ObservableFakeTransferQueueService();
        var workspace = new WorkspaceContext();
        using var vm = new TransferQueueViewModel(queue, new QueueTestDeviceRegistry(), workspace, new DirectDispatcher());

        Assert.Equal(1, queue.JobUpdatedSubscriberCount);

        // Simulate navigating away and reopening File Manager repeatedly + calling Activate() directly.
        workspace.NavigateTo(NavigationSectionId.Dashboard);
        workspace.NavigateTo(NavigationSectionId.FileManager);
        workspace.NavigateTo(NavigationSectionId.Settings);
        workspace.NavigateTo(NavigationSectionId.FileManager);
        vm.Activate();
        vm.Activate();

        // Strictly ONE subscription — never duplicated!
        Assert.Equal(1, queue.JobUpdatedSubscriberCount);

        // Seed a persisted job directly into the service (simulating recovery/external enqueue) and reopen File Manager.
        var recovered = MakeJob("DEV_A", TransferDirection.Download, TransferJobState.Interrupted, DateTimeOffset.UtcNow);
        queue.Seed(recovered);

        workspace.NavigateTo(NavigationSectionId.Dashboard);
        workspace.NavigateTo(NavigationSectionId.FileManager);

        var loaded = Assert.Single(vm.VisibleJobs);
        Assert.Equal(recovered.Id, loaded.JobId);
        Assert.True(loaded.IsInterrupted);
    }

    [Fact]
    public void Dispose_UnsubscribesAllHandlersAndIgnoresLateUpdates()
    {
        var queue = new ObservableFakeTransferQueueService();
        var workspace = new WorkspaceContext();
        var vm = new TransferQueueViewModel(queue, new QueueTestDeviceRegistry(), workspace, new DirectDispatcher());

        Assert.Equal(1, queue.JobUpdatedSubscriberCount);
        vm.Dispose();
        Assert.Equal(0, queue.JobUpdatedSubscriberCount);

        // Late updates after disposal must not throw or mutate VisibleJobs.
        queue.EmitUpdate(MakeJob("DEV_A", TransferDirection.Download, TransferJobState.Running, DateTimeOffset.UtcNow));
        Assert.Empty(vm.VisibleJobs);
    }

    [Fact]
    public async Task ClearTerminalJobsAndServiceExceptions_HandleErrorsGracefullyWithoutCrashing()
    {
        var t0 = DateTimeOffset.UtcNow;
        var active = MakeJob("DEV_A", TransferDirection.Download, TransferJobState.Running, t0);
        var done = MakeJob("DEV_A", TransferDirection.Download, TransferJobState.Completed, t0.AddSeconds(1));
        var failed = MakeJob("DEV_A", TransferDirection.Upload, TransferJobState.Failed, t0.AddSeconds(2), error: "Disk full");

        var queue = new ObservableFakeTransferQueueService();
        queue.Seed(active, done, failed);

        using var vm = new TransferQueueViewModel(queue, new QueueTestDeviceRegistry(), new WorkspaceContext(), new DirectDispatcher());
        Assert.Equal(3, vm.VisibleJobs.Count);

        // 1. Service exceptions are caught cleanly into QueueErrorMessage!
        queue.ThrowOnCancel = new InvalidOperationException("Cancel fault");
        await vm.CancelJobAsync(active.Id);
        Assert.True(vm.HasQueueError);
        Assert.Contains("Cancel fault", vm.QueueErrorMessage, StringComparison.Ordinal);

        queue.ThrowOnRetry = new InvalidOperationException("Retry fault");
        await vm.RetryJobAsync(failed.Id);
        Assert.Contains("Retry fault", vm.QueueErrorMessage, StringComparison.Ordinal);

        queue.ThrowOnClear = new InvalidOperationException("Clear fault");
        await vm.ClearTerminalJobsCommand.ExecuteAsync(null);
        Assert.Contains("Clear fault", vm.QueueErrorMessage, StringComparison.Ordinal);

        // 2. Normal ClearTerminalJobs removes Completed & Failed while preserving active Running job!
        queue.ThrowOnClear = null;
        await vm.ClearTerminalJobsCommand.ExecuteAsync(null);
        Assert.False(vm.HasQueueError);
        var remaining = Assert.Single(vm.VisibleJobs);
        Assert.Equal(active.Id, remaining.JobId);
        Assert.False(vm.HasTerminalJobs);
    }

    [Fact]
    public void PausedBatchAndDeviceCounterScope_AndStalledSpeedDecay_ReflectTruthfully()
    {
        var t0 = new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);
        var pausedA = MakeJob("DEV_A", TransferDirection.Download, TransferJobState.Paused, t0, totalBytes: 1024);
        var runningB = MakeJob("DEV_B", TransferDirection.Download, TransferJobState.Running, t0, totalBytes: 4 * 1024 * 1024, transferredBytes: 0);

        var queue = new ObservableFakeTransferQueueService();
        queue.Seed(pausedA, runningB);

        var registry = new QueueTestDeviceRegistry();
        registry.SetDevices(MakeDevice("DEV_A", "Galaxy S20"), MakeDevice("DEV_B", "Pixel 9"));
        registry.SelectDevice("DEV_A");

        using var vm = new TransferQueueViewModel(queue, registry, new WorkspaceContext(), new DirectDispatcher());

        // Batch containing only Paused job must NOT report "Completed", and must be cancellable.
        var pausedGroup = vm.VisibleGroups.Single(g => g.DeviceSerial == "DEV_A");
        Assert.Equal(1, pausedGroup.PausedCount);
        Assert.True(pausedGroup.HasPausedJobs);
        Assert.True(pausedGroup.CanCancelBatch);
        Assert.Equal("1 paused", pausedGroup.BatchStatusText);

        // Filtering to DEV_A scopes counters to DEV_A only.
        vm.ShowSelectedDeviceOnly = true;
        Assert.Equal(1, vm.PausedCount);
        Assert.Equal(0, vm.RunningCount);

        // On DEV_B running item, advance 1 MiB in 0.5s -> active speed; then stall 3s -> speed/ETA cleared;
        // reaching 100% of totalBytes while still Running ("Verifying (99%)") -> active speed cleared.
        vm.ShowSelectedDeviceOnly = false;
        var itemB = vm.VisibleJobs.Single(j => j.JobId == runningB.Id);
        queue.EmitUpdate(runningB with { TransferredBytes = 1024 * 1024, UpdatedAt = t0.AddMilliseconds(500) });
        Assert.True(itemB.HasSpeed);

        queue.EmitUpdate(runningB with { TransferredBytes = 1024 * 1024, UpdatedAt = t0.AddSeconds(3.5) });
        Assert.False(itemB.HasSpeed);
        Assert.Equal(string.Empty, itemB.EtaDisplay);

        queue.EmitUpdate(runningB with { TransferredBytes = 2 * 1024 * 1024, UpdatedAt = t0.AddSeconds(4.0) });
        Assert.True(itemB.HasSpeed);

        queue.EmitUpdate(runningB with { TransferredBytes = 4 * 1024 * 1024, UpdatedAt = t0.AddSeconds(4.5) });
        Assert.Equal("Verifying (99%)", itemB.ProgressPercentDisplay);
        Assert.False(itemB.HasSpeed);
    }

    private static TransferJob MakeJob(
        string serial,
        TransferDirection direction,
        TransferJobState state,
        DateTimeOffset createdAt,
        long? totalBytes = 1024,
        long transferredBytes = 0,
        TransferIntegrityStatus integrity = TransferIntegrityStatus.None,
        string? sha256 = null,
        string? error = null,
        string? partialNote = null) => new()
        {
            Id = Guid.NewGuid(),
            DeviceSerial = serial,
            Direction = direction,
            SourcePath = direction == TransferDirection.Download ? "/storage/emulated/0/Download/file.bin" : @"E:\host\file.bin",
            DestinationPath = direction == TransferDirection.Download ? @"E:\downloads\file.bin" : "/storage/emulated/0/Download/file.bin",
            TotalBytes = totalBytes,
            TransferredBytes = transferredBytes,
            State = state,
            IntegrityStatus = integrity,
            LocalSha256 = sha256,
            ErrorMessage = error,
            PartialFileState = partialNote,
            CreatedAt = createdAt,
            UpdatedAt = createdAt,
            CompletedAt = state is TransferJobState.Completed or TransferJobState.Failed or TransferJobState.Cancelled or TransferJobState.Interrupted
                ? createdAt.AddSeconds(2)
                : null,
        };

    private static AndroidDevice MakeDevice(string serial, string model) => new()
    {
        Serial = serial,
        Engine = DeviceEngine.Adb,
        Status = DeviceStatus.Online,
        Mode = DeviceMode.System,
        ConnectionType = ConnectionType.Usb,
        ListingModel = model,
        FirstSeen = DateTimeOffset.UtcNow,
        LastSeen = DateTimeOffset.UtcNow,
    };

    private sealed class DirectDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;
        public void Post(Action action) => action();
    }

    private sealed class QueueTestDeviceRegistry : IDeviceRegistry
    {
        private List<AndroidDevice> _devices = [];
        public ConnectionState ConnectionState => new()
        {
            AdbTool = new ToolInfo { Kind = ToolKind.Adb, Status = ToolStatus.Available, Version = "37.0.0" },
            FastbootTool = new ToolInfo { Kind = ToolKind.Fastboot, Status = ToolStatus.Available, Version = "37.0.0" },
        };

        public IReadOnlyList<AndroidDevice> Devices => _devices;
        public AndroidDevice? SelectedDevice { get; private set; }
        public IReadOnlyList<DeviceSession> Sessions => [];
        public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices => [];
        public event EventHandler? StateChanged;

        public void SetDevices(params AndroidDevice[] devices)
        {
            _devices = [.. devices];
            SelectedDevice = _devices.FirstOrDefault();
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public void SelectDevice(string? serial)
        {
            SelectedDevice = serial is null ? null : _devices.FirstOrDefault(d => d.Serial == serial);
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AndroidDevice>>.Success(_devices));

        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
    }

    private sealed class ObservableFakeTransferQueueService : ITransferQueueService
    {
        private readonly List<TransferJob> _jobs = [];
        private EventHandler<TransferJob>? _jobUpdated;

        public IReadOnlyList<TransferJob> Jobs => _jobs.ToArray();

        public int JobUpdatedSubscriberCount => _jobUpdated?.GetInvocationList().Length ?? 0;

        public event EventHandler<TransferJob>? JobUpdated
        {
            add => _jobUpdated += value;
            remove => _jobUpdated -= value;
        }

        public List<Guid> CancelledIds { get; } = [];
        public List<Guid> RetriedIds { get; } = [];
        public int StartQueuedCalls { get; private set; }
        public Exception? ThrowOnCancel { get; set; }
        public Exception? ThrowOnRetry { get; set; }
        public Exception? ThrowOnClear { get; set; }

        public void Seed(params TransferJob[] jobs) => _jobs.AddRange(jobs);

        public void EmitUpdate(TransferJob job)
        {
            var idx = _jobs.FindIndex(j => j.Id == job.Id);
            if (idx >= 0)
            {
                _jobs[idx] = job;
            }
            else
            {
                _jobs.Add(job);
            }

            _jobUpdated?.Invoke(this, job);
        }

        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void StartQueuedJobs() => StartQueuedCalls++;

        public Task<Result<TransferJob>> EnqueueDownloadAsync(string serial, RemotePath remoteSource, string hostDestinationDirectory, string? hostFileNameOverride = null, TransferConflictPolicy conflictPolicy = TransferConflictPolicy.Skip, string? expectedSha256 = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<TransferJob>> EnqueueUploadAsync(string serial, string hostSourceFile, RemotePath remoteDestinationDirectory, string? remoteFileNameOverride = null, TransferConflictPolicy conflictPolicy = TransferConflictPolicy.Skip, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> CancelJobAsync(Guid jobId, CancellationToken cancellationToken = default)
        {
            if (ThrowOnCancel is not null)
            {
                throw ThrowOnCancel;
            }

            CancelledIds.Add(jobId);
            return Task.FromResult(true);
        }

        public Task<Result<TransferJob>> RetryJobAsync(Guid jobId, CancellationToken cancellationToken = default)
        {
            if (ThrowOnRetry is not null)
            {
                throw ThrowOnRetry;
            }

            RetriedIds.Add(jobId);
            var existing = _jobs.First(j => j.Id == jobId);
            var retried = existing with { State = TransferJobState.Queued, TransferredBytes = 0, LocalSha256 = null, ErrorMessage = null };
            EmitUpdate(retried);
            return Task.FromResult(Result<TransferJob>.Success(retried));
        }

        public Task<int> ClearTerminalJobsAsync(CancellationToken cancellationToken = default)
        {
            if (ThrowOnClear is not null)
            {
                throw ThrowOnClear;
            }

            var removed = _jobs.RemoveAll(j => j.IsTerminal);
            return Task.FromResult(removed);
        }

        public Task<TransferJob?> WaitForJobAsync(Guid jobId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_jobs.FirstOrDefault(j => j.Id == jobId));

        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
