using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using DroidForge.Application.Operations;
using DroidForge.Application.Services;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using DroidForge.Infrastructure.Database;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DroidForge.Integration.Tests;

public sealed class TransferQueueIntegrationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _downloadDir;
    private readonly string _dbPath;

    public TransferQueueIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "droidforge-tqueue-integ-" + Guid.NewGuid().ToString("N"));
        _downloadDir = Path.Combine(_tempDir, "downloads");
        _dbPath = Path.Combine(_tempDir, "droidforge.db");
        Directory.CreateDirectory(_downloadDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public async Task AtomicDownload_DistinguishesHashCalculatedHashVerifiedAndVerificationFailed()
    {
        var payload = new byte[128 * 1024 + 333];
        new Random(12345).NextBytes(payload);
        var expectedSha = Convert.ToHexString(SHA256.HashData(payload));

        var sync = new ProgrammableSyncClient();
        sync.RemoteFiles[("DEV001", "/storage/emulated/0/Download/sample.bin")] = payload;

        await using var harness = await CreateHarnessAsync(sync);

        // 1. Download WITHOUT ExpectedSha256 -> HashCalculated (size verified + local SHA-256 computed, not claiming remote digest proof).
        var q1 = await harness.Queue.EnqueueDownloadAsync("DEV001", RemotePath.Create("/storage/emulated/0/Download/sample.bin"), _downloadDir, "calc.bin");
        Assert.True(q1.IsSuccess);
        var done1 = await harness.Queue.WaitForJobAsync(q1.Value.Id, CancellationToken.None);
        Assert.NotNull(done1);
        Assert.Equal(TransferJobState.Completed, done1!.State);
        Assert.Equal(TransferIntegrityStatus.HashCalculated, done1.IntegrityStatus);
        Assert.Equal(expectedSha, done1.LocalSha256);
        Assert.NotNull(done1.OperationId);
        Assert.Equal(payload, await File.ReadAllBytesAsync(done1.DestinationPath));
        Assert.Empty(Directory.GetFiles(_downloadDir, "*.droidforge.part"));

        // 2. Download WITH matching independent ExpectedSha256 -> HashVerified!
        var q2 = await harness.Queue.EnqueueDownloadAsync(
            "DEV001",
            RemotePath.Create("/storage/emulated/0/Download/sample.bin"),
            _downloadDir,
            "verified.bin",
            expectedSha256: expectedSha);
        var done2 = await harness.Queue.WaitForJobAsync(q2.Value.Id);
        Assert.Equal(TransferJobState.Completed, done2!.State);
        Assert.Equal(TransferIntegrityStatus.HashVerified, done2.IntegrityStatus);
        Assert.Equal(expectedSha, done2.LocalSha256);

        // 3. Download WITH mismatched ExpectedSha256 -> VerificationFailed, host file NOT created, .part deleted!
        var wrongSha = new string('0', 64);
        var q3 = await harness.Queue.EnqueueDownloadAsync(
            "DEV001",
            RemotePath.Create("/storage/emulated/0/Download/sample.bin"),
            _downloadDir,
            "badhash.bin",
            expectedSha256: wrongSha);
        var done3 = await harness.Queue.WaitForJobAsync(q3.Value.Id);
        Assert.Equal(TransferJobState.Failed, done3!.State);
        Assert.Equal(TransferIntegrityStatus.VerificationFailed, done3.IntegrityStatus);
        Assert.False(File.Exists(Path.Combine(_downloadDir, "badhash.bin")));
        Assert.Empty(Directory.GetFiles(_downloadDir, "*.droidforge.part"));
        Assert.Contains("deleted", done3.PartialFileState ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // Verify all 3 linked OperationRecords exist in SQLite.
        var ops = await harness.OpRepo.GetRecentAsync(10);
        Assert.Equal(3, ops.Count);
    }

    [Fact]
    public async Task DisconnectAfterFinalDataChunkBeforeDone_FailsCleanlyAndRemovesPartFile()
    {
        var payload = Encoding.UTF8.GetBytes("Complete payload bytes, but device drops right before DONE marker!");
        var sync = new ProgrammableSyncClient
        {
            SimulateDisconnectBeforeDoneOnPath = "/storage/emulated/0/Download/drop_before_done.bin",
        };
        sync.RemoteFiles[("DEV001", "/storage/emulated/0/Download/drop_before_done.bin")] = payload;

        await using var harness = await CreateHarnessAsync(sync);

        var enq = await harness.Queue.EnqueueDownloadAsync(
            "DEV001",
            RemotePath.Create("/storage/emulated/0/Download/drop_before_done.bin"),
            _downloadDir);
        Assert.True(enq.IsSuccess);

        var finalJob = await harness.Queue.WaitForJobAsync(enq.Value.Id);
        Assert.NotNull(finalJob);
        Assert.Equal(TransferJobState.Failed, finalJob!.State);
        Assert.False(File.Exists(Path.Combine(_downloadDir, "drop_before_done.bin")));
        Assert.Empty(Directory.GetFiles(_downloadDir, "*.droidforge.part"));
        Assert.Contains("deleted", finalJob.PartialFileState ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ConflictPolicies_SkipOverwriteWithConfirmationAndRename_NeverSilentlyOverwrite()
    {
        var remoteBytes = Encoding.UTF8.GetBytes("NEW-REMOTE-CONTENT");
        var originalBytes = Encoding.UTF8.GetBytes("ORIGINAL-HOST-CONTENT");

        var existingHostFile = Path.Combine(_downloadDir, "notes.txt");
        await File.WriteAllBytesAsync(existingHostFile, originalBytes);

        var sync = new ProgrammableSyncClient();
        sync.RemoteFiles[("DEV001", "/storage/emulated/0/Download/notes.txt")] = remoteBytes;

        await using var harness = await CreateHarnessAsync(sync);

        // 1. Skip -> leaves existing file untouched
        var skipJob = await harness.Queue.EnqueueDownloadAsync("DEV001", RemotePath.Create("/storage/emulated/0/Download/notes.txt"), _downloadDir, conflictPolicy: TransferConflictPolicy.Skip);
        var skipDone = await harness.Queue.WaitForJobAsync(skipJob.Value.Id);
        Assert.Equal(TransferJobState.Completed, skipDone!.State);
        Assert.Contains("Skipped", skipDone.PartialFileState ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(existingHostFile));

        // 2. OverwriteWithConfirmation declined -> Cancelled, existing file untouched
        harness.Confirm.ShouldConfirm = false;
        var declJob = await harness.Queue.EnqueueDownloadAsync("DEV001", RemotePath.Create("/storage/emulated/0/Download/notes.txt"), _downloadDir, conflictPolicy: TransferConflictPolicy.OverwriteWithConfirmation);
        var declDone = await harness.Queue.WaitForJobAsync(declJob.Value.Id);
        Assert.Equal(TransferJobState.Cancelled, declDone!.State);
        Assert.Equal(1, harness.Confirm.CallCount);
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(existingHostFile));

        // 3. Rename -> writes 'notes (1).txt', original preserved
        var renJob = await harness.Queue.EnqueueDownloadAsync("DEV001", RemotePath.Create("/storage/emulated/0/Download/notes.txt"), _downloadDir, conflictPolicy: TransferConflictPolicy.Rename);
        var renDone = await harness.Queue.WaitForJobAsync(renJob.Value.Id);
        Assert.Equal(TransferJobState.Completed, renDone!.State);
        Assert.Equal("notes (1).txt", Path.GetFileName(renDone.DestinationPath));
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(existingHostFile));
        Assert.Equal(remoteBytes, await File.ReadAllBytesAsync(renDone.DestinationPath));

        // 4. OverwriteWithConfirmation accepted -> atomically replaces existing file
        harness.Confirm.ShouldConfirm = true;
        var ovwJob = await harness.Queue.EnqueueDownloadAsync("DEV001", RemotePath.Create("/storage/emulated/0/Download/notes.txt"), _downloadDir, conflictPolicy: TransferConflictPolicy.OverwriteWithConfirmation);
        var ovwDone = await harness.Queue.WaitForJobAsync(ovwJob.Value.Id);
        Assert.Equal(TransferJobState.Completed, ovwDone!.State);
        Assert.Equal(2, harness.Confirm.CallCount);
        Assert.Equal(remoteBytes, await File.ReadAllBytesAsync(existingHostFile));
    }

    [Fact]
    public async Task PerDeviceFifo_MultiDeviceConcurrency_AndDeviceDisconnectIsolation()
    {
        var devAStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDevA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var devBFinishedWhileDevABlocked = false;
        var devAExecutionOrder = new ConcurrentQueue<string>();

        var sync = new ProgrammableSyncClient
        {
            OnReceiveHook = async (serial, path, ct) =>
            {
                if (serial == "DEV_A" && path.EndsWith("a1.bin", StringComparison.Ordinal))
                {
                    devAExecutionOrder.Enqueue("a1");
                    devAStarted.TrySetResult();
                    await releaseDevA.Task.WaitAsync(ct);
                    // Simulate Device A disconnecting mid-transfer!
                    return Result<long>.Failure(ErrorCode.DeviceOffline, "Device A disconnected.");
                }

                if (serial == "DEV_A" && path.EndsWith("a2.bin", StringComparison.Ordinal))
                {
                    devAExecutionOrder.Enqueue("a2");
                }

                if (serial == "DEV_B")
                {
                    await Task.Delay(15, ct);
                }

                return null; // continue normal delivery
            },
        };

        var bytes = Encoding.UTF8.GetBytes("multi-device-data");
        sync.RemoteFiles[("DEV_A", "/storage/emulated/0/a1.bin")] = bytes;
        sync.RemoteFiles[("DEV_A", "/storage/emulated/0/a2.bin")] = bytes;
        sync.RemoteFiles[("DEV_B", "/storage/emulated/0/b1.bin")] = bytes;
        sync.RemoteFiles[("DEV_B", "/storage/emulated/0/b2.bin")] = bytes;

        await using var harness = await CreateHarnessAsync(sync);

        var a1 = await harness.Queue.EnqueueDownloadAsync("DEV_A", RemotePath.Create("/storage/emulated/0/a1.bin"), _downloadDir);
        var a2 = await harness.Queue.EnqueueDownloadAsync("DEV_A", RemotePath.Create("/storage/emulated/0/a2.bin"), _downloadDir);
        await devAStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // While DEV_A is blocked on a1, DEV_B enqueues and completes BOTH b1 and b2 concurrently!
        var b1 = await harness.Queue.EnqueueDownloadAsync("DEV_B", RemotePath.Create("/storage/emulated/0/b1.bin"), _downloadDir);
        var b2 = await harness.Queue.EnqueueDownloadAsync("DEV_B", RemotePath.Create("/storage/emulated/0/b2.bin"), _downloadDir);

        var b1Done = await harness.Queue.WaitForJobAsync(b1.Value.Id);
        var b2Done = await harness.Queue.WaitForJobAsync(b2.Value.Id);
        devBFinishedWhileDevABlocked = true;

        Assert.True(devBFinishedWhileDevABlocked);
        Assert.Equal(TransferJobState.Completed, b1Done!.State);
        Assert.Equal(TransferJobState.Completed, b2Done!.State);

        // Release DEV_A (a1 disconnects -> Failed, a2 runs strictly AFTER a1 in FIFO order -> Completed)
        releaseDevA.TrySetResult();
        var a1Done = await harness.Queue.WaitForJobAsync(a1.Value.Id);
        var a2Done = await harness.Queue.WaitForJobAsync(a2.Value.Id);

        Assert.Equal(TransferJobState.Failed, a1Done!.State);
        Assert.Equal(TransferJobState.Completed, a2Done!.State);
        Assert.Equal(["a1", "a2"], devAExecutionOrder.ToArray());
    }

    [Fact]
    public async Task ActiveCancellation_AbortsTransferAndCleansUpPartFile()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sync = new ProgrammableSyncClient
        {
            OnReceiveHook = async (_, _, ct) =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return null;
            },
        };
        sync.RemoteFiles[("DEV001", "/storage/emulated/0/slow.bin")] = new byte[4096];

        await using var harness = await CreateHarnessAsync(sync);
        var job = await harness.Queue.EnqueueDownloadAsync("DEV001", RemotePath.Create("/storage/emulated/0/slow.bin"), _downloadDir);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(await harness.Queue.CancelJobAsync(job.Value.Id));
        var final = await harness.Queue.WaitForJobAsync(job.Value.Id);

        Assert.Equal(TransferJobState.Cancelled, final!.State);
        Assert.False(File.Exists(Path.Combine(_downloadDir, "slow.bin")));
        Assert.Empty(Directory.GetFiles(_downloadDir, "*.droidforge.part"));
        Assert.Contains("cancellation", final.PartialFileState ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        var persisted = await harness.JobRepo.GetAsync(job.Value.Id);
        Assert.Equal(TransferJobState.Cancelled, persisted!.State);
    }

    [Fact]
    public async Task RestartRecovery_MarksRunningAsInterruptedPreservesQueuedAndSupportsRetryAndUpload()
    {
        var bytes = Encoding.UTF8.GetBytes("survives-restart-and-uploads");
        var hostUploadSrc = Path.Combine(_tempDir, "upload_src.bin");
        await File.WriteAllBytesAsync(hostUploadSrc, bytes);

        var sync = new ProgrammableSyncClient();
        sync.RemoteFiles[("DEV001", "/storage/emulated/0/interrupted.bin")] = bytes;
        sync.RemoteFiles[("DEV001", "/storage/emulated/0/queued.bin")] = bytes;

        // Seed SQLite as if a prior app process crashed with one Running job and one Queued job.
        var factory = new SqliteConnectionFactory(_dbPath);
        await new DatabaseMigrator(factory, NullLogger<DatabaseMigrator>.Instance).MigrateAsync();
        var seedRepo = new SqliteTransferJobRepository(factory);

        var interruptedId = Guid.NewGuid();
        var queuedId = Guid.NewGuid();
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-2);

        await seedRepo.SaveAsync(new TransferJob
        {
            Id = interruptedId,
            DeviceSerial = "DEV001",
            Direction = TransferDirection.Download,
            SourcePath = "/storage/emulated/0/interrupted.bin",
            DestinationPath = Path.Combine(_downloadDir, "interrupted.bin"),
            TotalBytes = bytes.Length,
            TransferredBytes = 10,
            State = TransferJobState.Running,
            CreatedAt = t0,
        });
        await seedRepo.SaveAsync(new TransferJob
        {
            Id = queuedId,
            DeviceSerial = "DEV001",
            Direction = TransferDirection.Download,
            SourcePath = "/storage/emulated/0/queued.bin",
            DestinationPath = Path.Combine(_downloadDir, "queued.bin"),
            TotalBytes = bytes.Length,
            TransferredBytes = 0,
            State = TransferJobState.Queued,
            CreatedAt = t0.AddSeconds(1),
        });

        // Start a fresh TransferQueueService (simulated app restart).
        await using var harness = await CreateHarnessAsync(sync);

        var recoveredInterrupted = harness.Queue.Jobs.Single(j => j.Id == interruptedId);
        var recoveredQueued = harness.Queue.Jobs.Single(j => j.Id == queuedId);

        // Running job MUST become Interrupted (never silently resumed or Completed); Queued survives as Queued!
        Assert.Equal(TransferJobState.Interrupted, recoveredInterrupted.State);
        Assert.Equal(TransferJobState.Queued, recoveredQueued.State);

        // Explicit StartQueuedJobs completes the queued job, and explicit RetryJobAsync completes the interrupted job.
        harness.Queue.StartQueuedJobs();
        var qDone = await harness.Queue.WaitForJobAsync(queuedId);
        Assert.Equal(TransferJobState.Completed, qDone!.State);

        var retryRes = await harness.Queue.RetryJobAsync(interruptedId);
        Assert.True(retryRes.IsSuccess);
        var rDone = await harness.Queue.WaitForJobAsync(interruptedId);
        Assert.Equal(TransferJobState.Completed, rDone!.State);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(rDone.DestinationPath));

        // Also verify Upload path computes local SHA-256 and verifies remote size!
        var upRes = await harness.Queue.EnqueueUploadAsync("DEV001", hostUploadSrc, RemotePath.Create("/storage/emulated/0/Download"));
        Assert.True(upRes.IsSuccess);
        var upDone = await harness.Queue.WaitForJobAsync(upRes.Value.Id);
        Assert.Equal(TransferJobState.Completed, upDone!.State);
        Assert.Equal(TransferIntegrityStatus.HashCalculated, upDone.IntegrityStatus);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)), upDone.LocalSha256);
        Assert.True(sync.RemoteFiles.ContainsKey(("DEV001", "/storage/emulated/0/Download/upload_src.bin")));
    }

    [Fact]
    public async Task Upload_RejectsReadOnlyMountAndHonorsRemoteConflictPolicies()
    {
        var originalRemote = Encoding.UTF8.GetBytes("EXISTING-REMOTE");
        var newLocal = Encoding.UTF8.GetBytes("NEW-UPLOAD-PAYLOAD");
        var hostFile = Path.Combine(_tempDir, "doc.txt");
        await File.WriteAllBytesAsync(hostFile, newLocal);

        var sync = new ProgrammableSyncClient();
        sync.RemoteFiles[("DEV001", "/storage/emulated/0/Download/doc.txt")] = originalRemote;

        await using var harness = await CreateHarnessAsync(sync);

        // 1a. Protected read-only system hierarchy (/system/app) is rejected immediately via shared AndroidStoragePolicy.
        var sysJob = await harness.Queue.EnqueueUploadAsync("DEV001", hostFile, RemotePath.Create("/system/app"));
        Assert.False(sysJob.IsSuccess);
        Assert.Equal(ErrorCode.PermissionDenied, sysJob.Error.Code);

        // 1b. Non-system read-only mount (/storage/RO-SDCARD mounted ro) is rejected via mount check at execution boundary.
        var roJob = await harness.Queue.EnqueueUploadAsync("DEV001", hostFile, RemotePath.Create("/storage/RO-SDCARD"));
        Assert.True(roJob.IsSuccess);
        var roDone = await harness.Queue.WaitForJobAsync(roJob.Value.Id);
        Assert.Equal(TransferJobState.Failed, roDone!.State);
        Assert.Contains("read-only", roDone.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // 2. Remote conflict Skip -> preserves existing remote file.
        var skipJob = await harness.Queue.EnqueueUploadAsync("DEV001", hostFile, RemotePath.Create("/storage/emulated/0/Download"), conflictPolicy: TransferConflictPolicy.Skip);
        var skipDone = await harness.Queue.WaitForJobAsync(skipJob.Value.Id);
        Assert.Equal(TransferJobState.Completed, skipDone!.State);
        Assert.Equal(originalRemote, sync.RemoteFiles[("DEV001", "/storage/emulated/0/Download/doc.txt")]);

        // 3. Remote conflict Rename -> uploads to 'doc (1).txt'.
        var renJob = await harness.Queue.EnqueueUploadAsync("DEV001", hostFile, RemotePath.Create("/storage/emulated/0/Download"), conflictPolicy: TransferConflictPolicy.Rename);
        var renDone = await harness.Queue.WaitForJobAsync(renJob.Value.Id);
        Assert.Equal(TransferJobState.Completed, renDone!.State);
        Assert.Equal("/storage/emulated/0/Download/doc (1).txt", renDone.DestinationPath);
        Assert.Equal(newLocal, sync.RemoteFiles[("DEV001", "/storage/emulated/0/Download/doc (1).txt")]);
        Assert.Equal(originalRemote, sync.RemoteFiles[("DEV001", "/storage/emulated/0/Download/doc.txt")]);
    }

    [Fact]
    public async Task WorkerLifecycle_SimultaneousEnqueuesStartSingleWorkerAndShutdownStopsIntakeAndPersistsInterrupted()
    {
        var bytes = Encoding.UTF8.GetBytes("concurrent-enqueue-payload");
        var sync = new ProgrammableSyncClient();
        for (var i = 0; i < 12; i++)
        {
            sync.RemoteFiles[("DEV_RACE", $"/storage/emulated/0/f{i}.bin")] = bytes;
        }

        await using (var harness = await CreateHarnessAsync(sync))
        {
            var enqueueTasks = Enumerable.Range(0, 12)
                .Select(i => harness.Queue.EnqueueDownloadAsync("DEV_RACE", RemotePath.Create($"/storage/emulated/0/f{i}.bin"), _downloadDir))
                .ToArray();
            var results = await Task.WhenAll(enqueueTasks);
            Assert.All(results, r => Assert.True(r.IsSuccess));

            foreach (var r in results)
            {
                var done = await harness.Queue.WaitForJobAsync(r.Value.Id);
                Assert.Equal(TransferJobState.Completed, done!.State);
            }

            // Strictly ONE worker loop created for DEV_RACE despite 12 simultaneous enqueues!
            Assert.Equal(1, harness.Queue.WorkersStartedCount);
        }

        // Now verify shutdown stops intake AND persists active stuck Running job as Interrupted even on drain timeout!
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStuck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stuckSync = new ProgrammableSyncClient
        {
            OnReceiveHook = async (_, _, _) =>
            {
                started.TrySetResult();
                // Intentionally ignore CancellationToken briefly to trigger shutdown drain timeout!
                await releaseStuck.Task.WaitAsync(TimeSpan.FromSeconds(5));
                return Result<long>.Failure(ErrorCode.Cancelled, "Released after shutdown.");
            },
        };
        stuckSync.RemoteFiles[("DEV_SHUTDOWN", "/storage/emulated/0/stuck.bin")] = bytes;

        var shutdownHarness = await CreateHarnessAsync(stuckSync, shutdownDrainTimeout: TimeSpan.FromMilliseconds(150));
        var stuckJob = await shutdownHarness.Queue.EnqueueDownloadAsync("DEV_SHUTDOWN", RemotePath.Create("/storage/emulated/0/stuck.bin"), _downloadDir);
        Assert.True(stuckJob.IsSuccess);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Dispose triggers drain timeout, persists Running -> Interrupted immediately, and stops accepting new jobs.
        await shutdownHarness.DisposeAsync();
        releaseStuck.TrySetResult();

        var afterShutdownEnqueue = await shutdownHarness.Queue.EnqueueDownloadAsync("DEV_SHUTDOWN", RemotePath.Create("/storage/emulated/0/stuck.bin"), _downloadDir);
        Assert.False(afterShutdownEnqueue.IsSuccess);
        Assert.Equal(ErrorCode.Cancelled, afterShutdownEnqueue.Error.Code);

        var persisted = await shutdownHarness.JobRepo.GetAsync(stuckJob.Value.Id);
        Assert.NotNull(persisted);
        Assert.Equal(TransferJobState.Interrupted, persisted!.State);
    }

    [Fact]
    public async Task AtomicFinalization_DestinationAppearingMidDownloadWithoutConfirmationAbortsWithoutOverwrite()
    {
        var remoteBytes = Encoding.UTF8.GetBytes("REMOTE-DOWNLOAD-DATA");
        var racingHostBytes = Encoding.UTF8.GetBytes("EXTERNAL-PROCESS-DATA");
        var destPath = Path.Combine(_downloadDir, "race.txt");

        var sync = new ProgrammableSyncClient
        {
            OnReceiveHook = async (_, _, _) =>
            {
                // Destination did NOT exist during pre-check (so no overwrite confirmation was asked!),
                // then appears mid-transfer from another process!
                await File.WriteAllBytesAsync(destPath, racingHostBytes);
                return null;
            },
        };
        sync.RemoteFiles[("DEV001", "/storage/emulated/0/race.txt")] = remoteBytes;

        await using var harness = await CreateHarnessAsync(sync);
        var enq = await harness.Queue.EnqueueDownloadAsync(
            "DEV001",
            RemotePath.Create("/storage/emulated/0/race.txt"),
            _downloadDir,
            conflictPolicy: TransferConflictPolicy.OverwriteWithConfirmation);
        Assert.True(enq.IsSuccess);

        var done = await harness.Queue.WaitForJobAsync(enq.Value.Id);
        Assert.NotNull(done);
        Assert.Equal(TransferJobState.Failed, done!.State);
        Assert.Equal(0, harness.Confirm.CallCount);
        Assert.Equal(racingHostBytes, await File.ReadAllBytesAsync(destPath));
        Assert.Empty(Directory.GetFiles(_downloadDir, "*.droidforge.part"));
        Assert.Contains("without overwriting", done.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UploadIntegrity_DisconnectAfterAllDataBeforeOkay_FailsCleanlyAndNeverMarksCompleted()
    {
        var payload = Encoding.UTF8.GetBytes("upload-data-dropped-before-okay");
        var hostSrc = Path.Combine(_tempDir, "drop_okay.bin");
        await File.WriteAllBytesAsync(hostSrc, payload);

        var sync = new ProgrammableSyncClient
        {
            OnSendHook = (_, _, _) =>
                Task.FromResult<Result<long>?>(Result<long>.Failure(ErrorCode.DeviceOffline, "Stream EOF while waiting for OKAY after DONE.")),
        };

        await using var harness = await CreateHarnessAsync(sync);
        var enq = await harness.Queue.EnqueueUploadAsync("DEV001", hostSrc, RemotePath.Create("/storage/emulated/0/Download"));
        Assert.True(enq.IsSuccess);

        var done = await harness.Queue.WaitForJobAsync(enq.Value.Id);
        Assert.NotNull(done);
        Assert.Equal(TransferJobState.Failed, done!.State);
        Assert.Equal(TransferIntegrityStatus.None, done.IntegrityStatus);
        Assert.Contains("OKAY", done.PartialFileState ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CrashRecovery_CleansOrphanPartFilesForInterruptedDownloadsAndRetriesWithoutStaleState()
    {
        var freshBytes = Encoding.UTF8.GetBytes("fresh-content-after-recovery");
        var freshHash = Convert.ToHexString(SHA256.HashData(freshBytes));
        var staleHash = new string('D', 64);

        var destPath = Path.Combine(_downloadDir, "crashed.bin");
        var orphanPart = LocalDestinationGuard.BuildAtomicPartPath(destPath, Guid.Parse("a1b2c3d4-0000-0000-0000-000000000000"));
        var unrelatedUserFile = Path.Combine(_downloadDir, "keep_me.txt");
        await File.WriteAllBytesAsync(orphanPart, Encoding.UTF8.GetBytes("partial-garbage"));
        await File.WriteAllTextAsync(unrelatedUserFile, "user-owned-file");

        var factory = new SqliteConnectionFactory(_dbPath);
        await new DatabaseMigrator(factory, NullLogger<DatabaseMigrator>.Instance).MigrateAsync();
        var seedRepo = new SqliteTransferJobRepository(factory);

        var crashedId = Guid.NewGuid();
        await seedRepo.SaveAsync(new TransferJob
        {
            Id = crashedId,
            DeviceSerial = "DEV001",
            Direction = TransferDirection.Download,
            SourcePath = "/storage/emulated/0/crashed.bin",
            DestinationPath = destPath,
            TotalBytes = 9999,
            TransferredBytes = 500,
            State = TransferJobState.Running,
            LocalSha256 = staleHash,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
        });

        var sync = new ProgrammableSyncClient();
        sync.RemoteFiles[("DEV001", "/storage/emulated/0/crashed.bin")] = freshBytes;

        await using var harness = await CreateHarnessAsync(sync);

        // Orphaned .droidforge.part is deleted safely; unrelated user file untouched; job is Interrupted (not auto-retried).
        Assert.False(File.Exists(orphanPart));
        Assert.True(File.Exists(unrelatedUserFile));
        var recovered = harness.Queue.Jobs.Single(j => j.Id == crashedId);
        Assert.Equal(TransferJobState.Interrupted, recovered.State);
        Assert.Contains("Cleaned up 1 orphaned", recovered.PartialFileState ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // Explicit retry clears stale progress/hashes/size and succeeds cleanly.
        var retry = await harness.Queue.RetryJobAsync(crashedId);
        Assert.True(retry.IsSuccess);
        Assert.Equal(0, retry.Value.TransferredBytes);
        Assert.Null(retry.Value.LocalSha256);
        Assert.Null(retry.Value.TotalBytes);

        var done = await harness.Queue.WaitForJobAsync(crashedId);
        Assert.Equal(TransferJobState.Completed, done!.State);
        Assert.Equal(freshBytes.Length, done.TotalBytes);
        Assert.Equal(freshHash, done.LocalSha256);
        Assert.Equal(freshBytes, await File.ReadAllBytesAsync(destPath));
    }

    [Fact]
    public async Task Gate2Integration_BlocksAppSandboxAndRevalidatesPersistedPathsAtExecutionBoundary()
    {
        var hostSrc = Path.Combine(_tempDir, "pkg.bin");
        await File.WriteAllBytesAsync(hostSrc, Encoding.UTF8.GetBytes("test"));

        var sync = new ProgrammableSyncClient();
        await using (var harness = await CreateHarnessAsync(sync))
        {
            // Blocked at enqueue time matching FileManagerService app-sandbox policy.
            var sandbox = await harness.Queue.EnqueueUploadAsync("DEV001", hostSrc, RemotePath.Create("/data/data/com.example.app"));
            Assert.False(sandbox.IsSuccess);
            Assert.Equal(ErrorCode.PermissionDenied, sandbox.Error.Code);
        }

        // Seed a persisted Queued job directly in SQLite targeting a read-only system hierarchy (/vendor/priv-app)
        // to verify execution-boundary re-validation rejects it even if it bypassed EnqueueUploadAsync.
        var factory = new SqliteConnectionFactory(_dbPath);
        var seedRepo = new SqliteTransferJobRepository(factory);
        var badId = Guid.NewGuid();
        await seedRepo.SaveAsync(new TransferJob
        {
            Id = badId,
            DeviceSerial = "DEV001",
            Direction = TransferDirection.Upload,
            SourcePath = hostSrc,
            DestinationPath = "/vendor/priv-app/injected.bin",
            TotalBytes = 4,
            State = TransferJobState.Queued,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        await using var restartHarness = await CreateHarnessAsync(sync);
        restartHarness.Queue.StartQueuedJobs();
        var done = await restartHarness.Queue.WaitForJobAsync(badId);
        Assert.NotNull(done);
        Assert.Equal(TransferJobState.Failed, done!.State);
        Assert.Contains("read-only system hierarchy", done.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.False(sync.RemoteFiles.ContainsKey(("DEV001", "/vendor/priv-app/injected.bin")));
    }

    [Fact]
    public async Task ShutdownTimeout_LateWorkerCannotPromoteDownloadedFileAfterJobDeclaredInterrupted()
    {
        var payload = Encoding.UTF8.GetBytes("late-worker-payload-must-not-be-promoted");
        var destPath = Path.Combine(_downloadDir, "late_promote.bin");
        var workerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLateWorker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var receiveCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var sync = new ProgrammableSyncClient
        {
            OnReceiveHook = async (_, _, _) =>
            {
                workerStarted.TrySetResult();
                // Ignore CancellationToken to simulate a blocked I/O call returning AFTER shutdown timed out!
                await releaseLateWorker.Task.WaitAsync(TimeSpan.FromSeconds(5));
                receiveCompleted.TrySetResult();
                return null; // allow ProgrammableSyncClient to finish writing every byte to the .part stream!
            },
        };
        sync.RemoteFiles[("DEV_LATE", "/storage/emulated/0/late_promote.bin")] = payload;

        var harness = await CreateHarnessAsync(sync, shutdownDrainTimeout: TimeSpan.FromMilliseconds(120));
        var enq = await harness.Queue.EnqueueDownloadAsync("DEV_LATE", RemotePath.Create("/storage/emulated/0/late_promote.bin"), _downloadDir);
        Assert.True(enq.IsSuccess);
        await workerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 1. Dispose times out draining and seals the active job as Interrupted.
        await harness.DisposeAsync();
        var afterShutdown = await harness.JobRepo.GetAsync(enq.Value.Id);
        Assert.Equal(TransferJobState.Interrupted, afterShutdown!.State);

        // 2. Release the late worker so it finishes writing bytes and reaches finalization.
        releaseLateWorker.TrySetResult();
        await receiveCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(150);

        // 3. Synchronization boundary MUST have blocked File.Move, deleted .part, and preserved Interrupted!
        Assert.False(File.Exists(destPath));
        Assert.Empty(Directory.GetFiles(_downloadDir, "*.droidforge.part"));
        var finalPersisted = await harness.JobRepo.GetAsync(enq.Value.Id);
        Assert.Equal(TransferJobState.Interrupted, finalPersisted!.State);
    }

    [Fact]
    public async Task ConfirmedOverwrite_AbortsWithoutOverwritingWhenHostOrRemoteDestinationChangesAfterConfirmation()
    {
        // --- 1. Host download confirmed overwrite: destination replaced between confirmation and File.Move ---
        var originalHost = Encoding.UTF8.GetBytes("ORIGINAL-CONFIRMED-V1");
        var replacedHost = Encoding.UTF8.GetBytes("DIFFERENT-FILE-V2-AFTER-CONFIRM");
        var remoteBytes = Encoding.UTF8.GetBytes("DOWNLOADED-BYTES");
        var hostDest = Path.Combine(_downloadDir, "confirmed.txt");
        await File.WriteAllBytesAsync(hostDest, originalHost);

        var sync = new ProgrammableSyncClient
        {
            OnReceiveHook = async (_, _, _) =>
            {
                // User already confirmed overwriting ORIGINAL-CONFIRMED-V1; another process replaces it mid-download!
                File.Delete(hostDest);
                await File.WriteAllBytesAsync(hostDest, replacedHost);
                return null;
            },
        };
        sync.RemoteFiles[("DEV001", "/storage/emulated/0/confirmed.txt")] = remoteBytes;

        await using var harness = await CreateHarnessAsync(sync);
        harness.Confirm.ShouldConfirm = true;

        var dlJob = await harness.Queue.EnqueueDownloadAsync(
            "DEV001",
            RemotePath.Create("/storage/emulated/0/confirmed.txt"),
            _downloadDir,
            conflictPolicy: TransferConflictPolicy.OverwriteWithConfirmation);
        Assert.True(dlJob.IsSuccess);

        var dlDone = await harness.Queue.WaitForJobAsync(dlJob.Value.Id);
        Assert.Equal(TransferJobState.Failed, dlDone!.State);
        Assert.Equal(1, harness.Confirm.CallCount);
        Assert.Contains("changed or disappeared after confirmation", dlDone.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(replacedHost, await File.ReadAllBytesAsync(hostDest));
        Assert.Empty(Directory.GetFiles(_downloadDir, "*.droidforge.part"));

        // --- 2. Remote upload confirmed overwrite: remote file changes right after confirmation, before SEND ---
        var hostUpload = Path.Combine(_tempDir, "upload_confirmed.txt");
        await File.WriteAllBytesAsync(hostUpload, Encoding.UTF8.GetBytes("UPLOAD-PAYLOAD"));

        var remoteV1 = Encoding.UTF8.GetBytes("REMOTE-V1");
        var remoteV2 = Encoding.UTF8.GetBytes("REMOTE-V2-CHANGED-BY-OTHER-APP");
        sync.RemoteFiles[("DEV001", "/storage/emulated/0/Download/upload_confirmed.txt")] = remoteV1;

        var sendInvocations = 0;
        sync.OnSendHook = (_, _, _) =>
        {
            sendInvocations++;
            return Task.FromResult<Result<long>?>(null);
        };

        harness.Confirm.OnConfirm = () =>
        {
            // Simulate remote file changing between user confirmation and actual ADB Sync SEND!
            sync.RemoteFiles[("DEV001", "/storage/emulated/0/Download/upload_confirmed.txt")] = remoteV2;
        };

        var upJob = await harness.Queue.EnqueueUploadAsync(
            "DEV001",
            hostUpload,
            RemotePath.Create("/storage/emulated/0/Download"),
            conflictPolicy: TransferConflictPolicy.OverwriteWithConfirmation);
        Assert.True(upJob.IsSuccess);

        var upDone = await harness.Queue.WaitForJobAsync(upJob.Value.Id);
        Assert.Equal(TransferJobState.Failed, upDone!.State);
        Assert.Equal(2, harness.Confirm.CallCount);
        Assert.Equal(0, sendInvocations);
        Assert.Contains("changed or disappeared after confirmation", upDone.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(remoteV2, sync.RemoteFiles[("DEV001", "/storage/emulated/0/Download/upload_confirmed.txt")]);
    }

    [Fact]
    public async Task FinalizationGate_SimultaneousLargeMultiDeviceTransfersFinalizeConcurrentlyWithoutDeadlockOrCorruption()
    {
        const int deviceCount = 6;
        const int filesPerDevice = 2;
        const int payloadBytes = 2 * 1024 * 1024; // 2 MiB per file -> 24 MiB total concurrent finalization

        var expectedHashes = new Dictionary<string, string>(StringComparer.Ordinal);
        var arrivedAtFirstWave = 0;
        var releaseFirstWave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var sync = new ProgrammableSyncClient
        {
            OnReceiveHook = async (_, path, ct) =>
            {
                // Synchronize all 6 devices on wave 0 so they hit hash + _finalizationGate + File.Move simultaneously!
                if (path.EndsWith("_0.bin", StringComparison.Ordinal))
                {
                    if (Interlocked.Increment(ref arrivedAtFirstWave) == deviceCount)
                    {
                        releaseFirstWave.TrySetResult();
                    }

                    await releaseFirstWave.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                }

                return null;
            },
        };

        for (var d = 0; d < deviceCount; d++)
        {
            var serial = $"DEV_STRESS_{d}";
            for (var f = 0; f < filesPerDevice; f++)
            {
                var data = new byte[payloadBytes];
                new Random(1000 + d * 10 + f).NextBytes(data);
                var remote = $"/storage/emulated/0/Download/stress_d{d}_{f}.bin";
                sync.RemoteFiles[(serial, remote)] = data;
                expectedHashes[$"stress_d{d}_{f}.bin"] = Convert.ToHexString(SHA256.HashData(data));

                // Pre-create wave-0 files so all 6 devices simultaneously exercise confirmed-overwrite identity + _finalizationGate!
                if (f == 0)
                {
                    await File.WriteAllBytesAsync(Path.Combine(_downloadDir, $"stress_d{d}_0.bin"), Encoding.UTF8.GetBytes($"old-{d}"));
                }
            }
        }

        await using var harness = await CreateHarnessAsync(sync);
        harness.Confirm.ShouldConfirm = true;

        var enqueueTasks = new List<Task<Result<TransferJob>>>();
        for (var d = 0; d < deviceCount; d++)
        {
            var serial = $"DEV_STRESS_{d}";
            for (var f = 0; f < filesPerDevice; f++)
            {
                var remote = RemotePath.Create($"/storage/emulated/0/Download/stress_d{d}_{f}.bin");
                var policy = f == 0 ? TransferConflictPolicy.OverwriteWithConfirmation : TransferConflictPolicy.Skip;
                enqueueTasks.Add(harness.Queue.EnqueueDownloadAsync(serial, remote, _downloadDir, conflictPolicy: policy));
            }
        }

        var enqueued = await Task.WhenAll(enqueueTasks);
        Assert.All(enqueued, r => Assert.True(r.IsSuccess));

        var completed = await Task.WhenAll(enqueued.Select(r => harness.Queue.WaitForJobAsync(r.Value.Id)));
        Assert.All(completed, job =>
        {
            Assert.NotNull(job);
            Assert.Equal(TransferJobState.Completed, job!.State);
            Assert.Equal(TransferIntegrityStatus.HashCalculated, job.IntegrityStatus);
            var fileName = Path.GetFileName(job.DestinationPath);
            Assert.Equal(expectedHashes[fileName], job.LocalSha256);
            Assert.Equal(expectedHashes[fileName], Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(job.DestinationPath))));
        });

        Assert.Equal(deviceCount, harness.Queue.WorkersStartedCount);
        Assert.Empty(Directory.GetFiles(_downloadDir, "*.droidforge.part"));
    }

    [Fact]
    public async Task ConflictRename_PreservesLeadingDotfileNamesOnHost()
    {
        var remoteBytes = Encoding.UTF8.GetBytes("NEW-AME-PAYLOAD");
        var originalBytes = Encoding.UTF8.GetBytes("ORIGINAL-AME-PAYLOAD");

        var existingHostDotFile = Path.Combine(_downloadDir, ".AME");
        await File.WriteAllBytesAsync(existingHostDotFile, originalBytes);

        var sync = new ProgrammableSyncClient();
        sync.RemoteFiles[("DEV001", "/storage/emulated/0/.AME")] = remoteBytes;

        await using var harness = await CreateHarnessAsync(sync);

        var job = await harness.Queue.EnqueueDownloadAsync(
            "DEV001",
            RemotePath.Create("/storage/emulated/0/.AME"),
            _downloadDir,
            conflictPolicy: TransferConflictPolicy.Rename);
        Assert.True(job.IsSuccess);

        var done = await harness.Queue.WaitForJobAsync(job.Value.Id);
        Assert.NotNull(done);
        Assert.Equal(TransferJobState.Completed, done!.State);
        Assert.Equal(".AME (1)", Path.GetFileName(done.DestinationPath));
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(existingHostDotFile));
        Assert.Equal(remoteBytes, await File.ReadAllBytesAsync(done.DestinationPath));
    }

    [Fact]
    public async Task PauseResumeRace_PreservesVersionOrder_AndNeverDisposesResumedCts()
    {
        var blockerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBlocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pauseablePayload = Encoding.UTF8.GetBytes("PAUSEABLE-PAYLOAD");

        var sync = new ProgrammableSyncClient
        {
            OnReceiveHook = async (_, path, ct) =>
            {
                if (path.EndsWith("blocker.bin", StringComparison.Ordinal))
                {
                    blockerStarted.TrySetResult();
                    await releaseBlocker.Task.WaitAsync(ct);
                }

                return null;
            },
        };
        sync.RemoteFiles[("DEV_RACE", "/storage/emulated/0/blocker.bin")] = pauseablePayload;
        sync.RemoteFiles[("DEV_RACE", "/storage/emulated/0/queued.bin")] = pauseablePayload;

        await using var harness = await CreateHarnessAsync(sync);

        // Hold DEV_RACE busy on blocker.bin so queued.bin stays in Queued state while we stress Pause/Resume.
        var blocker = await harness.Queue.EnqueueDownloadAsync("DEV_RACE", RemotePath.Create("/storage/emulated/0/blocker.bin"), _downloadDir);
        Assert.True(blocker.IsSuccess);
        await blockerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var queued = await harness.Queue.EnqueueDownloadAsync("DEV_RACE", RemotePath.Create("/storage/emulated/0/queued.bin"), _downloadDir);
        Assert.True(queued.IsSuccess);
        var qId = queued.Value.Id;

        for (var i = 0; i < 6; i++)
        {
            var pauseTask = harness.Queue.PauseJobAsync(qId);
            var resumeTask = harness.Queue.ResumeJobAsync(qId);
            await Task.WhenAll(pauseTask, resumeTask);

            // End each cycle cleanly in Queued state if paused won the final race.
            if (harness.Queue.Jobs.First(j => j.Id == qId).State == TransferJobState.Paused)
            {
                var ensureResumed = await harness.Queue.ResumeJobAsync(qId);
                Assert.True(ensureResumed.IsSuccess);
            }
        }

        releaseBlocker.TrySetResult();
        var blockerDone = await harness.Queue.WaitForJobAsync(blocker.Value.Id);
        var queuedDone = await harness.Queue.WaitForJobAsync(qId);

        Assert.Equal(TransferJobState.Completed, blockerDone!.State);
        Assert.Equal(TransferJobState.Completed, queuedDone!.State);

        var persisted = await harness.JobRepo.GetRecentAsync(10);
        Assert.Equal(TransferJobState.Completed, persisted.Single(j => j.Id == qId).State);
    }

    [Fact]
    public async Task FinalizationGate_ConcurrentEnqueuesRacingWithDisposeAsyncNeverThrowOrLeaveRunningRows()
    {
        var payload = new byte[64 * 1024];
        new Random(777).NextBytes(payload);

        for (var round = 0; round < 8; round++)
        {
            var roundDb = Path.Combine(_tempDir, $"race-round-{round}.db");
            var roundDir = Path.Combine(_tempDir, $"race-dl-{round}");
            Directory.CreateDirectory(roundDir);

            var sync = new ProgrammableSyncClient();
            for (var i = 0; i < 6; i++)
            {
                sync.RemoteFiles[($"DEV_R{round}_{i}", $"/storage/emulated/0/r{i}.bin")] = payload;
            }

            var factory = new SqliteConnectionFactory(roundDb);
            await new DatabaseMigrator(factory, NullLogger<DatabaseMigrator>.Instance).MigrateAsync();
            var opRepo = new SqliteOperationRepository(factory);
            var jobRepo = new SqliteTransferJobRepository(factory);
            var engine = new OperationEngine(opRepo, new ToggleConfirmation(), new DeviceLockManager(), NullLogger<OperationEngine>.Instance);
            await engine.InitializeAsync();
            var queue = new TransferQueueService(
                sync,
                new WritableMountMutationClient(),
                jobRepo,
                engine,
                NullLogger<TransferQueueService>.Instance,
                shutdownDrainTimeout: TimeSpan.FromMilliseconds(200));
            await queue.InitializeAsync();

            var startBarrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var enqueueTasks = Enumerable.Range(0, 6).Select(i => Task.Run(async () =>
            {
                await startBarrier.Task;
                // Must NEVER throw ObjectDisposedException or LockRecursionException even when racing DisposeAsync!
                return await queue.EnqueueDownloadAsync($"DEV_R{round}_{i}", RemotePath.Create($"/storage/emulated/0/r{i}.bin"), roundDir);
            })).ToArray();

            var disposeTask = Task.Run(async () =>
            {
                await startBarrier.Task;
                await Task.Delay(round % 3); // Vary race overlap across rounds (0ms, 1ms, 2ms)
                await queue.DisposeAsync();
            });

            startBarrier.TrySetResult();
            await Task.WhenAll([.. enqueueTasks, disposeTask]);
            engine.Dispose();

            // After DisposeAsync completes, NO persisted row in SQLite may remain stuck in Running!
            var persisted = await jobRepo.GetRecentAsync(100);
            Assert.DoesNotContain(persisted, j => j.State == TransferJobState.Running);
        }
    }

    private async Task<QueueTestHarness> CreateHarnessAsync(ProgrammableSyncClient sync, TimeSpan? shutdownDrainTimeout = null)
    {
        var factory = new SqliteConnectionFactory(_dbPath);
        await new DatabaseMigrator(factory, NullLogger<DatabaseMigrator>.Instance).MigrateAsync();
        var opRepo = new SqliteOperationRepository(factory);
        var jobRepo = new SqliteTransferJobRepository(factory);
        var confirm = new ToggleConfirmation();
        var engine = new OperationEngine(opRepo, confirm, new DeviceLockManager(), NullLogger<OperationEngine>.Instance);
        await engine.InitializeAsync();
        var queue = new TransferQueueService(
            sync,
            new WritableMountMutationClient(),
            jobRepo,
            engine,
            NullLogger<TransferQueueService>.Instance,
            shutdownDrainTimeout: shutdownDrainTimeout);
        await queue.InitializeAsync();
        return new QueueTestHarness(queue, engine, opRepo, jobRepo, confirm);
    }

    private sealed class QueueTestHarness(
        TransferQueueService queue,
        OperationEngine engine,
        SqliteOperationRepository opRepo,
        SqliteTransferJobRepository jobRepo,
        ToggleConfirmation confirm) : IAsyncDisposable
    {
        public TransferQueueService Queue { get; } = queue;
        public OperationEngine Engine { get; } = engine;
        public SqliteOperationRepository OpRepo { get; } = opRepo;
        public SqliteTransferJobRepository JobRepo { get; } = jobRepo;
        public ToggleConfirmation Confirm { get; } = confirm;

        public async ValueTask DisposeAsync()
        {
            await Queue.DisposeAsync();
            Engine.Dispose();
        }
    }

    private sealed class ToggleConfirmation : IConfirmationService
    {
        public bool ShouldConfirm { get; set; } = true;
        public int CallCount { get; private set; }
        public Action? OnConfirm { get; set; }
        public Task<bool> ConfirmAsync(ConfirmationRequest request, CancellationToken cancellationToken = default)
        {
            CallCount++;
            if (ShouldConfirm)
            {
                OnConfirm?.Invoke();
            }

            return Task.FromResult(ShouldConfirm);
        }
    }

    private sealed class WritableMountMutationClient : IAdbFileMutationClient
    {
        public Task<Result<IReadOnlyList<StorageMountInfo>>> GetMountsAsync(DeviceSerial serial, CancellationToken cancellationToken = default)
        {
            IReadOnlyList<StorageMountInfo> mounts =
            [
                new() { Device = "/dev/block/dm-0", MountPoint = "/system", FilesystemType = "erofs", Options = new HashSet<string>(["ro"]) },
                new() { Device = "/dev/block/mmcblk1p1", MountPoint = "/storage/RO-SDCARD", FilesystemType = "vfat", Options = new HashSet<string>(["ro"]) },
                new() { Device = "/dev/fuse", MountPoint = "/storage/emulated", FilesystemType = "fuse", Options = new HashSet<string>(["rw", "noexec"]) },
            ];
            return Task.FromResult(Result<IReadOnlyList<StorageMountInfo>>.Success(mounts));
        }

        public Task<Result> CreateDirectoryAsync(DeviceSerial serial, RemotePath path, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
        public Task<Result> RenameAsync(DeviceSerial serial, RemotePath sourcePath, RemotePath destinationPath, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
        public Task<Result> DeleteFileAsync(DeviceSerial serial, RemotePath path, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
        public Task<Result> DeleteDirectoryAsync(DeviceSerial serial, RemotePath path, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
    }

    private sealed class ProgrammableSyncClient : IAdbSyncClient
    {
        public ConcurrentDictionary<(string Serial, string Path), byte[]> RemoteFiles { get; } = new();
        public string? SimulateDisconnectBeforeDoneOnPath { get; set; }
        public Func<string, string, CancellationToken, Task<Result<long>?>>? OnReceiveHook { get; set; }
        public Func<string, string, CancellationToken, Task<Result<long>?>>? OnSendHook { get; set; }

        public Task<Result<AdbSyncCapabilities>> GetCapabilitiesAsync(DeviceSerial serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AdbSyncCapabilities>.Success(new AdbSyncCapabilities(true, true, false, new HashSet<string>(["stat_v2", "ls_v2"]))));

        public Task<Result<AdbSyncEntry>> StatAsync(DeviceSerial serial, RemotePath path, bool followSymlinks = false, CancellationToken cancellationToken = default)
        {
            if (RemoteFiles.TryGetValue((serial.Value, path.Value), out var data))
            {
                return Task.FromResult(Result<AdbSyncEntry>.Success(new AdbSyncEntry
                {
                    Name = path.FileName,
                    FullPath = path.Value,
                    Mode = AdbSyncEntry.RegularFileMode | 0x1A4u,
                    Size = data.Length,
                    IsProtocolV2 = true,
                }));
            }

            return Task.FromResult(Result<AdbSyncEntry>.Success(new AdbSyncEntry
            {
                Name = path.FileName,
                FullPath = path.Value,
                Mode = 0,
                Errno = 2,
                IsProtocolV2 = true,
            }));
        }

        public Task<Result<IReadOnlyList<AdbSyncEntry>>> ListDirectoryAsync(DeviceSerial serial, RemotePath path, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AdbSyncEntry>>.Success([]));

        public async Task<Result<long>> SendFileAsync(
            DeviceSerial serial,
            Stream localSource,
            long? totalBytes,
            RemotePath remoteDestination,
            uint unixMode = 33188,
            DateTimeOffset? modifiedAt = null,
            IProgress<TransferProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            using var ms = new MemoryStream();
            await localSource.CopyToAsync(ms, cancellationToken).ConfigureAwait(false);
            var data = ms.ToArray();

            if (OnSendHook is not null)
            {
                var overrideRes = await OnSendHook(serial.Value, remoteDestination.Value, cancellationToken).ConfigureAwait(false);
                if (overrideRes is not null)
                {
                    return overrideRes.Value;
                }
            }

            RemoteFiles[(serial.Value, remoteDestination.Value)] = data;
            progress?.Report(new TransferProgress(data.Length, totalBytes ?? data.Length, 100.0, null, remoteDestination.FileName));
            return Result<long>.Success(data.Length);
        }

        public async Task<Result<long>> ReceiveFileAsync(
            DeviceSerial serial,
            RemotePath remoteSource,
            Stream localDestination,
            long? expectedTotalBytes = null,
            IProgress<TransferProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            if (OnReceiveHook is not null)
            {
                var overrideRes = await OnReceiveHook(serial.Value, remoteSource.Value, cancellationToken).ConfigureAwait(false);
                if (overrideRes is not null)
                {
                    return overrideRes.Value;
                }
            }

            if (!RemoteFiles.TryGetValue((serial.Value, remoteSource.Value), out var data))
            {
                return Result<long>.Failure(ErrorCode.CommandFailed, "No such file");
            }

            await localDestination.WriteAsync(data, cancellationToken).ConfigureAwait(false);
            progress?.Report(new TransferProgress(data.Length, data.Length, 100.0, null, remoteSource.FileName));

            if (string.Equals(remoteSource.Value, SimulateDisconnectBeforeDoneOnPath, StringComparison.Ordinal))
            {
                // Device sent every DATA byte, then dropped connection BEFORE DONE marker!
                return Result<long>.Failure(ErrorCode.MalformedOutput, "Unexpected EOF before DONE completion marker.");
            }

            return Result<long>.Success(data.Length);
        }
    }
}
