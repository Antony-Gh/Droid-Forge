using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using DroidForge.Application.Operations;
using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DroidForge.Application.Tests;

public sealed class AppManagerServiceTests : IDisposable
{
    private readonly string _tempDir;

    public AppManagerServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "droidforge-appmgr-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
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
    public async Task InstallApksAsync_RoutesSingleAndSplitBundles_AndRejectsInvalidFiles()
    {
        var (service, pkgClient, _, confirm) = BuildHarness(confirmOutcome: true);
        var baseApk = Path.Combine(_tempDir, "base.apk");
        var splitApk = Path.Combine(_tempDir, "split_arm64.apk");
        await File.WriteAllBytesAsync(baseApk, "PK-FAKE-BASE"u8.ToArray());
        await File.WriteAllBytesAsync(splitApk, "PK-FAKE-SPLIT"u8.ToArray());

        // Single APK -> InstallApkAsync
        var (_, singleRes) = await service.InstallApksAsync("DEV001", [baseApk]);
        Assert.True(singleRes.IsSuccess);
        Assert.Single(pkgClient.SingleInstalls);
        Assert.Empty(pkgClient.SplitInstalls);

        // Multiple APKs -> InstallSplitApksAsync
        var (_, splitRes) = await service.InstallApksAsync("DEV001", [baseApk, splitApk]);
        Assert.True(splitRes.IsSuccess);
        Assert.Single(pkgClient.SplitInstalls);
        Assert.Equal(2, pkgClient.SplitInstalls[0].Count);

        // Non-.apk file rejected before confirmation
        var callsBeforeBad = confirm.CallCount;
        var notApk = Path.Combine(_tempDir, "readme.txt");
        await File.WriteAllTextAsync(notApk, "hello");
        var (_, badExt) = await service.InstallApksAsync("DEV001", [notApk]);
        Assert.False(badExt.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, badExt.Error.Code);
        Assert.Equal(callsBeforeBad, confirm.CallCount);
    }

    [Fact]
    public async Task InstallApksAsync_BypassLowTargetSdkBlock_RequiresConfirmationChecksSdkAndWarnsOnInspection()
    {
        var legacyApk = Path.Combine(_tempDir, "legacy22.apk");
        CreateMinimalApkArchive(legacyApk, "com.example.legacy", "1.0.0", 1, 21, 22, [], isTestOnly: false);

        var inspector = new LocalApkInspector();
        var inspect = await inspector.InspectAsync([legacyApk], "arm64-v8a");
        Assert.True(inspect.IsSuccess);
        Assert.Contains(inspect.Value.Warnings, w => w.Contains("--bypass-low-target-sdk-block", StringComparison.Ordinal));

        var opts = new ApkInstallOptions { ReplaceExisting = true, BypassLowTargetSdkBlock = true };

        // 1. Declining confirmation cancels install safely
        var (declinedService, declinedClient, _, declinedConfirm) = BuildHarness(confirmOutcome: false, sdkLevel: 34);
        var (_, declined) = await declinedService.InstallApksAsync("DEV001", [legacyApk], opts);
        Assert.False(declined.IsSuccess);
        Assert.Equal(ErrorCode.ConfirmationDeclined, declined.Error.Code);
        Assert.Equal(1, declinedConfirm.CallCount);
        Assert.Equal(RiskLevel.High, declinedConfirm.LastRequest?.Risk);
        Assert.Empty(declinedClient.SingleInstalls);

        // 2. Android 13 (SDK 33) or older rejects the Android 14+ flag clearly
        var (oldSdkService, oldSdkClient, _, _) = BuildHarness(confirmOutcome: true, sdkLevel: 33);
        var (_, oldSdkRes) = await oldSdkService.InstallApksAsync("DEV001", [legacyApk], opts);
        Assert.False(oldSdkRes.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, oldSdkRes.Error.Code);
        Assert.Empty(oldSdkClient.SingleInstalls);

        // 3. Android 14+ (SDK 34) and unknown SDK (null) permit install after confirmation
        var (android14Service, android14Client, _, android14Confirm) = BuildHarness(confirmOutcome: true, sdkLevel: 34);
        var (_, ok14) = await android14Service.InstallApksAsync("DEV001", [legacyApk], opts);
        Assert.True(ok14.IsSuccess);
        Assert.Equal(1, android14Confirm.CallCount);
        Assert.Single(android14Client.SingleInstalls);

        var (unknownSdkService, unknownClient, _, _) = BuildHarness(confirmOutcome: true, sdkLevel: null);
        var (_, okUnknown) = await unknownSdkService.InstallApksAsync("DEV001", [legacyApk], opts);
        Assert.True(okUnknown.IsSuccess);
        Assert.Single(unknownClient.SingleInstalls);
    }

