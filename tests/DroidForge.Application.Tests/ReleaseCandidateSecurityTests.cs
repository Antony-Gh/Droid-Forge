using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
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

/// <summary>
/// Adversarial security and fail-closed regression tests for the v1.0.0-rc.1 Release Candidate audit.
/// Covers all five critical/high release risks:
/// 1. Wrong-device firmware flashing (live anti-TOCTOU revalidation)
/// 2. Incorrect partition flashing, ZIP path traversal, and fail-closed A/B / manifest checks
/// 3. Bootloader unlock live anti-TOCTOU revalidation & OTA ZIP traversal protection
/// 4. Backup/restore manifest path traversal & post-restore truncated-transfer detection
/// 5. Adversarial multiline logcat privacy redaction & forced export bundle redaction
/// </summary>
public sealed class ReleaseCandidateSecurityTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "droidforge-rc-sec-" + Guid.NewGuid().ToString("N"));

    public ReleaseCandidateSecurityTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    // ── RISK 1: Live TOCTOU device swap before Fastboot flash ───────────────────────────────
    [Fact]
    public async Task FirmwareFlash_AbortsIfLiveFastbootDeviceSwapsAfterValidation()
    {
        var zipPath = CreateZip("shiba-ok.zip", ("android-info.txt", "require board=shiba\n"), ("boot.img", "BOOT"));
        var repo = new MemFirmwareRepo();
        var flasher = new SpyFlashClient();
        var cachedDevice = MakeFastbootDevice("FB-SWAP", "shiba", BootloaderLockState.Unlocked, slotCount: 2, currentSlot: "a");

        // Live Fastboot reports a DIFFERENT device ('husky') right before flashing!
        var liveSwappedFb = new DynamicFastbootClient(() => new FastbootDeviceInfo
        {
            Product = "husky",
            LockState = BootloaderLockState.Unlocked,
            SlotCount = 2,
            CurrentSlot = "a",
        });

        var svc = new FirmwareCenterService(repo, liveSwappedFb, flasher, new StaticRegistry(cachedDevice), CreateEngine(), TimeProvider.System, NullLogger<FirmwareCenterService>.Instance);
        var imp = await svc.ImportPackageAsync(new FirmwareImportRequest(zipPath, "Google", "shiba", null, "GLOBAL", "AP2A"));
        Assert.True(imp.IsSuccess);

        var flashRes = await svc.FlashVerifiedPackageAsync("FB-SWAP", imp.Value.Record.Id, isAdvancedMode: true);
        Assert.False(flashRes.IsSuccess);
        Assert.Equal(ErrorCode.VerificationFailed, flashRes.Error.Code);
        Assert.Equal(0, flasher.TotalCalls);
        Assert.Contains(repo.History, h => h.Outcome.StartsWith("Aborted:", StringComparison.Ordinal));
    }

    // ── RISK 2: ZIP traversal, disallowed partitions (efs.img), missing board, bad A/B slot ─
    [Fact]
    public async Task FirmwareImport_RejectsZipPathTraversal()
    {
        var maliciousZip = CreateZip("evil-traversal.zip", ("../../Windows/evil.img", "BAD"), ("android-info.txt", "require board=shiba\n"));
        var svc = new FirmwareCenterService(
            new MemFirmwareRepo(),
            new DynamicFastbootClient(() => new FastbootDeviceInfo { Product = "shiba", LockState = BootloaderLockState.Unlocked }),
            new SpyFlashClient(),
            new StaticRegistry(MakeFastbootDevice("FB-1", "shiba", BootloaderLockState.Unlocked)),
            CreateEngine(),
            TimeProvider.System,
            NullLogger<FirmwareCenterService>.Instance);

        var res = await svc.ImportPackageAsync(new FirmwareImportRequest(maliciousZip, "Google", "shiba", null, null, "B1"));
        Assert.False(res.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, res.Error.Code);
    }

    [Fact]
    public async Task FirmwareValidator_FailClosesOnDisallowedPartitionMissingBoardAndInvalidAbSlot()
    {
        var repo = new MemFirmwareRepo();
        var flasher = new SpyFlashClient();
        var badSlotDevice = MakeFastbootDevice("FB-BADSLOT", "shiba", BootloaderLockState.Unlocked, slotCount: 2, currentSlot: "");
        var svc = new FirmwareCenterService(
            repo,
            new DynamicFastbootClient(() => badSlotDevice.FastbootInfo!),
            flasher,
            new StaticRegistry(badSlotDevice),
            CreateEngine(),
            TimeProvider.System,
            NullLogger<FirmwareCenterService>.Instance);

        // ZIP has no android-info.txt AND contains sensitive non-allowlisted efs.img
        var zipPath = CreateZip("dangerous.zip", ("efs.img", "SENSITIVE-IMEI-PARTITION"));
        var imp = await svc.ImportPackageAsync(new FirmwareImportRequest(zipPath, "Google", "shiba", null, "GLOBAL", "B1"));
        Assert.True(imp.IsSuccess);

        var compat = await svc.ValidateCompatibilityAsync("FB-BADSLOT", imp.Value.Record.Id);
        Assert.True(compat.IsSuccess);
        Assert.False(compat.Value.CanFlash);
        Assert.Contains(compat.Value.Checks, c => c.Index == 3 && c.Status == FirmwareCheckStatus.Block);
        Assert.Contains(compat.Value.Checks, c => c.Index == 6 && c.Status == FirmwareCheckStatus.Block);
        Assert.Contains(compat.Value.Checks, c => c.Index == 7 && c.Status == FirmwareCheckStatus.Block);
    }

    // ── RISK 3: Unlock live TOCTOU revalidation & OTA ZIP traversal ─────────────────────────
    [Fact]
    public async Task UnlockCenter_AbortsIfLiveProductChangesBeforeFlashingUnlock()
    {
        var callCount = 0;
        var fbClient = new DynamicFastbootClient(() =>
        {
            callCount++;
            return new FastbootDeviceInfo
            {
                Product = callCount == 1 ? "shiba" : "oriole", // Device swapped right before execute!
                LockState = BootloaderLockState.Locked,
            };
        });
        var unlockClient = new SpyUnlockClient { UnlockAbility = true };
        var dev = MakeFastbootDevice("ULK-SWAP", "shiba", BootloaderLockState.Locked);
        var svc = new UnlockCenterService(fbClient, unlockClient, new StaticRegistry(dev), CreateEngine());

        var res = await svc.ExecuteAuditedUnlockAsync("ULK-SWAP", isAdvancedMode: true, acknowledgedDataErasure: true);
        Assert.False(res.IsSuccess);
        Assert.Equal(ErrorCode.VerificationFailed, res.Error.Code);
        Assert.Equal(0, unlockClient.UnlockCalls);
    }

    [Fact]
    public async Task RecoveryCenter_RejectsOtaZipWithPathTraversal()
    {
        var badOta = CreateZip("evil-ota.zip", ("payload.bin", "DATA"), ("../escape.txt", "BAD"));
        var dev = new AndroidDevice { Serial = "REC-1", Engine = DeviceEngine.Adb, Status = DeviceStatus.Online, Mode = DeviceMode.Sideload, ConnectionType = ConnectionType.Usb };
        var svc = new RecoveryCenterService(new DummyAdbClient(), new SpyRecoveryClient(), new StaticRegistry(dev), CreateEngine(), TimeProvider.System);

        var res = await svc.ValidateOtaPackageAsync(badOta);
        Assert.False(res.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, res.Error.Code);
    }

    // ── RISK 4: Backup manifest path traversal & truncated restore verification ─────────────
    [Fact]
    public async Task BackupService_RejectsCraftedManifestPathTraversalAndDetectsTruncatedRestore()
    {
        // A. Crafted manifest with ../ traversal AND valid manifest root hash
        var evilArchiveDir = Path.Combine(_tempDir, "evil-archive");
        Directory.CreateDirectory(Path.Combine(evilArchiveDir, "files"));
        var entry = new BackupFileEntry("../../Windows/win.ini", "/sdcard/win.ini", 5, Convert.ToHexStringLower(SHA256.HashData("HELLO"u8)));
        var manifest = new BackupManifest
        {
            BackupId = "evil-1",
            DeviceSerial = "DEV-SEC",
            CreatedAt = DateTimeOffset.UtcNow,
            FileCount = 1,
            TotalBytes = 5,
            ManifestSha256 = BackupService.ComputeCanonicalManifestHash([entry]),
            Files = [entry],
        };
        await File.WriteAllTextAsync(Path.Combine(evilArchiveDir, "manifest.json"),
            JsonSerializer.Serialize(manifest, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));

        var adbDev = new AndroidDevice { Serial = "DEV-SEC", Engine = DeviceEngine.Adb, Status = DeviceStatus.Online, Mode = DeviceMode.System, ConnectionType = ConnectionType.Usb };
        var repo = new MemBackupRepo();
        var truncSync = new TruncatingRestoreSyncClient();
        var svc = new BackupService(truncSync, new NoOpMutationClient(), new StaticRegistry(adbDev), repo, CreateEngine(), TimeProvider.System, NullLogger<BackupService>.Instance);

        var importRes = await svc.ImportExistingBackupAsync(evilArchiveDir);
        Assert.False(importRes.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, importRes.Error.Code);

        var verifyRes = await svc.VerifyBackupAsync(evilArchiveDir);
        Assert.True(verifyRes.IsSuccess);
        Assert.False(verifyRes.Value.IsValid);
        Assert.Equal(1, verifyRes.Value.CorruptedFiles);

        // B. Legitimate backup where remote restore is truncated -> post-send StatAsync catches it!
        var goodDir = Path.Combine(_tempDir, "good-archive");
        var goodFile = Path.Combine(goodDir, "files", "sdcard", "Documents", "doc.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(goodFile)!);
        var payload = Encoding.UTF8.GetBytes("1234567890-FULL-PAYLOAD");
        await File.WriteAllBytesAsync(goodFile, payload);
        var goodEntry = new BackupFileEntry("sdcard/Documents/doc.txt", "/sdcard/Documents/doc.txt", payload.Length, Convert.ToHexStringLower(SHA256.HashData(payload)));
        var goodManifest = new BackupManifest
        {
            BackupId = "good-1",
            DeviceSerial = "DEV-SEC",
            CreatedAt = DateTimeOffset.UtcNow,
            FileCount = 1,
            TotalBytes = payload.Length,
            ManifestSha256 = BackupService.ComputeCanonicalManifestHash([goodEntry]),
            Files = [goodEntry],
        };
        await File.WriteAllTextAsync(Path.Combine(goodDir, "manifest.json"),
            JsonSerializer.Serialize(goodManifest, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));

        var impGood = await svc.ImportExistingBackupAsync(goodDir);
        Assert.True(impGood.IsSuccess);

        var restoreRes = await svc.RestoreBackupAsync("DEV-SEC", "good-1", ["sdcard/Documents/doc.txt"], BackupRestoreConflictMode.OverwriteExisting);
        Assert.True(restoreRes.IsSuccess);
        Assert.Equal(0, restoreRes.Value.RestoredFiles);
        Assert.Equal(1, restoreRes.Value.FailedFiles);
        Assert.Contains(restoreRes.Value.Warnings, w => w.Contains("Post-restore size verification failed", StringComparison.Ordinal));
    }

    // ── RISK 5: Adversarial multiline redaction & forced export redaction ───────────────────
    [Fact]
    public async Task Diagnostics_RedactsAdversarialMultilineSecretsAndForcesRedactionOnExport()
    {
        var adversarialLog = """
            06-01 10:00:01.100 D/Http: GET https://admin:SuperPass99@api.example.com/v1/sync?access_token=tok_live_987654&sig=deadbeef
            06-01 10:00:01.101 D/Http: Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.signature12345678
            06-01 10:00:01.102 D/Http: Cookie: JSESSIONID=SECRET_COOKIE_VAL_42
            06-01 10:00:01.103 D/Http: X-Api-Key: sk-prod-1122334455
            06-01 10:00:01.104 D/Json: {"password":"MySecretPassword!","mac":"AA:BB:CC:DD:EE:FF","ipv6":"2001:db8:85a3:0:0:8a2e:370:7334"}
            06-01 10:00:01.105 D/Dev: serial=R5CT1234567 email=sec@droidforge.dev
            """;

        var (redacted, count) = LogcatPrivacyRedactor.Redact(adversarialLog, "R5CT1234567");
        Assert.True(count >= 8);
        Assert.DoesNotContain("SuperPass99", redacted);
        Assert.DoesNotContain("tok_live_987654", redacted);
        Assert.DoesNotContain("deadbeef", redacted);
        Assert.DoesNotContain("SECRET_COOKIE_VAL_42", redacted);
        Assert.DoesNotContain("sk-prod-1122334455", redacted);
        Assert.DoesNotContain("MySecretPassword!", redacted);
        Assert.DoesNotContain("AA:BB:CC:DD:EE:FF", redacted);
        Assert.DoesNotContain("2001:db8:85a3", redacted);
        Assert.DoesNotContain("R5CT1234567", redacted);
        Assert.DoesNotContain("sec@droidforge.dev", redacted);

        // Even if an unredacted LogcatCaptureResult is passed to ExportDiagnosticsBundleAsync, the file on disk MUST be redacted!
        var rawUnredacted = new LogcatCaptureResult("R5CT1234567", LogcatBuffer.Main, 6, PrivacyRedacted: false, RedactedMatches: 0, DateTimeOffset.UtcNow, adversarialLog);
        var repairSvc = new RepairCenterService(
            new DummyAdbClient(), new DummyDiagClient(), new DummyPkgClient(),
            new StaticRegistry(new AndroidDevice { Serial = "R5CT1234567", Engine = DeviceEngine.Adb, Status = DeviceStatus.Online, Mode = DeviceMode.System, ConnectionType = ConnectionType.Usb }),
            new MemDiagRepo(), CreateEngine(), TimeProvider.System, NullLogger<RepairCenterService>.Instance);

        var exportRes = await repairSvc.ExportDiagnosticsBundleAsync(null, rawUnredacted, _tempDir);
        Assert.True(exportRes.IsSuccess);
        var exportedText = await File.ReadAllTextAsync(Path.Combine(exportRes.Value, "logcat-main.txt"));
        Assert.DoesNotContain("SuperPass99", exportedText);
        Assert.DoesNotContain("SECRET_COOKIE_VAL_42", exportedText);
        Assert.DoesNotContain("MySecretPassword!", exportedText);
        Assert.DoesNotContain("R5CT1234567", exportedText);
    }

    // ── Test helpers ────────────────────────────────────────────────────────────────────────
    private string CreateZip(string name, params (string EntryName, string Content)[] entries)
    {
        var path = Path.Combine(_tempDir, name);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (entryName, content) in entries)
        {
            using var s = zip.CreateEntry(entryName).Open();
            s.Write(Encoding.UTF8.GetBytes(content));
        }
        return path;
    }

    private static AndroidDevice MakeFastbootDevice(string serial, string product, BootloaderLockState lockState, int? slotCount = 2, string? currentSlot = "a") => new()
    {
        Serial = serial,
        Engine = DeviceEngine.Fastboot,
        Status = DeviceStatus.Online,
        Mode = DeviceMode.Bootloader,
        ConnectionType = ConnectionType.Usb,
        FastbootInfo = new FastbootDeviceInfo { Product = product, LockState = lockState, SlotCount = slotCount, CurrentSlot = currentSlot },
    };

    private static OperationEngine CreateEngine() =>
        new(new MemOpRepo(), new AlwaysConfirm(), new DeviceLockManager(), NullLogger<OperationEngine>.Instance, TimeProvider.System);

    private sealed class DynamicFastbootClient(Func<FastbootDeviceInfo> factory) : IFastbootClient
    {
        public Task<Result<IReadOnlyList<FastbootDeviceEntry>>> ListDevicesAsync(CancellationToken ct = default) => Task.FromResult(Result<IReadOnlyList<FastbootDeviceEntry>>.Success([]));
        public Task<Result<FastbootDeviceInfo>> GetBootloaderInfoAsync(DeviceSerial serial, CancellationToken ct = default) => Task.FromResult(Result<FastbootDeviceInfo>.Success(factory()));
        public Task<Result> RebootAsync(DeviceSerial serial, RebootMode mode, CancellationToken ct = default) => Task.FromResult(Result.Success());
    }

    private sealed class SpyFlashClient : IFastbootFlashClient
    {
        public int TotalCalls { get; private set; }
        public Task<Result<string>> FlashPartitionAsync(DeviceSerial serial, string partitionName, string localImagePath, CancellationToken ct = default) { TotalCalls++; return Task.FromResult(Result<string>.Success("OK")); }
        public Task<Result<string>> FlashUpdateZipAsync(DeviceSerial serial, string localZipPath, CancellationToken ct = default) { TotalCalls++; return Task.FromResult(Result<string>.Success("OK")); }
    }

    private sealed class SpyUnlockClient : IFastbootUnlockClient
    {
        public bool? UnlockAbility { get; set; }
        public int UnlockCalls { get; private set; }
        public Task<Result<bool?>> QueryUnlockAbilityAsync(DeviceSerial serial, CancellationToken ct = default) => Task.FromResult(Result<bool?>.Success(UnlockAbility));
        public Task<Result<string>> ExecuteFlashingUnlockAsync(DeviceSerial serial, CancellationToken ct = default) { UnlockCalls++; return Task.FromResult(Result<string>.Success("OK")); }
    }

    private sealed class SpyRecoveryClient : IAdbRecoveryClient
    {
        public Task<Result<string>> SideloadPackageAsync(DeviceSerial serial, string localZipPath, CancellationToken ct = default) => Task.FromResult(Result<string>.Success("OK"));
        public Task<Result<string>> ReadRecoveryLogAsync(DeviceSerial serial, CancellationToken ct = default) => Task.FromResult(Result<string>.Success("log"));
    }

    private sealed class TruncatingRestoreSyncClient : IAdbSyncClient
    {
        private long _written;
        public Task<Result<AdbSyncCapabilities>> GetCapabilitiesAsync(DeviceSerial serial, CancellationToken ct = default) => Task.FromResult(Result<AdbSyncCapabilities>.Success(new AdbSyncCapabilities(true, true, false, new HashSet<string>())));
        public Task<Result<AdbSyncEntry>> StatAsync(DeviceSerial serial, RemotePath path, bool followSymlinks = false, CancellationToken ct = default) =>
            Task.FromResult(Result<AdbSyncEntry>.Success(new AdbSyncEntry { Name = path.FileName, FullPath = path.Value, Mode = AdbSyncEntry.RegularFileMode | 0x1A4u, Size = _written, IsProtocolV2 = true }));
        public Task<Result<IReadOnlyList<AdbSyncEntry>>> ListDirectoryAsync(DeviceSerial serial, RemotePath path, CancellationToken ct = default) => Task.FromResult(Result<IReadOnlyList<AdbSyncEntry>>.Success([]));
        public Task<Result<long>> SendFileAsync(DeviceSerial serial, Stream localSource, long? totalBytes, RemotePath remoteDestination, uint unixMode = 0x81A4, DateTimeOffset? modifiedAt = null, IProgress<TransferProgress>? progress = null, CancellationToken ct = default)
        {
            _written = 5; // Simulate truncated write on device!
            return Task.FromResult(Result<long>.Success(5));
        }
        public Task<Result<long>> ReceiveFileAsync(DeviceSerial serial, RemotePath remoteSource, Stream localDestination, long? expectedTotalBytes = null, IProgress<TransferProgress>? progress = null, CancellationToken ct = default) =>
            Task.FromResult(Result<long>.Failure(ErrorCode.CommandFailed, "unused"));
    }

    private sealed class NoOpMutationClient : IAdbFileMutationClient
    {
        public Task<Result<IReadOnlyList<StorageMountInfo>>> GetMountsAsync(DeviceSerial serial, CancellationToken ct = default) => Task.FromResult(Result<IReadOnlyList<StorageMountInfo>>.Success([]));
        public Task<Result> CreateDirectoryAsync(DeviceSerial serial, RemotePath path, CancellationToken ct = default) => Task.FromResult(Result.Success());
        public Task<Result> RenameAsync(DeviceSerial serial, RemotePath sourcePath, RemotePath destinationPath, CancellationToken ct = default) => Task.FromResult(Result.Success());
        public Task<Result> DeleteFileAsync(DeviceSerial serial, RemotePath path, CancellationToken ct = default) => Task.FromResult(Result.Success());
        public Task<Result> DeleteDirectoryAsync(DeviceSerial serial, RemotePath path, CancellationToken ct = default) => Task.FromResult(Result.Success());
    }

    private sealed class MemFirmwareRepo : IFirmwareRepository
    {
        private readonly Dictionary<string, FirmwarePackageRecord> _pkgs = new(StringComparer.Ordinal);
        public List<FirmwareHistoryEntry> History { get; } = [];
        public Task<IReadOnlyList<FirmwarePackageRecord>> GetAllPackagesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<FirmwarePackageRecord>>(_pkgs.Values.ToList());
        public Task<FirmwarePackageRecord?> GetPackageByIdAsync(string packageId, CancellationToken ct = default) => Task.FromResult(_pkgs.TryGetValue(packageId, out var p) ? p : null);
        public Task UpsertPackageAsync(FirmwarePackageRecord package, CancellationToken ct = default) { _pkgs[package.Id] = package; return Task.CompletedTask; }
        public Task DeletePackageAsync(string packageId, CancellationToken ct = default) { _pkgs.Remove(packageId); return Task.CompletedTask; }
        public Task<IReadOnlyList<FirmwareHistoryEntry>> GetHistoryAsync(string? packageId = null, int limit = 100, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<FirmwareHistoryEntry>>(History);
        public Task RecordHistoryAsync(FirmwareHistoryEntry entry, CancellationToken ct = default) { History.Add(entry); return Task.CompletedTask; }
    }

    private sealed class MemBackupRepo : IBackupRepository
    {
        private readonly Dictionary<string, (BackupRecord R, IReadOnlyList<BackupFileEntry> F)> _store = new(StringComparer.Ordinal);
        public Task<IReadOnlyList<BackupRecord>> GetAllAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<BackupRecord>>(_store.Values.Select(x => x.R).ToList());
        public Task<BackupRecord?> GetByIdAsync(string backupId, CancellationToken ct = default) => Task.FromResult(_store.TryGetValue(backupId, out var v) ? v.R : null);
        public Task<IReadOnlyList<BackupFileEntry>> GetFilesAsync(string backupId, CancellationToken ct = default) => Task.FromResult(_store.TryGetValue(backupId, out var v) ? v.F : []);
        public Task UpsertAsync(BackupRecord record, IReadOnlyList<BackupFileEntry> files, CancellationToken ct = default) { _store[record.Id] = (record, files); return Task.CompletedTask; }
        public Task DeleteAsync(string backupId, CancellationToken ct = default) { _store.Remove(backupId); return Task.CompletedTask; }
    }

    private sealed class MemDiagRepo : IDiagnosticReportRepository
    {
        public Task<IReadOnlyList<DeviceHealthReport>> GetRecentAsync(int limit = 50, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DeviceHealthReport>>([]);
        public Task SaveAsync(DeviceHealthReport report, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteAsync(string reportId, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class DummyDiagClient : IAdbDiagnosticsClient
    {
        public Task<Result<string>> CaptureLogcatAsync(DeviceSerial serial, LogcatBuffer buffer, int maxLines = 400, CancellationToken ct = default) => Task.FromResult(Result<string>.Success(string.Empty));
        public Task<Result<string>> TrimAppCachesAsync(DeviceSerial serial, string targetSizeToken = "256M", CancellationToken ct = default) => Task.FromResult(Result<string>.Success("OK"));
    }

    private sealed class DummyPkgClient : IAdbPackageClient
    {
        public Task<Result<IReadOnlyList<AndroidPackageSummary>>> ListPackagesAsync(DeviceSerial serial, CancellationToken ct = default) => Task.FromResult(Result<IReadOnlyList<AndroidPackageSummary>>.Success([]));
        public Task<Result<AndroidPackageDetails>> GetPackageDetailsAsync(DeviceSerial serial, AndroidPackageName packageName, CancellationToken ct = default) => Task.FromResult(Result<AndroidPackageDetails>.Failure(ErrorCode.CommandFailed, "unused"));
        public Task<Result<string>> InstallApkAsync(DeviceSerial serial, string localApkPath, ApkInstallOptions options, CancellationToken ct = default) => Task.FromResult(Result<string>.Success("ok"));
        public Task<Result<string>> InstallSplitApksAsync(DeviceSerial serial, IReadOnlyList<string> localApkPaths, ApkInstallOptions options, CancellationToken ct = default) => Task.FromResult(Result<string>.Success("ok"));
        public Task<Result> UninstallPackageAsync(DeviceSerial serial, AndroidPackageName packageName, bool keepData, bool forCurrentUserOnly, CancellationToken ct = default) => Task.FromResult(Result.Success());
        public Task<Result> SetPackageEnabledAsync(DeviceSerial serial, AndroidPackageName packageName, bool enabled, CancellationToken ct = default) => Task.FromResult(Result.Success());
        public Task<Result> ForceStopPackageAsync(DeviceSerial serial, AndroidPackageName packageName, CancellationToken ct = default) => Task.FromResult(Result.Success());
        public Task<Result<string>> LaunchPackageAsync(DeviceSerial serial, AndroidPackageName packageName, CancellationToken ct = default) => Task.FromResult(Result<string>.Success("ok"));
    }

    private sealed class DummyAdbClient : IAdbClient
    {
        public Task<Result<IReadOnlyList<DeviceListEntry>>> ListDevicesAsync(CancellationToken ct = default) => Task.FromResult(Result<IReadOnlyList<DeviceListEntry>>.Success([]));
        public Task<Result<IReadOnlyList<DeviceProperty>>> GetPropertiesAsync(DeviceSerial serial, CancellationToken ct = default) => Task.FromResult(Result<IReadOnlyList<DeviceProperty>>.Success([]));
        public Task<Result<BatteryInfo>> GetBatteryAsync(DeviceSerial serial, CancellationToken ct = default) => Task.FromResult(Result<BatteryInfo>.Failure(ErrorCode.CommandFailed, "unused"));
        public Task<Result<StorageInfo>> GetStorageAsync(DeviceSerial serial, CancellationToken ct = default) => Task.FromResult(Result<StorageInfo>.Failure(ErrorCode.CommandFailed, "unused"));
        public Task<Result<StorageInfo>> GetSharedStorageAsync(DeviceSerial serial, CancellationToken ct = default) => Task.FromResult(Result<StorageInfo>.Failure(ErrorCode.CommandFailed, "unused"));
        public Task<Result<string?>> GetUserDeviceNameAsync(DeviceSerial serial, CancellationToken ct = default) => Task.FromResult(Result<string?>.Success(null));
        public Task<Result<string?>> GetKernelVersionAsync(DeviceSerial serial, CancellationToken ct = default) => Task.FromResult(Result<string?>.Success(null));
        public Task<Result<TimeSpan>> GetUptimeAsync(DeviceSerial serial, CancellationToken ct = default) => Task.FromResult(Result<TimeSpan>.Success(TimeSpan.Zero));
        public Task<Result> RebootAsync(DeviceSerial serial, RebootMode mode, CancellationToken ct = default) => Task.FromResult(Result.Success());
        public Task<Result<string>> CheckMdnsAsync(CancellationToken ct = default) => Task.FromResult(Result<string>.Success("ok"));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> ListMdnsServicesAsync(CancellationToken ct = default) => Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
        public Task<Result<string>> PairWirelessAsync(NetworkEndpoint endpoint, PairingCode code, CancellationToken ct = default) => Task.FromResult(Result<string>.Success("ok"));
        public Task<Result<string>> ConnectWirelessAsync(NetworkEndpoint endpoint, CancellationToken ct = default) => Task.FromResult(Result<string>.Success("ok"));
        public Task<Result<string>> DisconnectWirelessAsync(NetworkEndpoint endpoint, CancellationToken ct = default) => Task.FromResult(Result<string>.Success("ok"));
        public Task<Result> StartServerAsync(CancellationToken ct = default) => Task.FromResult(Result.Success());
        public Task<Result> KillServerAsync(CancellationToken ct = default) => Task.FromResult(Result.Success());
    }

    private sealed class MemOpRepo : IOperationRepository
    {
        public Task SaveAsync(OperationRecord operation, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<OperationRecord>> GetRecentAsync(int limit, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<OperationRecord>>([]);
        public Task<OperationRecord?> GetAsync(Guid id, CancellationToken ct = default) => Task.FromResult<OperationRecord?>(null);
        public Task<int> MarkInterruptedAsync(DateTimeOffset now, CancellationToken ct = default) => Task.FromResult(0);
        public Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct = default) => Task.FromResult(0);
        public Task<int> DeleteAllAsync(CancellationToken ct = default) => Task.FromResult(0);
    }

    private sealed class AlwaysConfirm : IConfirmationService
    {
        public Task<bool> ConfirmAsync(ConfirmationRequest request, CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class StaticRegistry(AndroidDevice device) : IDeviceRegistry
    {
        public IReadOnlyList<AndroidDevice> Devices => [device];
        public AndroidDevice? SelectedDevice => device;
        public ConnectionState ConnectionState { get; } = new() { AdbTool = ToolInfo.NotChecked(ToolKind.Adb), FastbootTool = ToolInfo.NotChecked(ToolKind.Fastboot) };
        public IReadOnlyList<DeviceSession> Sessions => [];
        public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices => [];
        public event EventHandler? StateChanged { add { } remove { } }
        public void SelectDevice(string? serial) { }
        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken ct = default) => Task.FromResult(Result<IReadOnlyList<AndroidDevice>>.Success(Devices));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken ct = default) => Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
    }
}
