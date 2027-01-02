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
    public async Task EncryptedBackup_RoundTripEncryptsOnDiskRejectsWrongPassphraseAndRestoresPlaintext()
    {
        var secretPayload = Encoding.UTF8.GetBytes("TopSecretBackupPayload_1234567890_MultiBlock!");
        var remoteFiles = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["/sdcard/Documents/vault.txt"] = secretPayload,
        };

        var sync = new FakeBackupSyncClient(remoteFiles);
        var mutation = new FakeBackupMutationClient();
        var repo = new InMemoryBackupRepository();
        var service = CreateService(sync, mutation, repo, confirmAll: true);

        const string passphrase = "CorrectHorseBatteryStaple!v8";
        var createRes = await service.CreateBackupAsync(
            "DEV001",
            _tempRoot,
            ["/sdcard/Documents"],
            passphrase);
        Assert.True(createRes.IsSuccess);

        var encPath = Path.Combine(createRes.Value.BackupPath, "files", "sdcard", "Documents", "vault.txt.dfenc");
        var plainPath = Path.Combine(createRes.Value.BackupPath, "files", "sdcard", "Documents", "vault.txt");
        Assert.True(File.Exists(encPath));
        Assert.False(File.Exists(plainPath));
        Assert.DoesNotContain("TopSecretBackupPayload", Encoding.UTF8.GetString(await File.ReadAllBytesAsync(encPath)), StringComparison.Ordinal);

        // Cipher-only verify succeeds without passphrase (marked CiphertextVerifiedOnly = true);
        // verify WITH correct passphrase decrypts and validates plaintext (CiphertextVerifiedOnly = false).
        var cipherVerify = await service.VerifyBackupAsync(createRes.Value.Id);
        Assert.True(cipherVerify.IsSuccess);
        Assert.True(cipherVerify.Value.IsValid);
        Assert.True(cipherVerify.Value.CiphertextVerifiedOnly);

        var fullVerifyOk = await service.VerifyBackupAsync(createRes.Value.Id, passphrase);
        Assert.True(fullVerifyOk.IsSuccess);
        Assert.True(fullVerifyOk.Value.IsValid);
        Assert.False(fullVerifyOk.Value.CiphertextVerifiedOnly);

        var wrongPassVerify = await service.VerifyBackupAsync(createRes.Value.Id, "WrongPassphrase");
        Assert.True(wrongPassVerify.IsSuccess);
        Assert.False(wrongPassVerify.Value.IsValid);
        Assert.Equal(1, wrongPassVerify.Value.CorruptedFiles);

        // Remove on device and verify restore refuses empty passphrase, then restores exact plaintext with valid passphrase
        remoteFiles.Remove("/sdcard/Documents/vault.txt");
        var missingPassRestore = await service.RestoreBackupAsync(
            "DEV001",
            createRes.Value.Id,
            ["sdcard/Documents/vault.txt"],
            BackupRestoreConflictMode.OverwriteExisting,
            decryptionPassword: null);
        Assert.False(missingPassRestore.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, missingPassRestore.Error.Code);

        var okRestore = await service.RestoreBackupAsync(
            "DEV001",
            createRes.Value.Id,
            ["sdcard/Documents/vault.txt"],
            BackupRestoreConflictMode.OverwriteExisting,
            decryptionPassword: passphrase);
        Assert.True(okRestore.IsSuccess);
        Assert.Equal(1, okRestore.Value.RestoredFiles);
        Assert.Equal(1, okRestore.Value.HashVerifiedFiles);
        Assert.Equal(secretPayload, remoteFiles["/sdcard/Documents/vault.txt"]);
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

    [Fact]
    public async Task CreateBackupAsync_PrefersVerifiedCompanionStreamWhenStorageGranted_AndFallsBackToAdbSyncPerFile()
    {
        var remoteFiles = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["/sdcard/DCIM/shot.jpg"] = "COMPANION-BINARY-JPG"u8.ToArray(),
            ["/sdcard/Documents/fallback.txt"] = "SYNC-FALLBACK-TEXT"u8.ToArray(),
        };

        var sync = new FakeBackupSyncClient(remoteFiles);
        var mutation = new FakeBackupMutationClient();
        var repo = new InMemoryBackupRepository();
        var session = new FakeBackupCompanionSession(new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["/sdcard/DCIM/shot.jpg"] = remoteFiles["/sdcard/DCIM/shot.jpg"],
            // Omit /sdcard/Documents/fallback.txt so StreamBackupFileAsync fails and falls back cleanly to IAdbSyncClient.
        });
        var companionSvc = new FakeCompanionSessionService(session);
        var service = CreateService(sync, mutation, repo, confirmAll: true, companionSvc);

        var createRes = await service.CreateBackupAsync(
            "DEV001",
            _tempRoot,
            ["/sdcard/DCIM", "/sdcard/Documents"]);

        Assert.True(createRes.IsSuccess);
        Assert.Equal(2, createRes.Value.FileCount);
        Assert.Contains("/sdcard/DCIM/shot.jpg", session.StreamedPaths);
        Assert.DoesNotContain("/sdcard/DCIM/shot.jpg", sync.ReceivedPaths);
        Assert.Contains("/sdcard/Documents/fallback.txt", sync.ReceivedPaths);

        var verify = await service.VerifyBackupAsync(createRes.Value.Id);
        Assert.True(verify.IsSuccess);
        Assert.True(verify.Value.IsValid);
    }

    [Fact]
    public async Task CreateBackupAsync_RejectsReservedOrReparseDestination_AndDisposesBrokenCompanionSession()
    {
        var remoteFiles = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["/sdcard/DCIM/shot.jpg"] = "FALLBACK-JPG-BYTES"u8.ToArray(),
        };

        var sync = new FakeBackupSyncClient(remoteFiles);
        var mutation = new FakeBackupMutationClient();
        var repo = new InMemoryBackupRepository();

        // 1. Reparse point destination root must be rejected (on Windows NTFS junction).
        if (OperatingSystem.IsWindows())
        {
            var realTarget = Path.Combine(_tempRoot, "real_target");
            var junctionPath = Path.Combine(_tempRoot, "junction_dest");
            Directory.CreateDirectory(realTarget);
            var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{junctionPath}\" \"{realTarget}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            mklink?.WaitForExit();
            if (Directory.Exists(junctionPath))
            {
                var svcBlocked = CreateService(sync, mutation, repo, confirmAll: true);
                var juncRes = await svcBlocked.CreateBackupAsync("DEV001", junctionPath, ["/sdcard/DCIM"]);
                Assert.False(juncRes.IsSuccess);
                Assert.Equal(ErrorCode.ValidationFailed, juncRes.Error.Code);
            }
        }

        // 2. Broken companion stream returning ConnectionRefused must dispose session and fall back cleanly to sync.
        var brokenSession = new FakeBackupCompanionSession(new Dictionary<string, byte[]>(StringComparer.Ordinal))
        {
            ForceTransportFailure = true,
        };
        var service = CreateService(sync, mutation, repo, confirmAll: true, new FakeCompanionSessionService(brokenSession));
        var createRes = await service.CreateBackupAsync("DEV001", _tempRoot, ["/sdcard/DCIM"]);
        Assert.True(createRes.IsSuccess);
        Assert.True(brokenSession.Disposed);
        Assert.Contains("/sdcard/DCIM/shot.jpg", sync.ReceivedPaths);
    }

    [Fact]
    public async Task BackupHardening_ScanFailureAborts_CaseCollisionsSurvive_AndMissingMtimeForcesPull()
    {
        // 1. Subtree scan failure must fail backup rather than silently succeeding partial archive.
        var files1 = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["/sdcard/Documents/ok.txt"] = "ok"u8.ToArray(),
        };
        var failSync = new FakeBackupSyncClient(files1)
        {
            FailingDirectories = { "/sdcard/Documents/LockedSub" },
            SubDirectories = { ["/sdcard/Documents"] = ["/sdcard/Documents/LockedSub"] },
        };
        var repo = new InMemoryBackupRepository();
        var svc1 = CreateService(failSync, new FakeBackupMutationClient(), repo, confirmAll: true);
        var failedScan = await svc1.CreateBackupAsync("DEV001", _tempRoot, ["/sdcard/Documents"]);
        Assert.False(failedScan.IsSuccess);
        Assert.Contains("Backup scan failed", failedScan.Error.Message, StringComparison.OrdinalIgnoreCase);

        // 2. Case-colliding POSIX files (Report.txt vs report.txt) disambiguate cleanly on disk and pass VerifyBackupAsync.
        var colliding = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["/sdcard/Documents/Report.txt"] = "UPPER"u8.ToArray(),
            ["/sdcard/Documents/report.txt"] = "lower"u8.ToArray(),
        };
        var collSync = new FakeBackupSyncClient(colliding);
        var svc2 = CreateService(collSync, new FakeBackupMutationClient(), repo, confirmAll: true);
        var collBackup = await svc2.CreateBackupAsync("DEV001", _tempRoot, ["/sdcard/Documents"]);
        Assert.True(collBackup.IsSuccess);
        Assert.Equal(2, collBackup.Value.FileCount);

        var collVerify = await svc2.VerifyBackupAsync(collBackup.Value.Id);
        Assert.True(collVerify.IsSuccess);
        Assert.True(collVerify.Value.IsValid);
        Assert.Equal(2, collVerify.Value.CheckedFileCount);

        // 3. Incremental backup with null ModifiedAt must NOT reuse stale same-size baseline files.
        var incFiles = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["/sdcard/Documents/data.bin"] = [1, 2, 3, 4],
        };
        var incSync = new FakeBackupSyncClient(incFiles);
        var svc3 = CreateService(incSync, new FakeBackupMutationClient(), repo, confirmAll: true);
        var baseRes = await svc3.CreateBackupAsync("DEV001", _tempRoot, ["/sdcard/Documents"]);
        Assert.True(baseRes.IsSuccess);

        incFiles["/sdcard/Documents/data.bin"] = [9, 8, 7, 6]; // Same 4 bytes, ModifiedAt is null!
        incSync.ReceivedPaths.Clear();
        var incRes = await svc3.CreateIncrementalBackupAsync("DEV001", _tempRoot, ["/sdcard/Documents"], baseRes.Value.Id);
        Assert.True(incRes.IsSuccess);
        Assert.Contains("/sdcard/Documents/data.bin", incSync.ReceivedPaths);

        // 4. Encrypted multi-file restore fast-fails immediately on first wrong passphrase instead of retrying all files.
        var multiEncFiles = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["/sdcard/Documents/a.txt"] = "alpha"u8.ToArray(),
            ["/sdcard/Documents/b.txt"] = "beta"u8.ToArray(),
            ["/sdcard/Documents/c.txt"] = "gamma"u8.ToArray(),
        };
        var encSync = new FakeBackupSyncClient(multiEncFiles);
        var svc4 = CreateService(encSync, new FakeBackupMutationClient(), repo, confirmAll: true);
        var encCreate = await svc4.CreateBackupAsync("DEV001", _tempRoot, ["/sdcard/Documents"], "RightPass123!");
        Assert.True(encCreate.IsSuccess);

        var wrongRestore = await svc4.RestoreBackupAsync(
            "DEV001",
            encCreate.Value.Id,
            ["sdcard/Documents/a.txt", "sdcard/Documents/b.txt", "sdcard/Documents/c.txt"],
            BackupRestoreConflictMode.OverwriteExisting,
            decryptionPassword: "WrongPass!");
        Assert.False(wrongRestore.IsSuccess);
        Assert.Contains("Incorrect backup passphrase", wrongRestore.Error.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static BackupService CreateService(
        IAdbSyncClient sync,
        IAdbFileMutationClient mutation,
        IBackupRepository repo,
        bool confirmAll,
        ICompanionSessionService? companionSessionService = null)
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
            NullLogger<BackupService>.Instance,
            companionSessionService);
    }

    private sealed class FakeBackupSyncClient(Dictionary<string, byte[]> files) : IAdbSyncClient
    {
        public HashSet<string> FailingDirectories { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, IReadOnlyList<string>> SubDirectories { get; } = new(StringComparer.Ordinal);
        public List<string> ReceivedPaths { get; } = [];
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
            if (FailingDirectories.Contains(path.Value))
            {
                return Task.FromResult(Result<IReadOnlyList<AdbSyncEntry>>.Failure(ErrorCode.PermissionDenied, $"Permission denied reading {path.Value}"));
            }

            var prefix = path.Value.TrimEnd('/') + "/";
            var list = new List<AdbSyncEntry>();
            if (SubDirectories.TryGetValue(path.Value, out var subDirs))
            {
                foreach (var dir in subDirs)
                {
                    var trimmed = dir.TrimEnd('/');
                    var name = trimmed[(trimmed.LastIndexOf('/') + 1)..];
                    list.Add(new AdbSyncEntry
                    {
                        Name = name,
                        FullPath = trimmed,
                        Mode = AdbSyncEntry.DirectoryMode | 0x1FDu,
                        IsProtocolV2 = true,
                    });
                }
            }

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

            ReceivedPaths.Add(remoteSource.Value);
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

    private sealed class FakeCompanionSessionService(ICompanionSession session) : ICompanionSessionService
    {
        public Task<Result<ICompanionSession>> OpenVerifiedSessionAsync(
            string serial,
            CompanionHelperProfile? profileOverride = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<ICompanionSession>.Success(session));
    }

    private sealed class FakeBackupCompanionSession(Dictionary<string, byte[]> files) : ICompanionSession
    {
        public bool ForceTransportFailure { get; init; }
        public bool Disposed { get; private set; }
        public List<string> StreamedPaths { get; } = [];
        public DeviceSerial DeviceSerial { get; } = DeviceSerial.TryCreate("DEV001", out var s) ? s!.Value : throw new InvalidOperationException();
        public int LocalForwardPort => 15000;

        public Task<Result<long>> PingAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<long>.Success(1L));

        public Task<Result<CompanionCapabilities>> GetCapabilitiesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<CompanionCapabilities>.Success(new CompanionCapabilities(
                SdkInt: 35,
                VersionName: "4.0.0",
                VersionCode: 3,
                ContactsGranted: true,
                CallLogGranted: true,
                SmsGranted: true,
                StorageGranted: true,
                SupportedVideoCodecs: ["h264"],
                SupportedAudioCodecs: ["aac"])));

        public Task<Result<IReadOnlyList<PimContactEntry>>> ExportContactsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<PimContactEntry>>.Success([]));

        public Task<Result<IReadOnlyList<PimCallLogEntry>>> ExportCallLogsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<PimCallLogEntry>>.Success([]));

        public Task<Result<IReadOnlyList<PimSmsEntry>>> ExportSmsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<PimSmsEntry>>.Success([]));

        public Task<Result<IReadOnlyList<CompanionBackupRoot>>> GetBackupRootsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<CompanionBackupRoot>>.Success([
                new CompanionBackupRoot("primary", "Shared Internal Storage", "/storage/emulated/0", 10_000_000_000, 64_000_000_000, false),
            ]));

        public async Task<Result<long>> StreamBackupFileAsync(
            string remotePath,
            Stream destination,
            IProgress<long>? bytesProgress = null,
            CancellationToken cancellationToken = default)
        {
            if (ForceTransportFailure)
            {
                return Result<long>.Failure(ErrorCode.ConnectionRefused, "Simulated broken socket.");
            }

            if (!files.TryGetValue(remotePath, out var bytes))
            {
                return Result<long>.Failure(ErrorCode.CommandFailed, "Not readable via companion.");
            }

            StreamedPaths.Add(remotePath);
            await destination.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            return Result<long>.Success(bytes.Length);
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