    [Fact]
    public async Task UninstallAndDisable_ProtectCriticalSystemPackages_GateSystemChangesAndRequireConfirmation()
    {
        var (service, pkgClient, _, confirm) = BuildHarness(confirmOutcome: true);

        var criticalSys = new AndroidPackageSummary { PackageName = AndroidPackageName.Create("com.android.systemui"), IsSystemApp = true };
        var optionalSys = new AndroidPackageSummary { PackageName = AndroidPackageName.Create("com.vendor.bloatware"), IsSystemApp = true };
        var userApp = new AndroidPackageSummary { PackageName = AndroidPackageName.Create("com.example.notes"), IsSystemApp = false };

        // 1. Critical OS package cannot be uninstalled or disabled even in Advanced Mode
        var (_, critUninstall) = await service.UninstallPackageAsync("DEV001", criticalSys, allowSystemUserUninstall: true);
        Assert.False(critUninstall.IsSuccess);
        Assert.Equal(ErrorCode.PermissionDenied, critUninstall.Error.Code);

        var (_, critDisable) = await service.SetPackageEnabledAsync("DEV001", criticalSys, enabled: false, allowSystemModification: true);
        Assert.False(critDisable.IsSuccess);
        Assert.Equal(ErrorCode.PermissionDenied, critDisable.Error.Code);

        // 2. Non-critical system package is blocked in Normal Mode, allowed with --user 0 + confirmation in Advanced Mode
        var (_, sysBlocked) = await service.UninstallPackageAsync("DEV001", optionalSys, allowSystemUserUninstall: false);
        Assert.False(sysBlocked.IsSuccess);
        Assert.Equal(ErrorCode.PermissionDenied, sysBlocked.Error.Code);

        var (_, sysAllowed) = await service.UninstallPackageAsync("DEV001", optionalSys, allowSystemUserUninstall: true);
        Assert.True(sysAllowed.IsSuccess);
        Assert.Contains(pkgClient.Uninstalled, u => u.Pkg == "com.vendor.bloatware" && u.ForUser0);

        // 3. Declining confirmation preserves user app
        confirm.ShouldConfirm = false;
        var (_, declined) = await service.UninstallPackageAsync("DEV001", userApp);
        Assert.False(declined.IsSuccess);
        Assert.Equal(ErrorCode.ConfirmationDeclined, declined.Error.Code);
        Assert.DoesNotContain(pkgClient.Uninstalled, u => u.Pkg == "com.example.notes");

        // 4. LaunchPackageAsync opens enabled user app and blocks disabled app
        var (_, launched) = await service.LaunchPackageAsync("DEV001", userApp);
        Assert.True(launched.IsSuccess);
        Assert.Contains("com.example.notes", pkgClient.Launched);

        var disabledApp = userApp with { IsDisabled = true };
        var (_, blockedDisabled) = await service.LaunchPackageAsync("DEV001", disabledApp);
        Assert.False(blockedDisabled.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, blockedDisabled.Error.Code);

        // Sleeping (DISABLED_UNTIL_USED) apps remain launchable and wake automatically
        var sleepingApp = userApp with { IsDisabled = false, IsSleeping = true };
        var (_, launchedSleeping) = await service.LaunchPackageAsync("DEV001", sleepingApp);
        Assert.True(launchedSleeping.IsSuccess);
    }

    [Fact]
    public async Task RestoreSystemPackageAsync_EnforcesAdvancedMode_AndSystemUninstallRecordsUndo()
    {
        var pkgClient = new FakePackageClient();
        var sync = new FakeExportSyncClient();
        var undoRepo = new TrackingUndoRepository();
        var engine = new OperationEngine(new InMemoryOpRepo(), new ToggleConfirm { ShouldConfirm = true }, new DeviceLockManager(), NullLogger<OperationEngine>.Instance);
        var service = new AppManagerService(pkgClient, sync, new StaticAdbRegistry(), engine, undoRepo);

        var optionalSys = new AndroidPackageSummary { PackageName = AndroidPackageName.Create("com.vendor.bloatware"), IsSystemApp = true };
        var (_, uninstallRes) = await service.UninstallPackageAsync("DEV001", optionalSys, allowSystemUserUninstall: true);
        Assert.True(uninstallRes.IsSuccess);

        var recorded = Assert.Single(undoRepo.Records);
        Assert.Equal(UndoActionKind.UninstallSystemPackage, recorded.ActionKind);
        Assert.Equal("com.vendor.bloatware", recorded.Target);

        // Normal Mode blocks system package restore
        var (_, blocked) = await service.RestoreSystemPackageAsync("DEV001", optionalSys.PackageName, allowSystemModification: false);
        Assert.False(blocked.IsSuccess);
        Assert.Equal(ErrorCode.PermissionDenied, blocked.Error.Code);

        // Advanced Mode restores system package via install-existing
        var (_, restored) = await service.RestoreSystemPackageAsync("DEV001", optionalSys.PackageName, allowSystemModification: true);
        Assert.True(restored.IsSuccess);
        Assert.Contains("com.vendor.bloatware", pkgClient.Restored);

        // Read-only AppOps inspection works for online ADB system devices
        var appOpsRes = await service.GetPackageAppOpsAsync("DEV001", optionalSys.PackageName);
        Assert.True(appOpsRes.IsSuccess);
        Assert.Equal("CAMERA", Assert.Single(appOpsRes.Value).Operation);
    }

