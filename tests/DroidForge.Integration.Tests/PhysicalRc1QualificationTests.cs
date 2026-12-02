using System.Security.Cryptography;
using System.Text;
using DroidForge.Application;
using DroidForge.Application.Operations;
using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.ValueObjects;
using DroidForge.Infrastructure;
using DroidForge.Infrastructure.Database;
using DroidForge.Platform;
using DroidForge.Platform.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Xunit.Abstractions;

namespace DroidForge.Integration.Tests;

/// <summary>
/// Opt-in, strictly non-destructive Track A physical device qualification suite for DroidForge 1.0.0-rc.1.
/// Runs ONLY when <c>DROIDFORGE_PHYSICAL_RC1=1</c> is set in the environment so offline CI remains deterministic.
/// Never touches personal device files, never flashes firmware, never unlocks bootloaders, and never reboots the device.
/// </summary>
public sealed class PhysicalRc1QualificationTests(ITestOutputHelper output)
{
    private static bool IsEnabled =>
        string.Equals(Environment.GetEnvironmentVariable("DROIDFORGE_PHYSICAL_RC1"), "1", StringComparison.Ordinal);

    [Fact]
    public async Task Physical_TrackA_BackupRestoreDiagnosticsAndReadOnlySafetyGates()
    {
        if (!IsEnabled)
        {
            return;
        }

        var tempDataRoot = Path.Combine(Path.GetTempPath(), "droidforge-phys-rc1-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDataRoot);

        try
        {
            await using var sp = BuildRealServices(tempDataRoot);
            await sp.GetRequiredService<DatabaseMigrator>().MigrateAsync();
            await sp.GetRequiredService<IOperationEngine>().InitializeAsync();
            await sp.GetRequiredService<IToolRegistry>().DetectAsync();

            var registry = sp.GetRequiredService<IDeviceRegistry>();
            await registry.RefreshAsync();

            var device = registry.Devices.FirstOrDefault(d =>
                d.Engine == DeviceEngine.Adb
                && d.Status == DeviceStatus.Online
                && d.Mode == DeviceMode.System);

            Assert.NotNull(device);
            var serial = device!.Serial;
            var serialVo = DeviceSerial.Create(serial);
            output.WriteLine($"Target physical device: {device.DisplayName} | Serial={serial} | Model={device.Info?.Model ?? device.ListingModel} | Android={device.Info?.AndroidVersion ?? "Unknown"}");

            // ── 1. TRACK A — BACKUP & RESTORE (DISPOSABLE SANDBOX FOLDER ONLY) ────────────────────
            var sync = sp.GetRequiredService<IAdbSyncClient>();
            var mut = sp.GetRequiredService<IAdbFileMutationClient>();
            var backupSvc = sp.GetRequiredService<IBackupService>();

            var remoteRootStr = $"/sdcard/Download/.droidforge-rc1-qual-{Guid.NewGuid():N}";
            var remoteRoot = RemotePath.Create(remoteRootStr);
            Assert.True((await mut.CreateDirectoryAsync(serialVo, remoteRoot)).IsSuccess);

            var binPayload = new byte[256 * 1024];
            Random.Shared.NextBytes(binPayload);

            var testFiles = new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["hello.txt"] = Encoding.UTF8.GetBytes("DroidForge RC1 physical qualification ASCII payload."),
                ["empty.txt"] = [],
                ["تقرير-テスト.txt"] = Encoding.UTF8.GetBytes("Unicode filename & UTF-8 payload: مرحبا こんにちは"),
                ["binary-256k.bin"] = binPayload,
            };

            var createdRemotePaths = new List<RemotePath>();
            try
            {
                foreach (var (name, bytes) in testFiles)
                {
                    var rp = RemotePath.Create($"{remoteRootStr}/{name}");
                    await using var ms = new MemoryStream(bytes);
                    var push = await sync.SendFileAsync(serialVo, ms, bytes.Length, rp);
                    Assert.True(push.IsSuccess, $"Push failed for {name}: {(push.IsSuccess ? "" : push.Error.Message)}");
                    createdRemotePaths.Add(rp);
                }

                // 1a. Create verified backup
                var backupDest = Path.Combine(tempDataRoot, "backups");
                var createRes = await backupSvc.CreateBackupAsync(serial, backupDest, [remoteRootStr]);
                Assert.True(createRes.IsSuccess, createRes.IsSuccess ? "" : createRes.Error.Message);
                Assert.Equal(4, createRes.Value.FileCount);
                output.WriteLine($"Backup created: {createRes.Value.FileCount} files, {createRes.Value.TotalBytes} bytes, SHA256={createRes.Value.ManifestSha256[..16]}...");

                // 1b. Independent manifest & file SHA-256 verification
                var verifyRes = await backupSvc.VerifyBackupAsync(createRes.Value.Id);
                Assert.True(verifyRes.IsSuccess);
                Assert.True(verifyRes.Value.IsValid, string.Join("; ", verifyRes.Value.Issues));
                Assert.Equal(4, verifyRes.Value.CheckedFileCount);
                Assert.Equal(0, verifyRes.Value.MissingFiles);
                Assert.Equal(0, verifyRes.Value.CorruptedFiles);

                // 1c. Delete 1 disposable file + mutate sentinel file on device -> PreviewRestore
                var deletedRp = RemotePath.Create($"{remoteRootStr}/binary-256k.bin");
                Assert.True((await mut.DeleteFileAsync(serialVo, deletedRp)).IsSuccess);

                var sentinelRp = RemotePath.Create($"{remoteRootStr}/hello.txt");
                var sentinelModified = Encoding.UTF8.GetBytes("SENTINEL-DO-NOT-CLOBBER-ON-SKIP");
                await using (var sm = new MemoryStream(sentinelModified))
                {
                    Assert.True((await sync.SendFileAsync(serialVo, sm, sentinelModified.Length, sentinelRp)).IsSuccess);
                }

                var preview = await backupSvc.PreviewRestoreAsync(serial, createRes.Value.Id);
                Assert.True(preview.IsSuccess);
                Assert.Equal(3, preview.Value.ExistingCount);
                Assert.Equal(1, preview.Value.NewCount);

                // 1d. Restore with SkipExisting -> restores missing binary-256k.bin (+ remote SHA-256 readback!), skips sentinel
                var allRel = preview.Value.Items.Select(i => i.RelativePath).ToList();
                var restoreSkip = await backupSvc.RestoreBackupAsync(serial, createRes.Value.Id, allRel, BackupRestoreConflictMode.SkipExisting);
                Assert.True(restoreSkip.IsSuccess, restoreSkip.IsSuccess ? "" : restoreSkip.Error.Message);
                Assert.Equal(1, restoreSkip.Value.RestoredFiles);
                Assert.Equal(3, restoreSkip.Value.SkippedFiles);
                Assert.Equal(0, restoreSkip.Value.FailedFiles);

                // Verify sentinel survived SkipExisting untouched
                using (var readSentinel = new MemoryStream())
                {
                    Assert.True((await sync.ReceiveFileAsync(serialVo, sentinelRp, readSentinel)).IsSuccess);
                    Assert.Equal(sentinelModified, readSentinel.ToArray());
                }

                // 1e. Restore sentinel with OverwriteExisting -> restores original bytes + verifies SHA-256 readback
                var sentinelRel = preview.Value.Items.First(i => i.RemoteDestinationPath.EndsWith("/hello.txt", StringComparison.Ordinal)).RelativePath;
                var restoreOverwrite = await backupSvc.RestoreBackupAsync(serial, createRes.Value.Id, [sentinelRel], BackupRestoreConflictMode.OverwriteExisting);
                Assert.True(restoreOverwrite.IsSuccess);
                Assert.Equal(1, restoreOverwrite.Value.RestoredFiles);
                Assert.Equal(0, restoreOverwrite.Value.FailedFiles);

                using (var readRestored = new MemoryStream())
                {
                    Assert.True((await sync.ReceiveFileAsync(serialVo, sentinelRp, readRestored)).IsSuccess);
                    Assert.Equal(testFiles["hello.txt"], readRestored.ToArray());
                }

                // 1f. Restricted path blocked & cancellation handled cleanly
                var blockedRes = await backupSvc.CreateBackupAsync(serial, backupDest, ["/data/data"]);
                Assert.False(blockedRes.IsSuccess);
                Assert.Equal(ErrorCode.ValidationFailed, blockedRes.Error.Code);

                using var cancelCts = new CancellationTokenSource();
                cancelCts.Cancel();
                var cancelledBackup = await backupSvc.CreateBackupAsync(serial, backupDest, [remoteRootStr], cancellationToken: cancelCts.Token);
                Assert.False(cancelledBackup.IsSuccess);
                output.WriteLine("Track A Gate 1 (Physical Backup/Verify/Restore/Skip/Overwrite/Restriction/Cancel): PASS");
            }
            finally
            {
                // Manifest-only cleanup of disposable remote test files & directory
                foreach (var rp in createdRemotePaths)
                {
                    await mut.DeleteFileAsync(serialVo, rp);
                }

                await mut.DeleteDirectoryAsync(serialVo, remoteRoot);
                var afterCleanup = await sync.StatAsync(serialVo, remoteRoot, followSymlinks: true);
                Assert.True(afterCleanup.IsSuccess && !afterCleanup.Value.Exists, "Disposable remote folder was not cleaned up!");
                output.WriteLine($"Manifest-only remote cleanup verified ({remoteRootStr} removed).");
            }

            // ── 2. TRACK A — DIAGNOSTICS, REAL LOGCAT & EXPORT PRIVACY AUDIT ─────────────────────
            var repairSvc = sp.GetRequiredService<IRepairCenterService>();
            var healthRes = await repairSvc.RunHealthReportAsync(serial);
            Assert.True(healthRes.IsSuccess, healthRes.IsSuccess ? "" : healthRes.Error.Message);
            Assert.InRange(healthRes.Value.HealthScore, 0, 100);
            Assert.True(healthRes.Value.Checks.Count >= 5);
            output.WriteLine($"Real health report: Score={healthRes.Value.HealthScore}/100 ({healthRes.Value.OverallStatus}), Checks={healthRes.Value.Checks.Count}");

            var crashLog = await repairSvc.CaptureLogcatAsync(serial, LogcatBuffer.Crash, 150, applyPrivacyRedaction: true);
            Assert.True(crashLog.IsSuccess, crashLog.IsSuccess ? "" : crashLog.Error.Message);
            Assert.DoesNotContain(serial, crashLog.Value.Content, StringComparison.OrdinalIgnoreCase);

            var mainRawLog = await repairSvc.CaptureLogcatAsync(serial, LogcatBuffer.Main, 200, applyPrivacyRedaction: false);
            Assert.True(mainRawLog.IsSuccess, mainRawLog.IsSuccess ? "" : mainRawLog.Error.Message);

            var exportRoot = Path.Combine(tempDataRoot, "diag-export");
            var exported = await repairSvc.ExportDiagnosticsBundleAsync(healthRes.Value, mainRawLog.Value, exportRoot);
            Assert.True(exported.IsSuccess);

            var bundleFiles = Directory.GetFiles(exported.Value).Select(p => Path.GetFileName(p)!).OrderBy(x => x).ToArray();
            Assert.Equal(["health-report.json", "logcat-main.txt"], bundleFiles);

            var exportedReport = await File.ReadAllTextAsync(Path.Combine(exported.Value, "health-report.json"));
            var exportedLogcat = await File.ReadAllTextAsync(Path.Combine(exported.Value, "logcat-main.txt"));
            Assert.DoesNotContain(serial, exportedReport, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(serial, exportedLogcat, StringComparison.OrdinalIgnoreCase);
            output.WriteLine($"Track A Gate 2 (Real Health Report, Crash/Main Logcat & Export Privacy Audit): PASS (Main lines={mainRawLog.Value.LineCount})");

            // ── 3. TRACK A — READ-ONLY RECOVERY, FIRMWARE & UNLOCK SAFETY GATES ──────────────────
            var unlockSvc = sp.GetRequiredService<IUnlockCenterService>();
            var unlockStatus = await unlockSvc.InspectBootloaderStatusAsync(serial);
            Assert.True(unlockStatus.IsSuccess);
            Assert.False(unlockStatus.Value.IsInBootloaderMode);
            var unlockBlocked = await unlockSvc.ExecuteAuditedUnlockAsync(serial, isAdvancedMode: true, acknowledgedDataErasure: true);
            Assert.False(unlockBlocked.IsSuccess);

            var recoverySvc = sp.GetRequiredService<IRecoveryCenterService>();
            var dummyOta = Path.Combine(tempDataRoot, "dummy.zip");
            await File.WriteAllBytesAsync(dummyOta, [0x50, 0x4B, 0x05, 0x06, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
            var sideloadBlocked = await recoverySvc.SideloadOtaPackageAsync(serial, dummyOta);
            Assert.False(sideloadBlocked.IsSuccess);
            Assert.Equal(ErrorCode.ValidationFailed, sideloadBlocked.Error.Code);
            output.WriteLine("Track A Gate 4 (Read-Only Recovery/Unlock System-Mode Safety Gates): PASS");
        }
        finally
        {
            try { if (Directory.Exists(tempDataRoot)) Directory.Delete(tempDataRoot, recursive: true); } catch { }
        }
    }

    private static ServiceProvider BuildRealServices(string tempDataRoot)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddDroidForgeApplication();
        services.AddDroidForgeInfrastructure(new TempPathPlatformService(tempDataRoot));
        services.AddSingleton<IConfirmationService>(new AutoApproveConfirmation());
        return services.BuildServiceProvider();
    }

    private sealed class AutoApproveConfirmation : IConfirmationService
    {
        public Task<bool> ConfirmAsync(ConfirmationRequest request, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private sealed class TempPathPlatformService(string root) : IPlatformService
    {
        private readonly IPlatformService _inner = PlatformServiceFactory.CreateForCurrentPlatform();
        public OperatingSystemKind OperatingSystem => _inner.OperatingSystem;
        public string OperatingSystemDescription => _inner.OperatingSystemDescription;
        public string ApplicationDataDirectory => root;
        public string LogDirectory => Path.Combine(root, "logs");
        public string DatabasePath => Path.Combine(root, "droidforge.db");
        public string SettingsPath => Path.Combine(root, "settings.json");
        public string GetExecutableFileName(string baseName) => _inner.GetExecutableFileName(baseName);
        public IReadOnlyList<ToolSearchLocation> GetToolSearchLocations(ToolKind kind) => _inner.GetToolSearchLocations(kind);
        public IReadOnlyList<string> GetConnectionTroubleshootingHints() => _inner.GetConnectionTroubleshootingHints();
        public IReadOnlyList<string> GetKnownLimitations() => _inner.GetKnownLimitations();
    }
}
