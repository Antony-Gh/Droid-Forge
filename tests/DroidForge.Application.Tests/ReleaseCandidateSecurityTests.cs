using System.Buffers.Binary;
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
using DroidForge.Core.Protocols;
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

        // Explicitly verify Windows CRLF multiline headers are also redacted identically on POSIX hosts.
        var (crlfRedacted, _) = LogcatPrivacyRedactor.Redact(adversarialLog.Replace("\r\n", "\n").Replace("\n", "\r\n"), "R5CT1234567");
        Assert.DoesNotContain("SECRET_COOKIE_VAL_42", crlfRedacted);
        Assert.DoesNotContain("sk-prod-1122334455", crlfRedacted);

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

    // ── RC1 QUALIFICATION DEPTH TESTS ───────────────────────────────────────────────────────
    [Fact]
    public async Task BackupService_RejectsCaseCollidingDuplicatePathsAndNeverOverwritesRemoteWithCorruptedLocalFile()
    {
        // A. Case-colliding duplicate paths on Windows must be rejected fail-closed
        var dupDir = Path.Combine(_tempDir, "dup-archive");
        Directory.CreateDirectory(Path.Combine(dupDir, "files"));
        var h = Convert.ToHexStringLower(SHA256.HashData("A"u8));
        var e1 = new BackupFileEntry("sdcard/Documents/Note.txt", "/sdcard/Documents/Note.txt", 1, h);
        var e2 = new BackupFileEntry("sdcard/Documents/note.txt", "/sdcard/Documents/note.txt", 1, h);
        var dupManifest = new BackupManifest
        {
            BackupId = "dup-1",
            DeviceSerial = "DEV-DUP",
            CreatedAt = DateTimeOffset.UtcNow,
            FileCount = 2,
            TotalBytes = 2,
            ManifestSha256 = BackupService.ComputeCanonicalManifestHash([e1, e2]),
            Files = [e1, e2],
        };
        await File.WriteAllTextAsync(Path.Combine(dupDir, "manifest.json"),
            JsonSerializer.Serialize(dupManifest, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));

        var dev = new AndroidDevice { Serial = "DEV-DUP", Engine = DeviceEngine.Adb, Status = DeviceStatus.Online, Mode = DeviceMode.System, ConnectionType = ConnectionType.Usb };
        var spySync = new SpyRestoreSyncClient(new Dictionary<string, byte[]> { ["/sdcard/Documents/important.txt"] = "ORIGINAL-REMOTE-DATA"u8.ToArray() });
        var repo = new MemBackupRepo();
        var svc = new BackupService(spySync, new NoOpMutationClient(), new StaticRegistry(dev), repo, CreateEngine(), TimeProvider.System, NullLogger<BackupService>.Instance);

        var dupImport = await svc.ImportExistingBackupAsync(dupDir);
        Assert.False(dupImport.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, dupImport.Error.Code);

        // B. Local archive file tampered after import -> OverwriteExisting MUST NOT touch remote file (SendCalls == 0)!
        var corruptDir = Path.Combine(_tempDir, "corrupt-overwrite");
        var localFile = Path.Combine(corruptDir, "files", "sdcard", "Documents", "important.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(localFile)!);
        var origBytes = "GOOD-BACKUP-BYTES-123"u8.ToArray();
        await File.WriteAllBytesAsync(localFile, origBytes);
        var entry = new BackupFileEntry("sdcard/Documents/important.txt", "/sdcard/Documents/important.txt", origBytes.Length, Convert.ToHexStringLower(SHA256.HashData(origBytes)));
        var manifest = new BackupManifest
        {
            BackupId = "corrupt-1",
            DeviceSerial = "DEV-DUP",
            CreatedAt = DateTimeOffset.UtcNow,
            FileCount = 1,
            TotalBytes = origBytes.Length,
            ManifestSha256 = BackupService.ComputeCanonicalManifestHash([entry]),
            Files = [entry],
        };
        await File.WriteAllTextAsync(Path.Combine(corruptDir, "manifest.json"),
            JsonSerializer.Serialize(manifest, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));

        Assert.True((await svc.ImportExistingBackupAsync(corruptDir)).IsSuccess);
        // Tamper local file (same length, different content!)
        await File.WriteAllBytesAsync(localFile, "EVIL-BACKUP-BYTES-999"u8.ToArray());

        var restoreRes = await svc.RestoreBackupAsync("DEV-DUP", "corrupt-1", ["sdcard/Documents/important.txt"], BackupRestoreConflictMode.OverwriteExisting);
        Assert.True(restoreRes.IsSuccess);
        Assert.Equal(0, restoreRes.Value.RestoredFiles);
        Assert.Equal(1, restoreRes.Value.FailedFiles);
        Assert.Equal(0, spySync.SendCalls);
        Assert.Equal("ORIGINAL-REMOTE-DATA"u8.ToArray(), spySync.RemoteFiles["/sdcard/Documents/important.txt"]);
    }

    [Fact]
    public async Task Diagnostics_RedactsSplitLineEncodedNestedJsonAndReportMetadata_WithNoExtraBundleFiles()
    {
        var complexLog = """
            06-01 11:00:00.001 D/Auth: Authorization: Bearer
              wrapped_secret_token_line2
            06-01 11:00:00.002 D/Net: url=https://svc%3APass99%40host.local/cb?token%3Dencoded_tok_42&android_id=0123456789abcdef
            06-01 11:00:00.003 D/Json: {\"nested\":{\"access_token\":\"escaped_json_secret\"},\"tokens\":[\"arr_tok_1\",\"arr_tok_2\"]}
            06-01 11:00:00.004 D/Net: ipv6=fe80::1a2b:3c4d:5e6f mac1=AA-BB-CC-DD-EE-FF mac2=aabb.ccdd.eeff gaid=550e8400-e29b-41d4-a716-446655440000
            """;

        var report = new DeviceHealthReport(
            "rep-1",
            "SER987654321",
            "Pixel Test",
            "15",
            DateTimeOffset.UtcNow,
            85,
            HealthCheckStatus.Warning,
            [new DeviceHealthCheckItem("Packages", "Check", HealthCheckStatus.Warning, "email=leak@corp.net", "ip=10.20.30.40")]);

        var rawLog = new LogcatCaptureResult("SER987654321", LogcatBuffer.Crash, 5, PrivacyRedacted: false, 0, DateTimeOffset.UtcNow, complexLog);
        var dev = new AndroidDevice { Serial = "SER987654321", Engine = DeviceEngine.Adb, Status = DeviceStatus.Online, Mode = DeviceMode.System, ConnectionType = ConnectionType.Usb };
        var repairSvc = new RepairCenterService(new DummyAdbClient(), new DummyDiagClient(), new DummyPkgClient(), new StaticRegistry(dev), new MemDiagRepo(), CreateEngine(), TimeProvider.System, NullLogger<RepairCenterService>.Instance);

        var exportDir = await repairSvc.ExportDiagnosticsBundleAsync(report, rawLog, _tempDir);
        Assert.True(exportDir.IsSuccess);

        // Verify ONLY the two expected redacted files exist (no secondary unredacted attachments!)
        var exportedFiles = Directory.GetFiles(exportDir.Value).Select(p => Path.GetFileName(p)!).OrderBy(x => x).ToArray();
        Assert.Equal(["health-report.json", "logcat-crash.txt"], exportedFiles);

        var logText = await File.ReadAllTextAsync(Path.Combine(exportDir.Value, "logcat-crash.txt"));
        Assert.DoesNotContain("wrapped_secret_token_line2", logText);
        Assert.DoesNotContain("Pass99", logText);
        Assert.DoesNotContain("encoded_tok_42", logText);
        Assert.DoesNotContain("0123456789abcdef", logText);
        Assert.DoesNotContain("escaped_json_secret", logText);
        Assert.DoesNotContain("arr_tok_1", logText);
        Assert.DoesNotContain("fe80::1a2b", logText);
        Assert.DoesNotContain("AA-BB-CC-DD-EE-FF", logText);
        Assert.DoesNotContain("aabb.ccdd.eeff", logText);
        Assert.DoesNotContain("550e8400-e29b-41d4-a716-446655440000", logText);

        var reportJson = await File.ReadAllTextAsync(Path.Combine(exportDir.Value, "health-report.json"));
        Assert.DoesNotContain("SER987654321", reportJson);
        Assert.DoesNotContain("leak@corp.net", reportJson);
        Assert.DoesNotContain("10.20.30.40", reportJson);
    }

    [Fact]
    public async Task FirmwareCenter_RejectsAmbiguousBoardSlotShiftAndRecordsPartialFlashOnDisconnect()
    {
        // A. Ambiguous multi-board / wildcard android-info.txt rejected
        var ambiguousZip = CreateZip("ambiguous.zip", ("android-info.txt", "require board=shiba|husky\n"), ("boot.img", "BOOT"));
        var dev = MakeFastbootDevice("FB-AMB", "shiba", BootloaderLockState.Unlocked, slotCount: 2, currentSlot: "a");
        var repo = new MemFirmwareRepo();
        var flasher = new SpyFlashClient();
        var svc = new FirmwareCenterService(repo, new DynamicFastbootClient(() => dev.FastbootInfo!), flasher, new StaticRegistry(dev), CreateEngine(), TimeProvider.System, NullLogger<FirmwareCenterService>.Instance);

        var ambImp = await svc.ImportPackageAsync(new FirmwareImportRequest(ambiguousZip, "Google", "shiba", null, "GLOBAL", "B1"));
        Assert.False(ambImp.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, ambImp.Error.Code);

        // B. Live A/B slot shift (cached 'a', live 'b') aborts before flashing!
        var validZip = CreateZip("valid-shiba.zip", ("android-info.txt", "require board=shiba\n"), ("boot.img", "BOOT"));
        var slotShiftSvc = new FirmwareCenterService(
            repo,
            new DynamicFastbootClient(() => new FastbootDeviceInfo { Product = "shiba", LockState = BootloaderLockState.Unlocked, SlotCount = 2, CurrentSlot = "b", ReportedSerial = "FB-AMB" }),
            flasher,
            new StaticRegistry(dev),
            CreateEngine(),
            TimeProvider.System,
            NullLogger<FirmwareCenterService>.Instance);

        var okImp = await slotShiftSvc.ImportPackageAsync(new FirmwareImportRequest(validZip, "Google", "shiba", null, "GLOBAL", "B2"));
        Assert.True(okImp.IsSuccess);
        var slotAbort = await slotShiftSvc.FlashVerifiedPackageAsync("FB-AMB", okImp.Value.Record.Id, isAdvancedMode: true);
        Assert.False(slotAbort.IsSuccess);
        Assert.Equal(0, flasher.TotalCalls);

        // C. USB disconnect / Fastboot failure mid-flash records explicit INCOMPLETE / PARTIAL FLASH audit state
        var failingFlasher = new FailingFlashClient("USB write failed: device disconnected");
        var disconnectSvc = new FirmwareCenterService(
            repo,
            new DynamicFastbootClient(() => new FastbootDeviceInfo { Product = "shiba", LockState = BootloaderLockState.Unlocked, SlotCount = 2, CurrentSlot = "a", ReportedSerial = "FB-AMB" }),
            failingFlasher,
            new StaticRegistry(dev),
            CreateEngine(),
            TimeProvider.System,
            NullLogger<FirmwareCenterService>.Instance);

        var failedFlash = await disconnectSvc.FlashVerifiedPackageAsync("FB-AMB", okImp.Value.Record.Id, isAdvancedMode: true);
        Assert.False(failedFlash.IsSuccess);
        Assert.Contains(repo.History, h => h.Outcome.Contains("INCOMPLETE / PARTIAL FLASH", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnlockCenter_EnforcesTransportSerialConfirmationTextCancellationAndFailedOperationAudit()
    {
        var dev = MakeFastbootDevice("ULK-CHECK", "shiba", BootloaderLockState.Locked);
        var opRepo = new RecordingOpRepo();
        ConfirmationRequest? capturedConfirm = null;

        // 1. Pre-cancelled token sends ZERO destructive commands
        var cancelClient = new SpyUnlockClient { UnlockAbility = true };
        var cancelEngine = new OperationEngine(opRepo, new CapturingConfirm(r => { capturedConfirm = r; return true; }), new DeviceLockManager(), NullLogger<OperationEngine>.Instance, TimeProvider.System);
        var cancelSvc = new UnlockCenterService(
            new DynamicFastbootClient(() => new FastbootDeviceInfo { Product = "shiba", LockState = BootloaderLockState.Locked, ReportedSerial = "ULK-CHECK" }),
            cancelClient,
            new StaticRegistry(dev),
            cancelEngine);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelledRes = await cancelSvc.ExecuteAuditedUnlockAsync("ULK-CHECK", isAdvancedMode: true, acknowledgedDataErasure: true, cts.Token);
        Assert.False(cancelledRes.IsSuccess);
        Assert.Equal(0, cancelClient.UnlockCalls);

        // 2. Live transport serial mismatch aborts BEFORE calling unlockClient AND captures explicit irreversible data-loss confirmation
        var mismatchClient = new SpyUnlockClient { UnlockAbility = true };
        var mismatchSvc = new UnlockCenterService(
            new DynamicFastbootClient(() => new FastbootDeviceInfo { Product = "shiba", LockState = BootloaderLockState.Locked, ReportedSerial = "OTHER-DEVICE-999" }),
            mismatchClient,
            new StaticRegistry(dev),
            cancelEngine);

        var mismatchRes = await mismatchSvc.ExecuteAuditedUnlockAsync("ULK-CHECK", isAdvancedMode: true, acknowledgedDataErasure: true);
        Assert.False(mismatchRes.IsSuccess);
        Assert.Equal(ErrorCode.VerificationFailed, mismatchRes.Error.Code);
        Assert.Equal(0, mismatchClient.UnlockCalls);
        Assert.NotNull(capturedConfirm);
        Assert.True(capturedConfirm!.DataLossPossible);
        Assert.Equal(RiskLevel.Critical, capturedConfirm.Risk);
        Assert.Contains("NOT A REVERSIBLE", capturedConfirm.Message, StringComparison.OrdinalIgnoreCase);

        // 3. Failed unlock command records Failed operation state (never Completed)
        var failUnlockClient = new FailingUnlockClient();
        var failSvc = new UnlockCenterService(
            new DynamicFastbootClient(() => new FastbootDeviceInfo { Product = "shiba", LockState = BootloaderLockState.Locked, ReportedSerial = "ULK-CHECK" }),
            failUnlockClient,
            new StaticRegistry(dev),
            cancelEngine);

        var failRes = await failSvc.ExecuteAuditedUnlockAsync("ULK-CHECK", isAdvancedMode: true, acknowledgedDataErasure: true);
        Assert.False(failRes.IsSuccess);
        Assert.Contains(opRepo.Saved, o => o.Category == OperationCategory.Unlock && o.State == OperationState.Failed);
        Assert.DoesNotContain(opRepo.Saved, o => o.Category == OperationCategory.Unlock && o.State == OperationState.Completed);
    }

    // ── RISK 6: DFCP/1 Companion Mirroring, Audio Stream Bounds & Redaction ─────────────────
    [Fact]
    public async Task CleanMirror_RejectsUnverifiedCompanionAndMissingFfmpegFailClosed_AndRedactsAdversarialAudioAndSessionErrors()
    {
        const string deviceSerial = "SER987654321";
        const string bearerSecret = "Bearer eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0In0.sig123456";
        const string urlSecret = "https://user:Pass123@host.internal/x";
        const string emailSecret = "leak@corp.net";
        var adversarialSecretText = $"Failure on {deviceSerial} with {bearerSecret}, {urlSecret}, and {emailSecret}";

        var dev = new AndroidDevice
        {
            Serial = deviceSerial,
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
        };

        var ffmpeg = new ToggleFfmpegManager { Available = false };
        var verifier = new ConfigurableCompanionVerifier { NextState = CompanionVerificationState.Verified };
        var spyMirrorClient = new SpyMirrorSessionClient();

        await using var sut = new CleanMirrorService(
            new StaticRegistry(dev),
            verifier,
            new CompanionApkPackageClient(),
            new MirrorSecuritySettingsService(),
            ffmpeg,
            new NoOpMirrorVideoDecoderFactory(),
            spyMirrorClient,
            new NoOpMirrorAudioDecoderFactory(),
            new NoOpMirrorAudioSinkFactory());

        // 1. Missing FFmpeg fails closed before opening any DFCP/1 session
        var noFfmpeg = await sut.StartAsync(deviceSerial);
        Assert.False(noFfmpeg.IsSuccess);
        Assert.Equal(ErrorCode.ToolNotFound, noFfmpeg.Error.Code);
        Assert.Equal(0, spyMirrorClient.OpenCalls);

        // 2. Unverified companion (Mismatch, NotInstalled, Unverifiable) fails closed before opening any DFCP/1 session
        ffmpeg.Available = true;
        foreach (var badState in new[]
        {
            CompanionVerificationState.Mismatch,
            CompanionVerificationState.NotInstalled,
            CompanionVerificationState.Unverifiable,
        })
        {
            verifier.NextState = badState;
            var unverified = await sut.StartAsync(deviceSerial);
            Assert.False(unverified.IsSuccess);
            Assert.Equal(ErrorCode.VerificationFailed, unverified.Error!.Code);
            Assert.Equal(0, spyMirrorClient.OpenCalls);
        }

        // 3. Adversarial unavailable AudioStreamConfig reason is redacted in AudioStatus.Description, and StopAsync masks serial in SessionEnded
        verifier.NextState = CompanionVerificationState.Verified;
        var unavailableConfig = AudioStreamConfig.EncodeConfigPayload(
            new AudioStreamConfig(
                Available: false,
                Codec: AudioCodec.Unknown,
                Framing: string.Empty,
                SampleRateHz: 48_000,
                Channels: 2,
                BitsPerSample: 16,
                Reason: adversarialSecretText)).Value;

        spyMirrorClient.PacketStreamHandler = async (onPacket, ct) =>
        {
            await onPacket(new MirrorMediaPacket(MirrorMediaKind.Video, MirrorMediaFlags.KeyFrame, 0, new byte[] { 0, 0, 0, 1, 0x65 }), ct);
            await onPacket(new MirrorMediaPacket(MirrorMediaKind.Audio, MirrorMediaFlags.ConfigPacket, 0, unavailableConfig), ct);
            try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
            return Result.Success();
        };

        var endedEvents = new List<string>();
        EventHandler<string> captureEnded = (_, msg) => endedEvents.Add(msg);
        sut.SessionEnded += captureEnded;

        var startUnavailable = await sut.StartAsync(deviceSerial);
        Assert.True(startUnavailable.IsSuccess, startUnavailable.IsSuccess ? "" : startUnavailable.Error.Message);

        var deadline = Environment.TickCount64 + 3000;
        while (sut.AudioStatus.State != MirrorAudioState.Unavailable && Environment.TickCount64 < deadline)
        {
            await Task.Delay(15);
        }

        Assert.Equal(MirrorAudioState.Unavailable, sut.AudioStatus.State);
        AssertDoesNotContainSecrets(sut.AudioStatus.Description, deviceSerial);

        await sut.StopAsync();
        var stopMessage = Assert.Single(endedEvents);
        Assert.Contains(SerialMasker.Mask(deviceSerial), stopMessage, StringComparison.Ordinal);
        AssertDoesNotContainSecrets(stopMessage, deviceSerial);

        sut.SessionEnded -= captureEnded;

        // 4. Mid-stream ReadMediaPacketsAsync failure & exception scrub secrets in SessionEnded
        foreach (var throwException in new[] { false, true })
        {
            var sessionEndedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler<string> onEnded = (_, msg) => sessionEndedTcs.TrySetResult(msg);
            sut.SessionEnded += onEnded;
            try
            {
                spyMirrorClient.PacketStreamHandler = (_, _) => throwException
                    ? Task.FromException<Result>(new IOException(adversarialSecretText))
                    : Task.FromResult(Result.Failure(ErrorCode.ConnectionRefused, adversarialSecretText));

                var startRes = await sut.StartAsync(deviceSerial);
                Assert.True(startRes.IsSuccess, startRes.IsSuccess ? "" : startRes.Error.Message);

                var endedReason = await sessionEndedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
                AssertDoesNotContainSecrets(endedReason, deviceSerial);
            }
            finally
            {
                sut.SessionEnded -= onEnded;
            }
        }
    }

    [Fact]
    public void DfcpMirrorAndAudioProtocol_RejectsMalformedNegativePtsAndOversizedFramesFailClosed()
    {
        // 1. MirrorMediaHeader.Decode bounds & malformed header invariants
        var validHeader = MirrorMediaHeader.Encode(new MirrorMediaHeader(MirrorMediaKind.Video, MirrorMediaFlags.KeyFrame, 1_000L, 4)).Value;
        Assert.True(MirrorMediaHeader.Decode(validHeader).IsSuccess);

        var wrongMagic = validHeader.ToArray();
        BinaryPrimitives.WriteUInt16BigEndian(wrongMagic.AsSpan(0, 2), 0x0000);
        AssertMalformed(MirrorMediaHeader.Decode(wrongMagic));

        var unknownKind = validHeader.ToArray();
        unknownKind[2] = 0x09;
        AssertMalformed(MirrorMediaHeader.Decode(unknownKind));

        var invalidFlags = validHeader.ToArray();
        invalidFlags[3] = 0x80;
        AssertMalformed(MirrorMediaHeader.Decode(invalidFlags));

        var negativePts = validHeader.ToArray();
        BinaryPrimitives.WriteInt64BigEndian(negativePts.AsSpan(4, 8), -1L);
        AssertMalformed(MirrorMediaHeader.Decode(negativePts));

        var oversizedMedia = validHeader.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(oversizedMedia.AsSpan(12, 4), (uint)CompanionProtocolConstants.MaxMediaPacketBytes + 1u);
        AssertMalformed(MirrorMediaHeader.Decode(oversizedMedia));

        // 2. AudioStreamConfig.DecodeConfigPayload fail-closed schema validation
        AssertMalformed(AudioStreamConfig.DecodeConfigPayload(ReadOnlySpan<byte>.Empty));
        AssertMalformed(AudioStreamConfig.DecodeConfigPayload("[1,2]"u8));
        AssertMalformed(AudioStreamConfig.DecodeConfigPayload(
            """{"available":true,"codec":"aac","framing":"adts","sampleRate":7999,"channels":2,"bitsPerSample":16}"""u8));
        AssertMalformed(AudioStreamConfig.DecodeConfigPayload(
            """{"available":true,"codec":"aac","framing":"adts","sampleRate":48000,"channels":9,"bitsPerSample":16}"""u8));
        AssertMalformed(AudioStreamConfig.DecodeConfigPayload(
            """{"available":true,"codec":"aac","framing":"adts","sampleRate":48000,"channels":2,"bitsPerSample":12}"""u8));
        AssertMalformed(AudioStreamConfig.DecodeConfigPayload(
            """{"available":true,"codec":"unknown","framing":"adts","sampleRate":48000,"channels":2,"bitsPerSample":16}"""u8));

        // 3. CompanionFrameCodec.TryDecode rejects invalid lengths before allocating buffers
        var zeroFrame = new byte[5];
        BinaryPrimitives.WriteInt32BigEndian(zeroFrame.AsSpan(0, 4), 0);
        zeroFrame[4] = (byte)CompanionFrameType.RpcRequest;
        var zeroRes = CompanionFrameCodec.TryDecode(zeroFrame, out var decodedZero, out var consumedZero);
        AssertMalformed(zeroRes);
        Assert.Null(decodedZero);
        Assert.Equal(0, consumedZero);

        var oversizedControl = new byte[5];
        BinaryPrimitives.WriteInt32BigEndian(oversizedControl.AsSpan(0, 4), CompanionProtocolConstants.MaxControlFrameBytes + 1);
        oversizedControl[4] = (byte)CompanionFrameType.RpcRequest;
        var oversizedControlRes = CompanionFrameCodec.TryDecode(oversizedControl, out var decodedControl, out var consumedControl);
        AssertMalformed(oversizedControlRes);
        Assert.Null(decodedControl);
        Assert.Equal(0, consumedControl);

        var oversizedBinary = new byte[5];
        BinaryPrimitives.WriteInt32BigEndian(oversizedBinary.AsSpan(0, 4), 1 + CompanionProtocolConstants.MaxBinaryChunkBytes + 1);
        oversizedBinary[4] = (byte)CompanionFrameType.BinaryChunk;
        var oversizedBinaryRes = CompanionFrameCodec.TryDecode(oversizedBinary, out var decodedBinary, out var consumedBinary);
        AssertMalformed(oversizedBinaryRes);
        Assert.Null(decodedBinary);
        Assert.Equal(0, consumedBinary);
    }

    private static void AssertMalformed<T>(Result<T> result)
    {
        Assert.False(result.IsSuccess);
        Assert.NotNull(result.Error);
        Assert.Equal(ErrorCode.MalformedOutput, result.Error!.Code);
    }

    private static void AssertDoesNotContainSecrets(string text, string deviceSerial)
    {
        Assert.DoesNotContain(deviceSerial, text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("eyJhbGciOiJIUzI1NiJ9", text, StringComparison.Ordinal);
        Assert.DoesNotContain("sig123456", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Pass123", text, StringComparison.Ordinal);
        Assert.DoesNotContain("leak@corp.net", text, StringComparison.OrdinalIgnoreCase);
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

    private sealed class CapturingConfirm(Func<ConfirmationRequest, bool> handler) : IConfirmationService
    {
        public Task<bool> ConfirmAsync(ConfirmationRequest request, CancellationToken ct = default) => Task.FromResult(handler(request));
    }

    private sealed class RecordingOpRepo : IOperationRepository
    {
        public List<OperationRecord> Saved { get; } = [];
        public Task SaveAsync(OperationRecord operation, CancellationToken ct = default) { Saved.RemoveAll(o => o.Id == operation.Id); Saved.Add(operation); return Task.CompletedTask; }
        public Task<IReadOnlyList<OperationRecord>> GetRecentAsync(int limit, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<OperationRecord>>(Saved);
        public Task<OperationRecord?> GetAsync(Guid id, CancellationToken ct = default) => Task.FromResult(Saved.FirstOrDefault(o => o.Id == id));
        public Task<int> MarkInterruptedAsync(DateTimeOffset now, CancellationToken ct = default) => Task.FromResult(0);
        public Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct = default) => Task.FromResult(0);
        public Task<int> DeleteAllAsync(CancellationToken ct = default) => Task.FromResult(0);
    }

    private sealed class FailingFlashClient(string err) : IFastbootFlashClient
    {
        public Task<Result<string>> FlashPartitionAsync(DeviceSerial serial, string partitionName, string localImagePath, CancellationToken ct = default) => Task.FromResult(Result<string>.Failure(ErrorCode.DeviceOffline, err));
        public Task<Result<string>> FlashUpdateZipAsync(DeviceSerial serial, string localZipPath, CancellationToken ct = default) => Task.FromResult(Result<string>.Failure(ErrorCode.DeviceOffline, err));
    }

    private sealed class FailingUnlockClient : IFastbootUnlockClient
    {
        public Task<Result<bool?>> QueryUnlockAbilityAsync(DeviceSerial serial, CancellationToken ct = default) => Task.FromResult(Result<bool?>.Success(true));
        public Task<Result<string>> ExecuteFlashingUnlockAsync(DeviceSerial serial, CancellationToken ct = default) => Task.FromResult(Result<string>.Failure(ErrorCode.CommandFailed, "FAILED (remote: 'User rejected unlock')"));
    }

    private sealed class SpyRestoreSyncClient(Dictionary<string, byte[]> remoteFiles) : IAdbSyncClient
    {
        public Dictionary<string, byte[]> RemoteFiles => remoteFiles;
        public int SendCalls { get; private set; }
        public Task<Result<AdbSyncCapabilities>> GetCapabilitiesAsync(DeviceSerial serial, CancellationToken ct = default) => Task.FromResult(Result<AdbSyncCapabilities>.Success(new AdbSyncCapabilities(true, true, false, new HashSet<string>())));
        public Task<Result<AdbSyncEntry>> StatAsync(DeviceSerial serial, RemotePath path, bool followSymlinks = false, CancellationToken ct = default) =>
            Task.FromResult(remoteFiles.TryGetValue(path.Value, out var data)
                ? Result<AdbSyncEntry>.Success(new AdbSyncEntry { Name = path.FileName, FullPath = path.Value, Mode = AdbSyncEntry.RegularFileMode | 0x1A4u, Size = data.Length, IsProtocolV2 = true })
                : Result<AdbSyncEntry>.Success(new AdbSyncEntry { Name = path.FileName, FullPath = path.Value, Mode = 0, Errno = 2 }));
        public Task<Result<IReadOnlyList<AdbSyncEntry>>> ListDirectoryAsync(DeviceSerial serial, RemotePath path, CancellationToken ct = default) => Task.FromResult(Result<IReadOnlyList<AdbSyncEntry>>.Success([]));
        public async Task<Result<long>> SendFileAsync(DeviceSerial serial, Stream localSource, long? totalBytes, RemotePath remoteDestination, uint unixMode = 0x81A4, DateTimeOffset? modifiedAt = null, IProgress<TransferProgress>? progress = null, CancellationToken ct = default)
        {
            SendCalls++;
            using var ms = new MemoryStream();
            await localSource.CopyToAsync(ms, ct).ConfigureAwait(false);
            remoteFiles[remoteDestination.Value] = ms.ToArray();
            return Result<long>.Success(remoteFiles[remoteDestination.Value].Length);
        }
        public Task<Result<long>> ReceiveFileAsync(DeviceSerial serial, RemotePath remoteSource, Stream localDestination, long? expectedTotalBytes = null, IProgress<TransferProgress>? progress = null, CancellationToken ct = default) =>
            Task.FromResult(Result<long>.Failure(ErrorCode.CommandFailed, "unused"));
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

    private sealed class ToggleFfmpegManager : IFfmpegToolManager
    {
        public bool Available { get; set; }
        public string InstallDirectory => "/tmp/ffmpeg";
        public FfmpegStatusInfo DetectInstalled() => Available ? new(true, "/usr/bin/ffmpeg", "Test FFmpeg") : new(false, null, "Not installed");
        public Task<Result<FfmpegStatusInfo>> DownloadAndInstallAsync(bool lgplLicenseAccepted, FfmpegReleaseDescriptor release, IProgress<string>? progress = null, CancellationToken ct = default) =>
            Task.FromResult(Result<FfmpegStatusInfo>.Success(new(true, "/usr/bin/ffmpeg", "Installed")));
    }

    private sealed class ConfigurableCompanionVerifier : ICompanionVerificationService
    {
        public CompanionVerificationState NextState { get; set; } = CompanionVerificationState.Verified;
        public Task<Result<CompanionVerificationResult>> InspectCompanionAsync(string serial, CompanionHelperProfile? profile, CancellationToken ct = default) =>
            Task.FromResult(Result<CompanionVerificationResult>.Success(new CompanionVerificationResult(NextState, CompanionVerificationSource.DumpsysSignatures, "Verify", [])));
    }

    private sealed class CompanionApkPackageClient : IAdbPackageClient
    {
        public Task<Result<IReadOnlyList<AndroidPackageSummary>>> ListPackagesAsync(DeviceSerial serial, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AndroidPackageDetails>> GetPackageDetailsAsync(DeviceSerial serial, AndroidPackageName packageName, CancellationToken ct = default) =>
            Task.FromResult(Result<AndroidPackageDetails>.Success(new AndroidPackageDetails { PackageName = packageName, BaseApkPath = "/data/app/com.droidforge.companion/base.apk" }));
        public Task<Result<string>> InstallApkAsync(DeviceSerial serial, string localApkPath, ApkInstallOptions options, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<string>> InstallSplitApksAsync(DeviceSerial serial, IReadOnlyList<string> localApkPaths, ApkInstallOptions options, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result> UninstallPackageAsync(DeviceSerial serial, AndroidPackageName packageName, bool keepData = false, bool forCurrentUserOnly = false, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result> SetPackageEnabledAsync(DeviceSerial serial, AndroidPackageName packageName, bool enabled, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result> ForceStopPackageAsync(DeviceSerial serial, AndroidPackageName packageName, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class MirrorSecuritySettingsService : ISettingsService
    {
        public AppSettings Current { get; } = new()
        {
            CompanionProfile = new CompanionHelperProfile
            {
                DisplayName = "DroidForge Companion",
                PackageName = "com.droidforge.companion",
                ExpectedSignerSha256 = new string('A', 64),
            },
        };
        public event EventHandler<AppSettings>? SettingsChanged { add { } remove { } }
        public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<Result> UpdateAsync(AppSettings updated, CancellationToken ct = default) => Task.FromResult(Result.Success());
    }

    private sealed class NoOpMirrorVideoDecoderFactory : IMirrorVideoDecoderFactory
    {
        public IMirrorVideoDecoder Create() => new NoOpMirrorVideoDecoder();
    }

    private sealed class NoOpMirrorVideoDecoder : IMirrorVideoDecoder
    {
        public Task<Result> StartAsync(string ffmpegExecutablePath, string codec, Func<DecodedVideoFrame, ValueTask> onFrameDecoded, CancellationToken ct = default) =>
            Task.FromResult(Result.Success());
        public Task<Result> FeedEncodedPacketAsync(ReadOnlyMemory<byte> encodedBytes, CancellationToken ct = default) =>
            Task.FromResult(Result.Success());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class NoOpMirrorAudioDecoderFactory : IMirrorAudioDecoderFactory
    {
        public IMirrorAudioDecoder Create() => new NoOpMirrorAudioDecoder();
    }

    private sealed class NoOpMirrorAudioDecoder : IMirrorAudioDecoder
    {
        public Task<Result> StartAsync(string ffmpegExecutablePath, AudioStreamConfig streamConfig, Func<DecodedAudioChunk, ValueTask> onAudioDecoded, CancellationToken ct = default) =>
            Task.FromResult(Result.Success());
        public Task<Result> FeedEncodedPacketAsync(ReadOnlyMemory<byte> encodedBytes, CancellationToken ct = default) =>
            Task.FromResult(Result.Success());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class NoOpMirrorAudioSinkFactory : IMirrorAudioSinkFactory
    {
        public IMirrorAudioSink CreateForCurrentPlatform() => new NoOpMirrorAudioSink();
    }

    private sealed class NoOpMirrorAudioSink : IMirrorAudioSink
    {
        public bool IsAudioOutputActive => false;
        public string MechanismDescription => "No-Op Audio Sink";
        public Task<Result> StartAsync(int sampleRateHz, int channels, int bitsPerSample, CancellationToken ct = default) => Task.FromResult(Result.Success());
        public ValueTask<Result> WritePcmAsync(ReadOnlyMemory<byte> pcmBytes, CancellationToken ct = default) => ValueTask.FromResult(Result.Success());
        public Task StopAsync() => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class SpyMirrorSessionClient : IMirrorSessionClient
    {
        public int OpenCalls { get; private set; }
        public Func<Func<MirrorMediaPacket, CancellationToken, ValueTask>, CancellationToken, Task<Result>>? PacketStreamHandler { get; set; }

        public Task<Result<IMirrorSession>> OpenSessionAsync(DeviceSerial serial, string baseApkPath, CompanionToken token, CleanMirrorStartOptions? options = null, CancellationToken ct = default)
        {
            OpenCalls++;
            return Task.FromResult<Result<IMirrorSession>>(Result<IMirrorSession>.Success(new SpyMirrorSession(serial, PacketStreamHandler)));
        }
    }

    private sealed class SpyMirrorSession(
        DeviceSerial serial,
        Func<Func<MirrorMediaPacket, CancellationToken, ValueTask>, CancellationToken, Task<Result>>? handler) : IMirrorSession
    {
        public DeviceSerial DeviceSerial { get; } = serial;
        public int LocalForwardPort => 55519;
        public Task<Result> SendControlAsync(MirrorControlMessage message, CancellationToken ct = default) => Task.FromResult(Result.Success());
        public Task<Result> ReadMediaPacketsAsync(Func<MirrorMediaPacket, CancellationToken, ValueTask> onPacket, CancellationToken ct = default) =>
            handler is not null ? handler(onPacket, ct) : Task.FromResult(Result.Success());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