    [Fact]
    public async Task ExportApkAsync_PullsAtomicallyViaAdbSync_AndAvoidsOverwritingExistingFiles()
    {
        var (service, _, _, _) = BuildHarness(confirmOutcome: true);
        var pkg = new AndroidPackageSummary
        {
            PackageName = AndroidPackageName.Create("com.example.notes"),
            BaseApkPath = "/data/app/com.example.notes/base.apk",
        };

        var (_, first) = await service.ExportApkAsync("DEV001", pkg, _tempDir);
        Assert.True(first.IsSuccess);
        Assert.True(File.Exists(first.Value));
        Assert.EndsWith("com.example.notes.apk", first.Value, StringComparison.OrdinalIgnoreCase);

        // Second export allocates "com.example.notes (1).apk" rather than overwriting!
        var (_, second) = await service.ExportApkAsync("DEV001", pkg, _tempDir);
        Assert.True(second.IsSuccess);
        Assert.NotEqual(first.Value, second.Value);
        Assert.EndsWith("com.example.notes (1).apk", second.Value, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.GetFiles(_tempDir, "*.droidforge.part"));
    }

    [Fact]
    public async Task ExportApkAsync_PacksSplitApkBundleAsApksArchive_AndCleansUpOnFailure()
    {
        var (service, pkgClient, _, _) = BuildHarness(confirmOutcome: true);
        var splitBase = Path.Combine(_tempDir, "split_src_base.apk");
        CreateMinimalApkArchive(splitBase, "com.example.splitapp", "3.1.0", 310, 26, 35, ["android.permission.CAMERA"], isTestOnly: false);
        var baseBytes = await File.ReadAllBytesAsync(splitBase);
        var armBytes = "PK\x03\x04ARM64-SPLIT"u8.ToArray();
        var langBytes = "PK\x03\x04EN-SPLIT"u8.ToArray();

        pkgClient.DetailsOverrides["com.example.splitapp"] = new AndroidPackageDetails
        {
            PackageName = AndroidPackageName.Create("com.example.splitapp"),
            BaseApkPath = "/data/app/com.example.splitapp/base.apk",
            ApkPaths =
            [
                "/data/app/com.example.splitapp/base.apk",
                "/data/app/com.example.splitapp/split_config.arm64_v8a.apk",
                "/data/app/com.example.splitapp/split_config.en.apk",
            ],
        };

        var sync = new ConfigurableExportSyncClient();
        sync.Payloads["/data/app/com.example.splitapp/base.apk"] = baseBytes;
        sync.Payloads["/data/app/com.example.splitapp/split_config.arm64_v8a.apk"] = armBytes;
        sync.Payloads["/data/app/com.example.splitapp/split_config.en.apk"] = langBytes;

        var customService = BuildServiceWithSync(pkgClient, sync);
        var outDir = Path.Combine(_tempDir, "bundle_out");
        Directory.CreateDirectory(outDir);

        var pkg = new AndroidPackageSummary
        {
            PackageName = AndroidPackageName.Create("com.example.splitapp"),
            BaseApkPath = "/data/app/com.example.splitapp/base.apk",
        };

        var (record, first) = await customService.ExportApkAsync("DEV001", pkg, outDir);
        Assert.Equal(OperationState.Completed, record.State);
        Assert.True(first.IsSuccess);
        Assert.EndsWith("com.example.splitapp.apks", first.Value, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(first.Value));

        using (var zip = ZipFile.OpenRead(first.Value))
        {
            Assert.Equal(3, zip.Entries.Count);
            Assert.Contains(zip.Entries, e => e.FullName == "base.apk" && e.Length == baseBytes.Length);
            Assert.Contains(zip.Entries, e => e.FullName == "split_config.arm64_v8a.apk" && e.Length == armBytes.Length);
            Assert.Contains(zip.Entries, e => e.FullName == "split_config.en.apk" && e.Length == langBytes.Length);
        }

        // Second export creates "com.example.splitapp (1).apks" without clobbering existing archive.
        var (_, second) = await customService.ExportApkAsync("DEV001", pkg, outDir);
        Assert.True(second.IsSuccess);
        Assert.EndsWith("com.example.splitapp (1).apks", second.Value, StringComparison.OrdinalIgnoreCase);

        // Failing middle split cleans up staging file cleanly and preserves existing exports.
        sync.FailPaths.Add("/data/app/com.example.splitapp/split_config.en.apk");
        var (_, failed) = await customService.ExportApkAsync("DEV001", pkg, outDir);
        Assert.False(failed.IsSuccess);
        Assert.Empty(Directory.GetFiles(outDir, "*.droidforge.part"));
        Assert.Equal(2, Directory.GetFiles(outDir, "*.apks").Length);
    }

