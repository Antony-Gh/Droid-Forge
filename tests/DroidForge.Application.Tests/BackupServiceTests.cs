using System.Text;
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

public sealed class BackupServiceTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "droidforge-backup-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public async Task CreateVerifyPreviewAndRestore_RoundTripWithSha256IntegrityAndConflictPolicies()
    {
        var remoteFiles = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["/sdcard/DCIM/photo1.jpg"] = Encoding.UTF8.GetBytes("FAKE-JPEG-DATA-12345"),
            ["/sdcard/Documents/notes.txt"] = Encoding.UTF8.GetBytes("DroidForge selective backup note."),
        };

        var sync = new FakeBackupSyncClient(remoteFiles);
        var mutation = new FakeBackupMutationClient();
        var repo = new InMemoryBackupRepository();
        var service = CreateService(sync, mutation, repo, confirmAll: true);

        // 1. Create backup
        var createRes = await service.CreateBackupAsync(
            "DEV001",
            _tempRoot,
            ["/sdcard/DCIM", "/sdcard/Documents"]);

        Assert.True(createRes.IsSuccess);
        Assert.Equal(2, createRes.Value.FileCount);
        Assert.True(File.Exists(Path.Combine(createRes.Value.BackupPath, "manifest.json")));
        Assert.False(File.Exists(Path.Combine(createRes.Value.BackupPath, ".droidforge-incomplete")));

        // 2. Verify clean archive
        var verifyOk = await service.VerifyBackupAsync(createRes.Value.Id);
        Assert.True(verifyOk.IsSuccess);
        Assert.True(verifyOk.Value.IsValid);
        Assert.Equal(2, verifyOk.Value.CheckedFileCount);
        Assert.Equal(0, verifyOk.Value.CorruptedFiles);
        Assert.Equal(0, verifyOk.Value.MissingFiles);

        // 3. Remove one file on the device and preview restore -> 1 existing, 1 new
        remoteFiles.Remove("/sdcard/Documents/notes.txt");
        var previewRes = await service.PreviewRestoreAsync("DEV001", createRes.Value.Id);
        Assert.True(previewRes.IsSuccess);
        Assert.Equal(1, previewRes.Value.ExistingCount);
        Assert.Equal(1, previewRes.Value.NewCount);

        // 4. Restore both with SkipExisting -> 1 restored, 1 skipped
        var allPaths = previewRes.Value.Items.Select(i => i.RelativePath).ToList();
        var restoreSkip = await service.RestoreBackupAsync(
            "DEV001",
            createRes.Value.Id,
            allPaths,
            BackupRestoreConflictMode.SkipExisting);

        Assert.True(restoreSkip.IsSuccess);
        Assert.Equal(1, restoreSkip.Value.RestoredFiles);
        Assert.Equal(1, restoreSkip.Value.HashVerifiedFiles);
        Assert.Equal(0, restoreSkip.Value.SizeOnlyVerifiedFiles);
        Assert.Equal(1, restoreSkip.Value.SkippedFiles);
        Assert.True(remoteFiles.ContainsKey("/sdcard/Documents/notes.txt"));

        // 5. Tamper with a file inside the archive -> VerifyBackupAsync catches corruption!
        var backedUpNote = Path.Combine(createRes.Value.BackupPath, "files", "sdcard", "Documents", "notes.txt");
        await File.WriteAllTextAsync(backedUpNote, "TAMPERED-CONTENT-XYZ-123456789012");
        var verifyTampered = await service.VerifyBackupAsync(createRes.Value.Id);
        Assert.True(verifyTampered.IsSuccess);
        Assert.False(verifyTampered.Value.IsValid);
        Assert.Equal(1, verifyTampered.Value.CorruptedFiles);
    }

    [Fact]
    public async Task CreateBackupAsync_BlocksProtectedSystemPathOutsideSharedStorage()
    {
        var service = CreateService(new FakeBackupSyncClient([]), new FakeBackupMutationClient(), new InMemoryBackupRepository(), confirmAll: true);
        var res = await service.CreateBackupAsync("DEV001", _tempRoot, ["/data/data"]);
        Assert.False(res.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, res.Error.Code);
    }

    [Fact]
    public async Task VerifyBackupAsync_DetectsIncompleteMarkerAndRefusesRestore()
    {
        var remoteFiles = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["/sdcard/Download/report.pdf"] = "PDF-PAYLOAD"u8.ToArray(),
        };
        var repo = new InMemoryBackupRepository();
        var service = CreateService(new FakeBackupSyncClient(remoteFiles), new FakeBackupMutationClient(), repo, confirmAll: true);

        var created = await service.CreateBackupAsync("DEV001", _tempRoot, ["/sdcard/Download"]);
        Assert.True(created.IsSuccess);

        // Simulate incomplete marker left behind by an interrupted job
        await File.WriteAllTextAsync(Path.Combine(created.Value.BackupPath, ".droidforge-incomplete"), "interrupted");

        var verify = await service.VerifyBackupAsync(created.Value.Id);
        Assert.True(verify.IsSuccess);
        Assert.False(verify.Value.IsValid);
        Assert.True(verify.Value.IsIncomplete);

        var preview = await service.PreviewRestoreAsync("DEV001", created.Value.Id);
        Assert.False(preview.IsSuccess);
    }

    private static BackupService CreateService(
        IAdbSyncClient sync,
        IAdbFileMutationClient mutation,
        IBackupRepository repo,
        bool confirmAll)
    {
        var registry = new OnlineAdbRegistry("DEV001");
        var engine = new OperationEngine(
            new InMemoryOperationRepository(),
            new AutoConfirmationService(confirmAll),
            new DeviceLockManager(),
            NullLogger<OperationEngine>.Instance,
            TimeProvider.System);

        return new BackupService(
            sync,
            mutation,
            registry,
            repo,
            engine,
            TimeProvider.System,
            NullLogger<BackupService>.Instance);
    }

    private sealed class FakeBackupSyncClient(Dictionary<string, byte[]> files) : IAdbSyncClient
    {
        public Task<Result<AdbSyncCapabilities>> GetCapabilitiesAsync(DeviceSerial serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AdbSyncCapabilities>.Success(new AdbSyncCapabilities(true, true, false, new HashSet<string>())));

        public Task<Result<AdbSyncEntry>> StatAsync(DeviceSerial serial, RemotePath path, bool followSymlinks = false, CancellationToken cancellationToken = default)
        {
            if (files.TryGetValue(path.Value, out var data))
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
            }));
        }

        public Task<Result<IReadOnlyList<AdbSyncEntry>>> ListDirectoryAsync(DeviceSerial serial, RemotePath path, CancellationToken cancellationToken = default)
        {
            var prefix = path.Value.TrimEnd('/') + "/";
            var list = new List<AdbSyncEntry>();
            foreach (var kvp in files)
            {
                if (!kvp.Key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    continue;
                }

                var remainder = kvp.Key[prefix.Length..];
                if (!remainder.Contains('/'))
                {
                    list.Add(new AdbSyncEntry
                    {
                        Name = remainder,
                        FullPath = kvp.Key,
                        Mode = AdbSyncEntry.RegularFileMode | 0x1A4u,
                        Size = kvp.Value.Length,
                        IsProtocolV2 = true,
                    });
                }
            }

            return Task.FromResult(Result<IReadOnlyList<AdbSyncEntry>>.Success(list));
        }

        public async Task<Result<long>> SendFileAsync(DeviceSerial serial, Stream localSource, long? totalBytes, RemotePath remoteDestination, uint unixMode = 0x81A4, DateTimeOffset? modifiedAt = null, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            using var ms = new MemoryStream();
            await localSource.CopyToAsync(ms, cancellationToken).ConfigureAwait(false);
            var payload = ms.ToArray();
            files[remoteDestination.Value] = payload;
            return Result<long>.Success(payload.Length);
        }

        public async Task<Result<long>> ReceiveFileAsync(DeviceSerial serial, RemotePath remoteSource, Stream localDestination, long? expectedTotalBytes = null, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            if (!files.TryGetValue(remoteSource.Value, out var data))
            {
                return Result<long>.Failure(ErrorCode.CommandFailed, "File not found");
            }

            await localDestination.WriteAsync(data, cancellationToken).ConfigureAwait(false);
            return Result<long>.Success(data.Length);
        }
    }

    private sealed class FakeBackupMutationClient : IAdbFileMutationClient
    {
        public Task<Result<IReadOnlyList<StorageMountInfo>>> GetMountsAsync(DeviceSerial serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<StorageMountInfo>>.Success([]));

        public Task<Result> CreateDirectoryAsync(DeviceSerial serial, RemotePath path, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());

        public Task<Result> RenameAsync(DeviceSerial serial, RemotePath sourcePath, RemotePath destinationPath, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());

        public Task<Result> DeleteFileAsync(DeviceSerial serial, RemotePath path, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());

        public Task<Result> DeleteDirectoryAsync(DeviceSerial serial, RemotePath path, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());
    }

    private sealed class InMemoryBackupRepository : IBackupRepository
    {
        private readonly Dictionary<string, (BackupRecord Record, IReadOnlyList<BackupFileEntry> Files)> _store = new(StringComparer.Ordinal);

        public Task<IReadOnlyList<BackupRecord>> GetAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<BackupRecord>>(_store.Values.Select(v => v.Record).OrderByDescending(r => r.CreatedAt).ToList());

        public Task<BackupRecord?> GetByIdAsync(string backupId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_store.TryGetValue(backupId, out var v) ? v.Record : null);

        public Task<IReadOnlyList<BackupFileEntry>> GetFilesAsync(string backupId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<BackupFileEntry>>(_store.TryGetValue(backupId, out var v) ? v.Files : []);

        public Task UpsertAsync(BackupRecord record, IReadOnlyList<BackupFileEntry> files, CancellationToken cancellationToken = default)
        {
            _store[record.Id] = (record, files);
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string backupId, CancellationToken cancellationToken = default)
        {
            _store.Remove(backupId);
            return Task.CompletedTask;
        }
    }

    private sealed class InMemoryOperationRepository : IOperationRepository
    {
        private readonly List<OperationRecord> _ops = [];
        public Task SaveAsync(OperationRecord operation, CancellationToken cancellationToken = default) { _ops.RemoveAll(o => o.Id == operation.Id); _ops.Add(operation); return Task.CompletedTask; }
        public Task<IReadOnlyList<OperationRecord>> GetRecentAsync(int limit, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<OperationRecord>>(_ops.Take(limit).ToList());
        public Task<OperationRecord?> GetAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult(_ops.FirstOrDefault(o => o.Id == id));
        public Task<int> MarkInterruptedAsync(DateTimeOffset now, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<int> DeleteAllAsync(CancellationToken cancellationToken = default) { var c = _ops.Count; _ops.Clear(); return Task.FromResult(c); }
    }

    private sealed class AutoConfirmationService(bool approve) : IConfirmationService
    {
        public Task<bool> ConfirmAsync(ConfirmationRequest request, CancellationToken cancellationToken = default) => Task.FromResult(approve);
    }

    private sealed class OnlineAdbRegistry(string serial) : IDeviceRegistry
    {
        private readonly AndroidDevice _device = new()
        {
            Serial = serial,
            ListingModel = "Galaxy_S20_FE",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
        };
        public IReadOnlyList<AndroidDevice> Devices => [_device];
        public AndroidDevice? SelectedDevice => _device;
        public ConnectionState ConnectionState { get; } = new() { AdbTool = ToolInfo.NotChecked(ToolKind.Adb), FastbootTool = ToolInfo.NotChecked(ToolKind.Fastboot) };
        public IReadOnlyList<DeviceSession> Sessions => [];
        public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices => [];
        public event EventHandler? StateChanged { add { } remove { } }
        public void SelectDevice(string? serial1) { }
        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<AndroidDevice>>.Success(Devices));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
    }
}
