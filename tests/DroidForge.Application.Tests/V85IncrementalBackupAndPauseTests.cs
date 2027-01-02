using System.Text.Json;
using DroidForge.Application.Operations;
using DroidForge.Application.Services;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DroidForge.Application.Tests;

public sealed class V85IncrementalBackupAndPauseTests : IDisposable
{
    private readonly string _tempDir;

    public V85IncrementalBackupAndPauseTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "droidforge-v85-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task BackupService_CreateIncrementalBackup_ReusesUnchangedFilesAndPullsOnlyChangedOnes()
    {
        var remoteFiles = new Dictionary<string, (byte[] Bytes, DateTimeOffset Modified)>(StringComparer.Ordinal)
        {
            ["/sdcard/Download/unchanged.bin"] = ([10, 20, 30, 40, 50], new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero)),
            ["/sdcard/Download/changing.txt"] = ("VERSION-1"u8.ToArray(), new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero)),
        };

        var dev = MakeAdbDevice("PIX9INC");
        var sync = new FakeBackupSyncClient(remoteFiles);
        var repo = new InMemoryBackupRepo();
        var opEngine = new OperationEngine(
            new NullOpRepo(),
            new ApproveAllConfirmation(),
            new DeviceLockManager(),
            NullLogger<OperationEngine>.Instance,
            TimeProvider.System);

        var service = new BackupService(
            sync,
            new FakeMutationClient(),
            new SimpleDeviceRegistry([dev]),
            repo,
            opEngine,
            TimeProvider.System,
            NullLogger<BackupService>.Instance);

        var destRoot = Path.Combine(_tempDir, "backups");
        var baseRes = await service.CreateBackupAsync("PIX9INC", destRoot, ["/sdcard/Download"]);
        Assert.True(baseRes.IsSuccess);
        Assert.Equal(2, baseRes.Value.FileCount);
        Assert.Equal(2, sync.ReceivedPaths.Count);
        sync.ReceivedPaths.Clear();

        // Update only one file and add a new file on the device
        remoteFiles["/sdcard/Download/changing.txt"] = ("VERSION-2-UPDATED"u8.ToArray(), new DateTimeOffset(2027, 1, 2, 0, 0, 0, TimeSpan.Zero));
        remoteFiles["/sdcard/Download/new.log"] = ("BRAND-NEW"u8.ToArray(), new DateTimeOffset(2027, 1, 2, 0, 0, 0, TimeSpan.Zero));

        var incRes = await service.CreateIncrementalBackupAsync(
            "PIX9INC",
            destRoot,
            ["/sdcard/Download"],
            baseRes.Value.Id);

        Assert.True(incRes.IsSuccess);
        Assert.Equal(3, incRes.Value.FileCount);
        // Only the modified file and new file were pulled over ADB Sync!
        Assert.DoesNotContain("/sdcard/Download/unchanged.bin", sync.ReceivedPaths);
        Assert.Contains("/sdcard/Download/changing.txt", sync.ReceivedPaths);
        Assert.Contains("/sdcard/Download/new.log", sync.ReceivedPaths);

        // Resulting incremental archive is 100% standalone-verifiable!
        var manifestRaw = await File.ReadAllTextAsync(Path.Combine(incRes.Value.BackupPath, "manifest.json"));
        var manifest = JsonSerializer.Deserialize<BackupManifest>(manifestRaw, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        Assert.NotNull(manifest);
        Assert.Equal(baseRes.Value.Id, manifest!.BaseBackupId);
        Assert.Equal(1, manifest.DeduplicatedFilesCount);
        Assert.Equal(5L, manifest.DeduplicatedBytes);

        var verifyRes = await service.VerifyBackupAsync(incRes.Value.Id);
        Assert.True(verifyRes.IsSuccess);
        Assert.True(verifyRes.Value.IsValid);
        Assert.Equal(3, verifyRes.Value.CheckedFileCount);
    }

    [Fact]
    public async Task TransferQueueService_PauseAndResume_WorksForQueuedAndRunningJobs()
    {
        var jobRepo = new InMemoryTransferRepo();
        var opEngine = new OperationEngine(
            new NullOpRepo(),
            new ApproveAllConfirmation(),
            new DeviceLockManager(),
            NullLogger<OperationEngine>.Instance,
            TimeProvider.System);

        var blocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sync = new BlockingDownloadSyncClient(blocker.Task);

        await using var queue = new TransferQueueService(
            sync,
            new FakeMutationClient(),
            jobRepo,
            opEngine,
            NullLogger<TransferQueueService>.Instance);

        var d1 = Path.Combine(_tempDir, "dl1");
        var d2 = Path.Combine(_tempDir, "dl2");
        Directory.CreateDirectory(d1);
        Directory.CreateDirectory(d2);

        var j1 = await queue.EnqueueDownloadAsync("DEV_P", RemotePath.Create("/sdcard/a.bin"), d1);
        var j2 = await queue.EnqueueDownloadAsync("DEV_P", RemotePath.Create("/sdcard/b.bin"), d2);
        Assert.True(j1.IsSuccess);
        Assert.True(j2.IsSuccess);

        // Pause queued job #2 immediately before it runs, and pause running job #1 mid-flight
        Assert.True(await queue.PauseJobAsync(j2.Value.Id));
        var j2Paused = queue.Jobs.Single(j => j.Id == j2.Value.Id);
        Assert.Equal(TransferJobState.Paused, j2Paused.State);

        await sync.StartedFirstReceive.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(await queue.PauseJobAsync(j1.Value.Id));

        // Wait briefly for worker loop to transition j1 -> Paused
        for (var i = 0; i < 60 && queue.Jobs.Single(j => j.Id == j1.Value.Id).State != TransferJobState.Paused; i++)
        {
            await Task.Delay(25);
        }
        Assert.Equal(TransferJobState.Paused, queue.Jobs.Single(j => j.Id == j1.Value.Id).State);

        // ResumeAll transitions both Paused jobs -> Queued and lets them finish cleanly
        sync.AllowImmediateCompletion = true;
        blocker.TrySetResult();

        var resumedCount = await queue.ResumeAllAsync();
        Assert.Equal(2, resumedCount);

        var done1 = await queue.WaitForJobAsync(j1.Value.Id);
        var done2 = await queue.WaitForJobAsync(j2.Value.Id);
        Assert.Equal(TransferJobState.Completed, done1?.State);
        Assert.Equal(TransferJobState.Completed, done2?.State);
    }

    private static AndroidDevice MakeAdbDevice(string serial) => new()
    {
        Serial = serial,
        Engine = DeviceEngine.Adb,
        Status = DeviceStatus.Online,
        Mode = DeviceMode.System,
        ConnectionType = ConnectionType.Usb,
        Info = new DeviceInfo { Manufacturer = "Google", Model = "Pixel 9", AndroidVersion = "15", SdkLevel = 35 },
    };

    private sealed class ApproveAllConfirmation : IConfirmationService
    {
        public Task<bool> ConfirmAsync(ConfirmationRequest request, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private sealed class NullOpRepo : IOperationRepository
    {
        public Task SaveAsync(OperationRecord operation, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<OperationRecord>> GetRecentAsync(int limit, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<OperationRecord>>([]);
        public Task<OperationRecord?> GetAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<OperationRecord?>(null);
        public Task<int> MarkInterruptedAsync(DateTimeOffset now, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<int> DeleteAllAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
    }

    private sealed class SimpleDeviceRegistry(IReadOnlyList<AndroidDevice> devices) : IDeviceRegistry
    {
        public IReadOnlyList<AndroidDevice> Devices { get; } = devices;
        public AndroidDevice? SelectedDevice => Devices.FirstOrDefault();
        public ConnectionState ConnectionState => new();
        public IReadOnlyList<DeviceSession> Sessions => [];
        public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices => [];
        public event EventHandler? StateChanged { add { } remove { } }
        public void SelectDevice(string? serial) { }
        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<AndroidDevice>>.Success(Devices));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
    }

    private sealed class InMemoryBackupRepo : IBackupRepository
    {
        private readonly List<BackupRecord> _records = [];
        private readonly Dictionary<string, IReadOnlyList<BackupFileEntry>> _files = new(StringComparer.Ordinal);
        public Task<IReadOnlyList<BackupRecord>> GetAllAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<BackupRecord>>(_records.ToList());
        public Task<BackupRecord?> GetByIdAsync(string backupId, CancellationToken cancellationToken = default) => Task.FromResult(_records.FirstOrDefault(r => r.Id == backupId));
        public Task<IReadOnlyList<BackupFileEntry>> GetFilesAsync(string backupId, CancellationToken cancellationToken = default) => Task.FromResult(_files.TryGetValue(backupId, out var list) ? list : []);
        public Task UpsertAsync(BackupRecord record, IReadOnlyList<BackupFileEntry> files, CancellationToken cancellationToken = default)
        {
            _records.RemoveAll(r => r.Id == record.Id);
            _records.Add(record);
            _files[record.Id] = files;
            return Task.CompletedTask;
        }
        public Task DeleteAsync(string backupId, CancellationToken cancellationToken = default) { _records.RemoveAll(r => r.Id == backupId); return Task.CompletedTask; }
    }

    private sealed class FakeBackupSyncClient(Dictionary<string, (byte[] Bytes, DateTimeOffset Modified)> files) : IAdbSyncClient
    {
        public List<string> ReceivedPaths { get; } = [];
        public Task<Result<AdbSyncCapabilities>> GetCapabilitiesAsync(DeviceSerial serial, CancellationToken cancellationToken = default) => Task.FromResult(Result<AdbSyncCapabilities>.Success(new AdbSyncCapabilities(true, true, true, new HashSet<string>())));
        public Task<Result<AdbSyncEntry>> StatAsync(DeviceSerial serial, RemotePath path, bool followSymlinks = false, CancellationToken cancellationToken = default)
        {
            if (path.Value == "/sdcard/Download")
            {
                return Task.FromResult(Result<AdbSyncEntry>.Success(new AdbSyncEntry { Name = "Download", FullPath = path.Value, Mode = AdbSyncEntry.DirectoryMode | 0x1ED, Size = 0 }));
            }
            if (files.TryGetValue(path.Value, out var f))
            {
                return Task.FromResult(Result<AdbSyncEntry>.Success(new AdbSyncEntry { Name = path.FileName, FullPath = path.Value, Mode = AdbSyncEntry.RegularFileMode | 0x1A4, Size = f.Bytes.Length, ModifiedAt = f.Modified }));
            }
            return Task.FromResult(Result<AdbSyncEntry>.Success(new AdbSyncEntry { Name = path.FileName, FullPath = path.Value, Mode = 0, Size = 0 }));
        }
        public Task<Result<IReadOnlyList<AdbSyncEntry>>> ListDirectoryAsync(DeviceSerial serial, RemotePath path, CancellationToken cancellationToken = default)
        {
            if (path.Value != "/sdcard/Download")
            {
                return Task.FromResult(Result<IReadOnlyList<AdbSyncEntry>>.Success([]));
            }
            var entries = files.Select(kvp => new AdbSyncEntry
            {
                Name = Path.GetFileName(kvp.Key),
                FullPath = kvp.Key,
                Mode = AdbSyncEntry.RegularFileMode | 0x1A4,
                Size = kvp.Value.Bytes.Length,
                ModifiedAt = kvp.Value.Modified,
            }).ToArray();
            return Task.FromResult<Result<IReadOnlyList<AdbSyncEntry>>>(Result<IReadOnlyList<AdbSyncEntry>>.Success(entries));
        }
        public Task<Result<long>> SendFileAsync(DeviceSerial serial, Stream localSource, long? totalBytes, RemotePath remoteDestination, uint unixMode = 0x81A4, DateTimeOffset? modifiedAt = null, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public async Task<Result<long>> ReceiveFileAsync(DeviceSerial serial, RemotePath remoteSource, Stream localDestination, long? expectedTotalBytes = null, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            ReceivedPaths.Add(remoteSource.Value);
            var bytes = files[remoteSource.Value].Bytes;
            await localDestination.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            return Result<long>.Success(bytes.Length);
        }
    }

    private sealed class BlockingDownloadSyncClient(Task releaseSignal) : IAdbSyncClient
    {
        public SemaphoreSlim StartedFirstReceive { get; } = new(0, 10);
        public bool AllowImmediateCompletion { get; set; }
        public Task<Result<AdbSyncCapabilities>> GetCapabilitiesAsync(DeviceSerial serial, CancellationToken cancellationToken = default) => Task.FromResult(Result<AdbSyncCapabilities>.Success(new AdbSyncCapabilities(true, true, true, new HashSet<string>())));
        public Task<Result<AdbSyncEntry>> StatAsync(DeviceSerial serial, RemotePath path, bool followSymlinks = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AdbSyncEntry>.Success(new AdbSyncEntry { Name = path.FileName, FullPath = path.Value, Mode = AdbSyncEntry.RegularFileMode | 0x1A4, Size = 4 }));
        public Task<Result<IReadOnlyList<AdbSyncEntry>>> ListDirectoryAsync(DeviceSerial serial, RemotePath path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<long>> SendFileAsync(DeviceSerial serial, Stream localSource, long? totalBytes, RemotePath remoteDestination, uint unixMode = 0x81A4, DateTimeOffset? modifiedAt = null, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public async Task<Result<long>> ReceiveFileAsync(DeviceSerial serial, RemotePath remoteSource, Stream localDestination, long? expectedTotalBytes = null, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            StartedFirstReceive.Release();
            if (!AllowImmediateCompletion)
            {
                await releaseSignal.WaitAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }

            byte[] payload = [1, 2, 3, 4];
            await localDestination.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            return Result<long>.Success(payload.Length);
        }
    }

    private sealed class InMemoryTransferRepo : ITransferJobRepository
    {
        private readonly Dictionary<Guid, TransferJob> _jobs = [];
        public Task<bool> SaveAsync(TransferJob job, CancellationToken cancellationToken = default)
        {
            _jobs[job.Id] = job;
            return Task.FromResult(true);
        }
        public Task<bool> TryRequeueForRetryAsync(TransferJob retriedJob, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<TransferJob?> GetAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult(_jobs.TryGetValue(id, out var j) ? j : null);
        public Task<IReadOnlyList<TransferJob>> GetRecentAsync(int limit = 200, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<TransferJob>>(_jobs.Values.ToArray());
        public Task<IReadOnlyList<TransferJob>> GetByStateAsync(TransferJobState state, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<TransferJob>>(_jobs.Values.Where(j => j.State == state).ToArray());
        public Task<int> MarkRunningAsInterruptedAsync(DateTimeOffset recoveredAt, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task UpdateInterruptedPartialFileStateAsync(Guid id, string partialFileState, DateTimeOffset updatedAt, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<int> DeleteTerminalAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
    }

    private sealed class FakeMutationClient : IAdbFileMutationClient
    {
        public Task<Result<IReadOnlyList<StorageMountInfo>>> GetMountsAsync(DeviceSerial serial, CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<StorageMountInfo>>.Success([]));
        public Task<Result> CreateDirectoryAsync(DeviceSerial serial, RemotePath path, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
        public Task<Result> RenameAsync(DeviceSerial serial, RemotePath sourcePath, RemotePath destinationPath, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
        public Task<Result> DeleteFileAsync(DeviceSerial serial, RemotePath path, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
        public Task<Result> DeleteDirectoryAsync(DeviceSerial serial, RemotePath path, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
    }
}