    [Fact]
    public async Task LocalApkInspector_AndBundleInstaller_HandleApksXapkMultiAbiAndRejectZipSlip()
    {
        var (service, pkgClient, _, _) = BuildHarness(confirmOutcome: true);
        var inspector = new LocalApkInspector();

        // 1. Build a minimal valid binary-AXML APK with package, version, SDK targets, permissions & lib/arm64-v8a/libdemo.so
        var sampleApk = Path.Combine(_tempDir, "sample.apk");
        CreateMinimalApkArchive(sampleApk, "com.example.bundleapp", "2.5.0", 250, 26, 35, ["android.permission.CAMERA"], isTestOnly: true);

        var inspectSingle = await inspector.InspectAsync([sampleApk], "arm64-v8a");
        Assert.True(inspectSingle.IsSuccess);
        Assert.Equal(LocalApkPackageKind.SingleApk, inspectSingle.Value.Kind);
        Assert.Equal("com.example.bundleapp", inspectSingle.Value.PackageName);
        Assert.Equal("2.5.0", inspectSingle.Value.VersionName);
        Assert.Equal(250, inspectSingle.Value.VersionCode);
        Assert.Equal(26, inspectSingle.Value.MinSdk);
        Assert.Equal(35, inspectSingle.Value.TargetSdk);
        Assert.True(inspectSingle.Value.IsTestOnly);
        Assert.Contains("android.permission.CAMERA", inspectSingle.Value.RequestedPermissions);
        Assert.Contains("arm64-v8a", inspectSingle.Value.DetectedAbis);
        Assert.Contains(inspectSingle.Value.Warnings, w => w.Contains("testOnly", StringComparison.OrdinalIgnoreCase));

        // 2. Pack .apks bundle with base + multiple ABI splits -> matching arm64-v8a split selected automatically for arm64-v8a device
        var apksPath = Path.Combine(_tempDir, "multi.apks");
        using (var bundleZip = ZipFile.Open(apksPath, ZipArchiveMode.Create))
        {
            bundleZip.CreateEntryFromFile(sampleApk, "splits/base.apk");
            var arm64Entry = bundleZip.CreateEntry("splits/config.arm64_v8a.apk");
            await using (var s = arm64Entry.Open()) await s.WriteAsync(File.ReadAllBytes(sampleApk));
            var x86Entry = bundleZip.CreateEntry("splits/config.x86_64.apk");
            await using (var s = x86Entry.Open()) await s.WriteAsync(File.ReadAllBytes(sampleApk));
        }

        var inspectBundle = await inspector.InspectAsync([apksPath], "arm64-v8a");
        Assert.True(inspectBundle.IsSuccess);
        Assert.Equal(LocalApkPackageKind.ApksBundle, inspectBundle.Value.Kind);
        Assert.Equal(3, inspectBundle.Value.Splits.Count);

        var (_, bundleInstallRes) = await service.InstallApksAsync("DEV001", [apksPath]);
        Assert.True(bundleInstallRes.IsSuccess);
        var installedSet = Assert.Single(pkgClient.SplitInstalls);
        Assert.Equal(2, installedSet.Count); // base.apk + config.arm64_v8a.apk (x86_64 skipped for arm64-v8a device)
        Assert.Contains("base.apk", Path.GetFileName(installedSet[0]), StringComparison.OrdinalIgnoreCase);

        // Staging folder should be cleaned up automatically after install
        Assert.All(installedSet, stagedPath => Assert.False(File.Exists(stagedPath)));

        // 3. Reject ZIP-slip path traversal inside .xapk
        var maliciousXapk = Path.Combine(_tempDir, "evil.xapk");
        using (var evilZip = ZipFile.Open(maliciousXapk, ZipArchiveMode.Create))
        {
            var evilEntry = evilZip.CreateEntry("../../escape.apk");
            await using var s = evilEntry.Open();
            await s.WriteAsync("PK-EVIL"u8.ToArray());
        }

        var evilInspect = await inspector.InspectAsync([maliciousXapk]);
        Assert.False(evilInspect.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, evilInspect.Error.Code);

        var (_, evilInstall) = await service.InstallApksAsync("DEV001", [maliciousXapk]);
        Assert.False(evilInstall.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, evilInstall.Error.Code);
    }

    [Fact]
    public async Task ClearDataAndPermissions_EnforceSafetyGatesConfirmationAndValidation()
    {
        var (service, pkgClient, _, confirm) = BuildHarness(confirmOutcome: true);
        var criticalSys = new AndroidPackageSummary { PackageName = AndroidPackageName.Create("com.android.settings"), IsSystemApp = true };
        var userApp = new AndroidPackageSummary { PackageName = AndroidPackageName.Create("com.example.notes"), IsSystemApp = false };

        var (_, critClear) = await service.ClearPackageDataAsync("DEV001", criticalSys, allowSystemModification: true);
        Assert.False(critClear.IsSuccess);
        Assert.Equal(ErrorCode.PermissionDenied, critClear.Error.Code);

        confirm.ShouldConfirm = false;
        var (_, declinedClear) = await service.ClearPackageDataAsync("DEV001", userApp);
        Assert.False(declinedClear.IsSuccess);
        Assert.Equal(ErrorCode.ConfirmationDeclined, declinedClear.Error.Code);

        confirm.ShouldConfirm = true;
        var (_, okClear) = await service.ClearPackageDataAsync("DEV001", userApp);
        Assert.True(okClear.IsSuccess);
        Assert.Contains("com.example.notes", pkgClient.ClearedData);

        var (_, invalidPerm) = await service.SetPackagePermissionAsync("DEV001", userApp, "bad perm;id", grant: true);
        Assert.False(invalidPerm.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, invalidPerm.Error.Code);

        var (_, grantOk) = await service.SetPackagePermissionAsync("DEV001", userApp, "android.permission.CAMERA", grant: true);
        Assert.True(grantOk.IsSuccess);
        var (_, revokeOk) = await service.SetPackagePermissionAsync("DEV001", userApp, "android.permission.CAMERA", grant: false);
        Assert.True(revokeOk.IsSuccess);
        Assert.Equal(2, pkgClient.PermissionChanges.Count);
        Assert.True(pkgClient.PermissionChanges[0].Grant);
        Assert.False(pkgClient.PermissionChanges[1].Grant);
    }

    private static void CreateMinimalApkArchive(
        string destPath,
        string packageName,
        string versionName,
        int versionCode,
        int minSdk,
        int targetSdk,
        string[] permissions,
        bool isTestOnly)
    {
        using var zip = ZipFile.Open(destPath, ZipArchiveMode.Create);
        var axml = BuildMinimalBinaryManifest(packageName, versionName, versionCode, minSdk, targetSdk, permissions, isTestOnly);
        var manifest = zip.CreateEntry("AndroidManifest.xml");
        using (var s = manifest.Open()) s.Write(axml);
        var native = zip.CreateEntry("lib/arm64-v8a/libdemo.so");
        using (var s = native.Open()) s.Write([0x7F, (byte)'E', (byte)'L', (byte)'F']);
    }

    private static byte[] BuildMinimalBinaryManifest(
        string packageName,
        string versionName,
        int versionCode,
        int minSdk,
        int targetSdk,
        string[] permissions,
        bool isTestOnly)
    {
        var strings = new List<string>
        {
            "manifest", "package", "versionCode", "versionName",
            "uses-sdk", "minSdkVersion", "targetSdkVersion",
            "uses-permission", "name",
            "application", "testOnly",
            packageName, versionName,
        };
        strings.AddRange(permissions);

        int IndexOf(string s) => strings.IndexOf(s);
        uint[] resMap =
        [
            0u, 0u, 0x0101021bu, 0x0101021cu,
            0u, 0x0101020cu, 0x01010270u,
            0u, 0x01010003u,
            0u, 0x01010272u,
        ];

        using var body = new MemoryStream();
        using var bw = new BinaryWriter(body, Encoding.UTF8, leaveOpen: true);

        // String pool (UTF-8)
        using (var spMs = new MemoryStream())
        using (var spBw = new BinaryWriter(spMs, Encoding.UTF8, leaveOpen: true))
        {
            var stringPayload = new MemoryStream();
            var offsets = new uint[strings.Count];
            for (var i = 0; i < strings.Count; i++)
            {
                offsets[i] = (uint)stringPayload.Length;
                var utf8 = Encoding.UTF8.GetBytes(strings[i]);
                stringPayload.WriteByte((byte)strings[i].Length);
                stringPayload.WriteByte((byte)utf8.Length);
                stringPayload.Write(utf8);
                stringPayload.WriteByte(0);
            }

            while (stringPayload.Length % 4 != 0) stringPayload.WriteByte(0);
            var headerBytes = 28 + (strings.Count * 4);
            spBw.Write((ushort)0x0001);
            spBw.Write((ushort)28);
            spBw.Write((uint)(headerBytes + stringPayload.Length));
            spBw.Write((uint)strings.Count);
            spBw.Write(0u);
            spBw.Write(1u << 8); // UTF-8
            spBw.Write((uint)headerBytes);
            spBw.Write(0u);
            foreach (var off in offsets) spBw.Write(off);
            spMs.Write(stringPayload.ToArray());
            body.Write(spMs.ToArray());
        }

        // Resource map
        bw.Write((ushort)0x0180);
        bw.Write((ushort)8);
        bw.Write((uint)(8 + (resMap.Length * 4)));
        foreach (var id in resMap) bw.Write(id);

        void WriteStart(string tag, params (string Name, byte Type, uint Data)[] attrs)
        {
            var attrSize = (ushort)20;
            var chunkSize = (uint)(36 + (attrs.Length * 20));
            bw.Write((ushort)0x0102);
            bw.Write((ushort)16);
            bw.Write(chunkSize);
            bw.Write(1); // line
            bw.Write(-1); // comment
            bw.Write(-1); // ns
            bw.Write(IndexOf(tag));
            bw.Write((ushort)20); // attrStart
            bw.Write(attrSize);
            bw.Write((ushort)attrs.Length);
            bw.Write((ushort)0); // idIndex
            bw.Write((ushort)0); // classIndex
            bw.Write((ushort)0); // styleIndex
            foreach (var (name, type, data) in attrs)
            {
                bw.Write(-1); // attr ns
                bw.Write(IndexOf(name));
                bw.Write(type == 0x03 ? (int)data : -1);
                bw.Write((ushort)8);
                bw.Write((byte)0);
                bw.Write(type);
                bw.Write(data);
            }
        }

        void WriteEnd(string tag)
        {
            bw.Write((ushort)0x0103);
            bw.Write((ushort)16);
            bw.Write(24u);
            bw.Write(1);
            bw.Write(-1);
            bw.Write(-1);
            bw.Write(IndexOf(tag));
        }

        WriteStart("manifest",
            ("package", 0x03, (uint)IndexOf(packageName)),
            ("versionCode", 0x10, (uint)versionCode),
            ("versionName", 0x03, (uint)IndexOf(versionName)));
        WriteStart("uses-sdk",
            ("minSdkVersion", 0x10, (uint)minSdk),
            ("targetSdkVersion", 0x10, (uint)targetSdk));
        WriteEnd("uses-sdk");
        foreach (var p in permissions)
        {
            WriteStart("uses-permission", ("name", 0x03, (uint)IndexOf(p)));
            WriteEnd("uses-permission");
        }

        WriteStart("application", ("testOnly", 0x12, isTestOnly ? 0xFFFFFFFFu : 0u));
        WriteEnd("application");
        WriteEnd("manifest");

        var bodyBytes = body.ToArray();
        var doc = new byte[8 + bodyBytes.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(doc.AsSpan(0, 2), 0x0003);
        BinaryPrimitives.WriteUInt16LittleEndian(doc.AsSpan(2, 2), 8);
        BinaryPrimitives.WriteUInt32LittleEndian(doc.AsSpan(4, 4), (uint)doc.Length);
        bodyBytes.CopyTo(doc.AsSpan(8));
        return doc;
    }

    private static (AppManagerService Service, FakePackageClient PkgClient, FakeExportSyncClient Sync, ToggleConfirm Confirm) BuildHarness(
        bool confirmOutcome,
        int? sdkLevel = null)
    {
        var pkgClient = new FakePackageClient();
        var sync = new FakeExportSyncClient();
        var confirm = new ToggleConfirm { ShouldConfirm = confirmOutcome };
        var engine = new OperationEngine(new InMemoryOpRepo(), confirm, new DeviceLockManager(), NullLogger<OperationEngine>.Instance);
        var registry = new StaticAdbRegistry(sdkLevel);
        var service = new AppManagerService(pkgClient, sync, registry, engine);
        return (service, pkgClient, sync, confirm);
    }

    private sealed class ToggleConfirm : IConfirmationService
    {
        public bool ShouldConfirm { get; set; } = true;
        public int CallCount { get; private set; }
        public ConfirmationRequest? LastRequest { get; private set; }
        public Task<bool> ConfirmAsync(ConfirmationRequest request, CancellationToken cancellationToken = default)
        {
            CallCount++;
            LastRequest = request;
            return Task.FromResult(ShouldConfirm);
        }
    }

    private sealed class InMemoryOpRepo : IOperationRepository
    {
        public Task SaveAsync(OperationRecord record, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<OperationRecord?> GetAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<OperationRecord?>(null);
        public Task<IReadOnlyList<OperationRecord>> GetRecentAsync(int limit = 100, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<OperationRecord>>([]);
        public Task<int> MarkInterruptedAsync(DateTimeOffset recoveredAt, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<int> DeleteAllAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
    }

    private sealed class TrackingUndoRepository : IUndoJournalRepository
    {
        public List<UndoRecord> Records { get; } = [];
        public Task RecordAsync(UndoRecord record, CancellationToken cancellationToken = default)
        {
            Records.Add(record);
            return Task.CompletedTask;
        }
        public Task MarkRolledBackAsync(Guid id, DateTimeOffset rolledBackAt, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<UndoRecord>> GetRecentAsync(string? deviceIdentity = null, int limit = 100, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<UndoRecord>>(Records);
        public Task<UndoRecord?> GetAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<UndoRecord?>(null);
    }

    private sealed class StaticAdbRegistry(int? sdkLevel = null) : IDeviceRegistry
    {
        public IReadOnlyList<AndroidDevice> Devices { get; } =
        [
            new AndroidDevice
            {
                Serial = "DEV001",
                Engine = DeviceEngine.Adb,
                Status = DeviceStatus.Online,
                Mode = DeviceMode.System,
                ConnectionType = ConnectionType.Usb,
                Info = new DeviceInfo { CpuAbi = "arm64-v8a", SdkLevel = sdkLevel },
            },
        ];
        public AndroidDevice? SelectedDevice => Devices[0];
        public ConnectionState ConnectionState { get; } = new() { AdbTool = ToolInfo.NotChecked(ToolKind.Adb), FastbootTool = ToolInfo.NotChecked(ToolKind.Fastboot) };
        public IReadOnlyList<DeviceSession> Sessions => [];
        public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices => [];
        public event EventHandler? StateChanged { add { } remove { } }
        public void SelectDevice(string? serial) { }
        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<AndroidDevice>>.Success(Devices));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
    }

    private sealed class FakePackageClient : IAdbPackageClient
    {
        public List<string> SingleInstalls { get; } = [];
        public List<IReadOnlyList<string>> SplitInstalls { get; } = [];
        public List<(string Pkg, bool ForUser0)> Uninstalled { get; } = [];
        public List<string> Launched { get; } = [];
        public List<string> ClearedData { get; } = [];
        public List<string> Restored { get; } = [];
        public List<(string Pkg, string Permission, bool Grant)> PermissionChanges { get; } = [];

        public Dictionary<string, AndroidPackageDetails> DetailsOverrides { get; } = new(StringComparer.Ordinal);

        public Task<Result<IReadOnlyList<AndroidPackageSummary>>> ListPackagesAsync(DeviceSerial serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AndroidPackageSummary>>.Success([]));

        public Task<Result<AndroidPackageDetails>> GetPackageDetailsAsync(DeviceSerial serial, AndroidPackageName packageName, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AndroidPackageDetails>.Success(
                DetailsOverrides.TryGetValue(packageName.Value, out var details)
                    ? details
                    : new AndroidPackageDetails { PackageName = packageName }));

        public Task<Result<string>> InstallApkAsync(DeviceSerial serial, string localApkPath, ApkInstallOptions options, CancellationToken cancellationToken = default)
        {
            SingleInstalls.Add(localApkPath);
            return Task.FromResult(Result<string>.Success("Success"));
        }

        public Task<Result<string>> InstallSplitApksAsync(DeviceSerial serial, IReadOnlyList<string> localApkPaths, ApkInstallOptions options, CancellationToken cancellationToken = default)
        {
            SplitInstalls.Add(localApkPaths);
            return Task.FromResult(Result<string>.Success("Success"));
        }

        public Task<Result> UninstallPackageAsync(DeviceSerial serial, AndroidPackageName packageName, bool keepData = false, bool forCurrentUserOnly = false, CancellationToken cancellationToken = default)
        {
            Uninstalled.Add((packageName.Value, forCurrentUserOnly));
            return Task.FromResult(Result.Success());
        }

        public Task<Result> SetPackageEnabledAsync(DeviceSerial serial, AndroidPackageName packageName, bool enabled, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());

        public Task<Result> ForceStopPackageAsync(DeviceSerial serial, AndroidPackageName packageName, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());

        public Task<Result> LaunchPackageAsync(DeviceSerial serial, AndroidPackageName packageName, CancellationToken cancellationToken = default)
        {
            Launched.Add(packageName.Value);
            return Task.FromResult(Result.Success());
        }

        public Task<Result> ClearPackageDataAsync(DeviceSerial serial, AndroidPackageName packageName, CancellationToken cancellationToken = default)
        {
            ClearedData.Add(packageName.Value);
            return Task.FromResult(Result.Success());
        }

        public Task<Result> GrantPermissionAsync(DeviceSerial serial, AndroidPackageName packageName, string permissionName, CancellationToken cancellationToken = default)
        {
            PermissionChanges.Add((packageName.Value, permissionName, true));
            return Task.FromResult(Result.Success());
        }

        public Task<Result> RevokePermissionAsync(DeviceSerial serial, AndroidPackageName packageName, string permissionName, CancellationToken cancellationToken = default)
        {
            PermissionChanges.Add((packageName.Value, permissionName, false));
            return Task.FromResult(Result.Success());
        }

        public Task<Result> RestoreSystemPackageAsync(DeviceSerial serial, AndroidPackageName packageName, CancellationToken cancellationToken = default)
        {
            Restored.Add(packageName.Value);
            return Task.FromResult(Result.Success());
        }

        public Task<Result<IReadOnlyList<PackageAppOpEntry>>> GetPackageAppOpsAsync(DeviceSerial serial, AndroidPackageName packageName, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<PackageAppOpEntry>>.Success([new PackageAppOpEntry("CAMERA", "allow", "time=+1m")]));
    }

    private sealed class FakeExportSyncClient : IAdbSyncClient
    {
        public Task<Result<AdbSyncCapabilities>> GetCapabilitiesAsync(DeviceSerial serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AdbSyncCapabilities>.Success(new AdbSyncCapabilities(true, true, false, new HashSet<string>())));
        public Task<Result<AdbSyncEntry>> StatAsync(DeviceSerial serial, RemotePath path, bool followSymlinks = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AdbSyncEntry>.Failure(ErrorCode.ValidationFailed, "Unused"));
        public Task<Result<IReadOnlyList<AdbSyncEntry>>> ListDirectoryAsync(DeviceSerial serial, RemotePath path, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AdbSyncEntry>>.Success([]));
        public Task<Result<long>> SendFileAsync(DeviceSerial serial, Stream localSource, long? totalBytes, RemotePath remoteDestination, uint unixMode = 0x81A4, DateTimeOffset? modifiedAt = null, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<long>.Failure(ErrorCode.ValidationFailed, "Unused"));

        public async Task<Result<long>> ReceiveFileAsync(DeviceSerial serial, RemotePath remoteSource, Stream localDestination, long? expectedTotalBytes = null, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            var payload = "PK\x03\x04FAKE-APK-ARCHIVE-BYTES"u8.ToArray();
            await localDestination.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            return Result<long>.Success(payload.Length);
        }
    }

    private sealed class ConfigurableExportSyncClient : IAdbSyncClient
    {
        public Dictionary<string, byte[]> Payloads { get; } = new(StringComparer.Ordinal);
        public HashSet<string> FailPaths { get; } = new(StringComparer.Ordinal);

        public Task<Result<AdbSyncCapabilities>> GetCapabilitiesAsync(DeviceSerial serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AdbSyncCapabilities>.Success(new AdbSyncCapabilities(true, true, false, new HashSet<string>())));
        public Task<Result<AdbSyncEntry>> StatAsync(DeviceSerial serial, RemotePath path, bool followSymlinks = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AdbSyncEntry>.Failure(ErrorCode.ValidationFailed, "Unused"));
        public Task<Result<IReadOnlyList<AdbSyncEntry>>> ListDirectoryAsync(DeviceSerial serial, RemotePath path, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AdbSyncEntry>>.Success([]));
        public Task<Result<long>> SendFileAsync(DeviceSerial serial, Stream localSource, long? totalBytes, RemotePath remoteDestination, uint unixMode = 0x81A4, DateTimeOffset? modifiedAt = null, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<long>.Failure(ErrorCode.ValidationFailed, "Unused"));

        public async Task<Result<long>> ReceiveFileAsync(DeviceSerial serial, RemotePath remoteSource, Stream localDestination, long? expectedTotalBytes = null, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            if (FailPaths.Contains(remoteSource.Value))
            {
                return Result<long>.Failure(ErrorCode.CommandFailed, $"Simulated pull error for {remoteSource.Value}");
            }

            var payload = Payloads.TryGetValue(remoteSource.Value, out var bytes)
                ? bytes
                : "PK\x03\x04FAKE-APK-ARCHIVE-BYTES"u8.ToArray();
            await localDestination.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            return Result<long>.Success(payload.Length);
        }
    }

    private static AppManagerService BuildServiceWithSync(FakePackageClient pkgClient, IAdbSyncClient syncClient)
    {
        var engine = new OperationEngine(new InMemoryOpRepo(), new ToggleConfirm { ShouldConfirm = true }, new DeviceLockManager(), NullLogger<OperationEngine>.Instance);
        return new AppManagerService(pkgClient, syncClient, new StaticAdbRegistry(), engine);
    }
}
