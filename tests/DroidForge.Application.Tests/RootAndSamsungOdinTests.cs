using System.Buffers.Binary;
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
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DroidForge.Application.Tests;

public sealed class RootAndSamsungOdinTests : IDisposable
{
    private readonly string _tempDir;

    public RootAndSamsungOdinTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "df-root-odin-tests-" + Guid.NewGuid().ToString("N"));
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
    public void Lz4FrameDecoder_DecompressesValidFrameWithLiteralsAndSkippableFrame_AndRejectsBombCeiling()
    {
        var payload = Encoding.ASCII.GetBytes("HELLO DROIDFORGE ODIN LZ4!");
        var lz4Bytes = BuildUncompressedOrSimpleLz4Frame(payload, includeSkippableFrame: true);

        using var src = new MemoryStream(lz4Bytes);
        using var dst = new MemoryStream();
        Lz4FrameDecoder.DecompressStream(src, dst, maxOutputBytes: 1024 * 1024);

        Assert.Equal(payload, dst.ToArray());

        using var srcSmallLimit = new MemoryStream(lz4Bytes);
        using var dstSmall = new MemoryStream();
        Assert.Throws<InvalidDataException>(() => Lz4FrameDecoder.DecompressStream(srcSmallLimit, dstSmall, maxOutputBytes: 8));
    }

    [Fact]
    public async Task SamsungTarMd5Inspector_VerifiesMd5ExtractsLz4_DetectsTampering_AndBlocksTraversal()
    {
        var rawBoot = new byte[128];
        RandomNumberGenerator.Fill(rawBoot);
        var bootLz4 = BuildUncompressedOrSimpleLz4Frame(rawBoot, includeSkippableFrame: false);

        var apPath = Path.Combine(_tempDir, "AP_S928BXXU1_TEST.tar.md5");
        var tarBytes = BuildUstarTar(("boot.img.lz4", bootLz4), ("recovery.img", Encoding.ASCII.GetBytes("REC-IMG")));
        var tarMd5Hex = Convert.ToHexStringLower(MD5.HashData(tarBytes));
        await File.WriteAllBytesAsync(apPath, [.. tarBytes, .. Encoding.ASCII.GetBytes($"{tarMd5Hex}  {Path.GetFileName(apPath)}\n")]);

        var inspected = await SamsungTarMd5Inspector.InspectAsync(SamsungOdinSlot.Unknown, apPath);
        Assert.Equal(SamsungOdinSlot.AP, inspected.Slot);
        Assert.True(inspected.HasEmbeddedMd5);
        Assert.True(inspected.Md5Verified);
        Assert.False(inspected.HasUnsafeEntries);
        Assert.False(inspected.WipesUserDataByDefault);
        Assert.Equal(2, inspected.Entries.Count);
        Assert.Contains(inspected.Entries, e => e.PartitionName == "BOOT" && e.IsLz4Compressed && e.IsAllowlistedForHeimdall);

        var extractDir = Path.Combine(_tempDir, "extracted");
        var extractedMap = await SamsungTarMd5Inspector.ExtractPartitionsForFlashingAsync([inspected], extractDir);
        Assert.True(extractedMap.ContainsKey("BOOT"));
        Assert.True(extractedMap.ContainsKey("RECOVERY"));
        Assert.Equal(rawBoot, await File.ReadAllBytesAsync(extractedMap["BOOT"]));

        // CSC vs HOME_CSC classification
        var cscPath = Path.Combine(_tempDir, "CSC_OXM_TEST.tar");
        await File.WriteAllBytesAsync(cscPath, BuildUstarTar(("optics.img", Encoding.ASCII.GetBytes("OPTICS"))));
        var cscPkg = await SamsungTarMd5Inspector.InspectAsync(SamsungOdinSlot.CSC, cscPath);
        Assert.True(cscPkg.WipesUserDataByDefault);

        var homeCscPath = Path.Combine(_tempDir, "HOME_CSC_OXM_TEST.tar");
        await File.WriteAllBytesAsync(homeCscPath, BuildUstarTar(("optics.img", Encoding.ASCII.GetBytes("OPTICS"))));
        var homeCscPkg = await SamsungTarMd5Inspector.InspectAsync(SamsungOdinSlot.CSC, homeCscPath);
        Assert.Equal(SamsungOdinSlot.HomeCsc, homeCscPkg.Slot);
        Assert.False(homeCscPkg.WipesUserDataByDefault);

        // Tampered .tar.md5 fails verification and refuses extraction
        var tamperedPath = Path.Combine(_tempDir, "AP_TAMPERED.tar.md5");
        var corrupted = (byte[])tarBytes.Clone();
        corrupted[10] ^= 0xFF;
        await File.WriteAllBytesAsync(tamperedPath, [.. corrupted, .. Encoding.ASCII.GetBytes($"{tarMd5Hex}  {Path.GetFileName(tamperedPath)}\n")]);
        var tampered = await SamsungTarMd5Inspector.InspectAsync(SamsungOdinSlot.AP, tamperedPath);
        Assert.False(tampered.Md5Verified);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SamsungTarMd5Inspector.ExtractPartitionsForFlashingAsync([tampered], Path.Combine(_tempDir, "bad-out")));

        // Traversal entry rejected
        var evilPath = Path.Combine(_tempDir, "BL_EVIL.tar");
        await File.WriteAllBytesAsync(evilPath, BuildUstarTar(("../evil.img", Encoding.ASCII.GetBytes("BAD"))));
        var evil = await SamsungTarMd5Inspector.InspectAsync(SamsungOdinSlot.BL, evilPath);
        Assert.True(evil.HasUnsafeEntries);
    }

    [Fact]
    public async Task RootAccessService_EnforcesExplicitVerifyAdvancedModeConfirmationAndProtectedRoots()
    {
        var registry = new StubDeviceRegistry(MakeOnlineAdbDevice("PIX9ROOT"));
        var confirm = new RecordingConfirmationService(approve: true);
        var opsRepo = new NoOpOperationRepository();
        var engine = new OperationEngine(opsRepo, confirm, new DeviceLockManager(), NullLogger<OperationEngine>.Instance);
        var client = new FakeRootMaintenanceClient();
        var service = new RootAccessService(client, registry, engine, TimeProvider.System);

        // 1. Non-intrusive probe NEVER verifies su grant implicitly
        var probeRes = await service.ProbeCapabilitiesAsync("PIX9ROOT");
        Assert.True(probeRes.IsSuccess);
        Assert.True(probeRes.Value.IsSuBinaryPresent);
        Assert.False(probeRes.Value.IsRootGranted);
        Assert.Equal(RootProvider.Magisk, probeRes.Value.Provider);

        // Mutating/sensitive root actions fail before explicit verification
        var preVerifyBackup = await service.BackupAppAndPrivateDataAsync("PIX9ROOT", "com.example.app", _tempDir, isAdvancedMode: true);
        Assert.False(preVerifyBackup.IsSuccess);
        Assert.Equal(ErrorCode.PermissionDenied, preVerifyBackup.Error.Code);

        // 2. Explicit Verify Root Access prompts confirmation and grants session state
        var verifyRes = await service.VerifyRootAccessAsync("PIX9ROOT");
        Assert.True(verifyRes.IsSuccess);
        Assert.True(verifyRes.Value.IsRootGranted);
        Assert.Single(confirm.Requests);

        // 3. Advanced mode required for state changes / dumps / private backups
        var noAdvToggle = await service.SetModuleEnabledAsync("PIX9ROOT", "zygisk_lsposed", false, isAdvancedMode: false);
        Assert.False(noAdvToggle.IsSuccess);
        Assert.Equal(ErrorCode.PermissionDenied, noAdvToggle.Error.Code);

        // 4. Protected roots are blocked even with verified root + Advanced Mode
        var rootDeleteBlocked = await service.RootDeleteAsync("PIX9ROOT", RemotePath.Root, true, isAdvancedMode: true);
        Assert.False(rootDeleteBlocked.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, rootDeleteBlocked.Error.Code);

        // 5. Declined confirmation blocks mutation
        confirm.Approve = false;
        var declined = await service.SetModuleEnabledAsync("PIX9ROOT", "zygisk_lsposed", false, isAdvancedMode: true);
        Assert.False(declined.IsSuccess);
        Assert.Equal(ErrorCode.ConfirmationDeclined, declined.Error.Code);

        // 6. Approved Advanced Mode actions succeed & record RiskLevel.High confirmations
        confirm.Approve = true;
        var toggled = await service.SetModuleEnabledAsync("PIX9ROOT", "zygisk_lsposed", false, isAdvancedMode: true);
        Assert.True(toggled.IsSuccess);
        Assert.Equal(RiskLevel.High, confirm.Requests.Last().Risk);

        var dumped = await service.ExtractPartitionImageAsync("PIX9ROOT", RootPartitionTarget.InitBoot, _tempDir, isAdvancedMode: true);
        Assert.True(dumped.IsSuccess);
        Assert.Equal("init_boot_a", dumped.Value.PartitionName);

        var backedUp = await service.BackupAppAndPrivateDataAsync("PIX9ROOT", "com.example.app", _tempDir, isAdvancedMode: true);
        Assert.True(backedUp.IsSuccess);
        Assert.Equal("com.example.app", backedUp.Value.PackageName);

        var restored = await service.RestoreAppAndPrivateDataAsync("PIX9ROOT", backedUp.Value.OutputDirectory, restoreApk: true, isAdvancedMode: true);
        Assert.True(restored.IsSuccess);
        Assert.Contains("restorecon", restored.Value.SelinuxRestoreStatus, StringComparison.OrdinalIgnoreCase);

        // 7. Batch root deletion shows a SINGLE high-risk confirmation for multiple targets
        var requestsBeforeBatch = confirm.Requests.Count;
        var batchDelete = await service.RootDeleteBatchAsync(
            "PIX9ROOT",
            [
                (RemotePath.Create("/data/local/tmp/a.txt"), false),
                (RemotePath.Create("/data/local/tmp/b.txt"), false),
                (RemotePath.Create("/data/local/tmp/dir"), true),
            ],
            isAdvancedMode: true);
        Assert.True(batchDelete.IsSuccess);
        Assert.Equal(3, batchDelete.Value);
        Assert.Equal(requestsBeforeBatch + 1, confirm.Requests.Count);

        // 7. Kernel dmesg redacts sensitive tokens when privacy redaction enabled
        var dmesgRes = await service.CaptureKernelDmesgAsync("PIX9ROOT", applyPrivacyRedaction: true);
        Assert.True(dmesgRes.IsSuccess);
        Assert.DoesNotContain("secret@example.com", dmesgRes.Value.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("PIX9ROOT", dmesgRes.Value.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RootSecurityDiagnosticsParser_AndRootAccessService_InspectZygiskDenyListAvbAndSlots()
    {
        var parsedKsu = RootSecurityDiagnosticsParser.Parse(
            "KSUDEV",
            RootProvider.KernelSU,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["ro.boot.verifiedbootstate"] = "orange",
                ["ro.boot.vbmeta.device_state"] = "unlocked",
                ["ro.boot.veritymode"] = "logging",
                ["ro.build.ab_update"] = "true",
                ["ro.boot.slot_suffix"] = "_b",
                ["ro.boot.dynamic_partitions"] = "true",
            },
            magiskSqliteOutput: null,
            denyListStatusOutput: "Denylist is not enforced",
            denyListEntriesOutput: "# comment\ninaccessible\ncom.bank.one\n",
            bootCtlSlotOutput: "1\n",
            zygiskModuleMarkerOutput: "__DF_ZYGISK_MOD_ACTIVE",
            usedRootPrivileges: true,
            DateTimeOffset.UtcNow);

        Assert.True(parsedKsu.ZygiskEnabled);
        Assert.False(parsedKsu.DenyListEnforced);
        Assert.Equal(["com.bank.one"], parsedKsu.DenyListEntries);
        Assert.Equal("_b", parsedKsu.ActiveSlotSuffix);
        Assert.Equal("slot 1 (_b)", parsedKsu.BootCtlCurrentSlotSummary);
        Assert.True(parsedKsu.DynamicPartitions);
        Assert.Contains("orange", parsedKsu.Summary, StringComparison.Ordinal);

        var client = new FakeRootMaintenanceClient();
        var deviceRegistry = new StubDeviceRegistry(MakeOnlineAdbDevice("PIX9ROOT"));
        var engine = new OperationEngine(new NoOpOperationRepository(), new RecordingConfirmationService(approve: true), new DeviceLockManager(), NullLogger<OperationEngine>.Instance);
        var service = new RootAccessService(client, deviceRegistry, engine, TimeProvider.System);

        // Before root verification, AVB and boot-slot properties still report without triggering su
        var unverified = await service.InspectSecurityAndBootDiagnosticsAsync("PIX9ROOT");
        Assert.True(unverified.IsSuccess);
        Assert.False(unverified.Value.UsedRootPrivileges);
        Assert.Equal("orange", unverified.Value.VerifiedBootState);
        Assert.Null(unverified.Value.ZygiskEnabled);

        // After root verification, Zygisk, DenyList, and bootctl populate too
        var verified = await service.VerifyRootAccessAsync("PIX9ROOT");
        Assert.True(verified.IsSuccess);
        var full = await service.InspectSecurityAndBootDiagnosticsAsync("PIX9ROOT");
        Assert.True(full.IsSuccess);
        Assert.True(full.Value.UsedRootPrivileges);
        Assert.True(full.Value.ZygiskEnabled);
        Assert.True(full.Value.DenyListEnforced);
        Assert.Equal(2, full.Value.DenyListEntries.Count);
        Assert.Equal("slot 0 (_a)", full.Value.BootCtlCurrentSlotSummary);
    }

    [Fact]
    public async Task RootAccessService_InvalidatesCachedGrantOnRevocationOrDisconnect()
    {
        var client = new FakeRootMaintenanceClient();
        var device = MakeOnlineAdbDevice("PIX9ROOT");
        var deviceRegistry = new StubDeviceRegistry(device);
        var engine = new OperationEngine(new NoOpOperationRepository(), new RecordingConfirmationService(approve: true), new DeviceLockManager(), NullLogger<OperationEngine>.Instance);
        using var service = new RootAccessService(client, deviceRegistry, engine, TimeProvider.System);

        var events = new List<RootCapabilities>();
        service.CapabilitiesChanged += (_, c) => events.Add(c);

        // 1. Grant root, then simulate runtime PermissionDenied revocation
        var verify1 = await service.VerifyRootAccessAsync("PIX9ROOT");
        Assert.True(verify1.IsSuccess && verify1.Value.IsRootGranted);

        client.ListModulesOverride = Result<IReadOnlyList<RootModuleInfo>>.Failure(ErrorCode.PermissionDenied, "Access denied");
        var revokedCall = await service.ListModulesAsync("PIX9ROOT");
        Assert.False(revokedCall.IsSuccess);
        Assert.False(service.GetCachedCapabilities("PIX9ROOT")?.IsRootGranted);
        Assert.Contains(events, e => !e.IsRootGranted);

        // Subsequent call must fail fast without cached grant
        client.ListModulesOverride = null;
        var blockedAfterRevoke = await service.ListModulesAsync("PIX9ROOT");
        Assert.False(blockedAfterRevoke.IsSuccess);
        Assert.Equal(ErrorCode.PermissionDenied, blockedAfterRevoke.Error.Code);

        // 2. Re-grant root, then simulate device disconnecting from registry
        var verify2 = await service.VerifyRootAccessAsync("PIX9ROOT");
        Assert.True(verify2.IsSuccess && verify2.Value.IsRootGranted);

        deviceRegistry.SetDevices([]);
        Assert.False(service.GetCachedCapabilities("PIX9ROOT")?.IsRootGranted);
    }

    [Fact]
    public async Task SamsungOdinService_ValidatesPreFlashChecksAndCleansStagingAfterHeimdallFlash()
    {
        var rawBoot = Encoding.ASCII.GetBytes("SAMSUNG-BOOT-IMAGE");
        var apPath = Path.Combine(_tempDir, "AP_SM-S928B_1.tar");
        await File.WriteAllBytesAsync(apPath, BuildUstarTar(("boot.img", rawBoot)));

        var cscPath = Path.Combine(_tempDir, "CSC_OXM_SM-S928B_1.tar");
        await File.WriteAllBytesAsync(cscPath, BuildUstarTar(("optics.img", Encoding.ASCII.GetBytes("OPTICS"))));

        var dlClient = new FakeSamsungDownloadClient();
        var fwRepo = new InMemoryFirmwareRepository();
        var confirm = new RecordingConfirmationService(approve: true);
        var engine = new OperationEngine(new NoOpOperationRepository(), confirm, new DeviceLockManager(), NullLogger<OperationEngine>.Instance);
        var registry = new StubDeviceRegistry(MakeOnlineAdbDevice("SAM928"));
        var odinService = new SamsungOdinService(dlClient, fwRepo, registry, engine, TimeProvider.System);

        var apPkg = (await odinService.InspectSlotPackageAsync(SamsungOdinSlot.AP, apPath)).Value;
        var cscPkg = (await odinService.InspectSlotPackageAsync(SamsungOdinSlot.CSC, cscPath)).Value;
        var diag = (await odinService.ReadSamsungDiagnosticsAsync("SAM928")).Value;
        var dlInfo = (await odinService.DetectDownloadModeDeviceAsync()).Value;

        var report = await odinService.ValidateOdinPlanAsync([apPkg, cscPkg], diag, dlInfo);
        Assert.True(report.IsSuccess);
        Assert.True(report.Value.CanFlash);
        Assert.True(report.Value.IncludesUserDataWipeCsc);

        // Non-advanced mode is blocked
        var noAdv = await odinService.FlashOdinPackagesAsync([apPkg, cscPkg], diag, noReboot: false, isAdvancedMode: false);
        Assert.False(noAdv.IsSuccess);
        Assert.Equal(ErrorCode.PermissionDenied, noAdv.Error.Code);

        // Approved flash executes Heimdall and records firmware history + DataLossPossible warning for CSC
        var flashProgress = new List<SamsungFlashProgress>();
        var flashRes = await odinService.FlashOdinPackagesAsync(
            [apPkg, cscPkg],
            diag,
            noReboot: true,
            isAdvancedMode: true,
            SamsungOdinTransportMode.Auto,
            new SynchronousProgress<SamsungFlashProgress>(p => flashProgress.Add(p)));
        Assert.True(flashRes.IsSuccess);
        Assert.True(confirm.Requests.Last().DataLossPossible);
        Assert.True(dlClient.LastFlashedPartitions.ContainsKey("BOOT"));
        Assert.True(dlClient.LastNoReboot);
        Assert.Single(fwRepo.History);
        Assert.NotEmpty(flashProgress);
        Assert.True(flashProgress[^1].Percent >= flashProgress[0].Percent);
        Assert.Equal(100.0, flashProgress[^1].Percent, 1);
    }

    private sealed class SynchronousProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    [Fact]
    public async Task RootAccessService_InspectsAppPrivateFilesReadsPrefsAndEnforcesPathScope()
    {
        var xmlBytes = Encoding.UTF8.GetBytes("""
            <?xml version='1.0' encoding='utf-8' standalone='yes' ?>
            <map>
                <string name="account_tier">pro</string>
                <int name="launch_count" value="7" />
                <boolean name="dark_mode" value="true" />
                <set name="tags"><string>alpha</string><string>beta</string></set>
            </map>
            """);

        var xmlPreview = RootAppPrivateDataParser.ParseSharedPrefsXml("/data/user/0/com.example.app/shared_prefs/app_prefs.xml", xmlBytes);
        Assert.Equal(4, xmlPreview.EntryCount);
        Assert.Contains(xmlPreview.Entries, e => e.Key == "account_tier" && e.Value == "pro");
        Assert.Contains(xmlPreview.Entries, e => e.Type == "boolean" && e.Key == "dark_mode" && e.Value == "true");
        Assert.Contains(xmlPreview.Entries, e => e.Type == "set" && e.Value.Contains("alpha", StringComparison.Ordinal));

        // Binary AXML and DTD/XXE payloads are safely declined without throwing
        var binPreview = RootAppPrivateDataParser.ParseSharedPrefsXml("/data/user/0/com.example.app/shared_prefs/bin.xml", [0x03, 0x00, 0x08, 0x00, 0x01, 0x02]);
        Assert.Contains("Binary XML", binPreview.Note, StringComparison.OrdinalIgnoreCase);

        var dtdBytes = Encoding.UTF8.GetBytes("<!DOCTYPE map [<!ENTITY x SYSTEM 'file:///etc/passwd'>]><map/>");
        var dtdPreview = RootAppPrivateDataParser.ParseSharedPrefsXml("/data/user/0/com.example.app/shared_prefs/dtd.xml", dtdBytes);
        Assert.Empty(dtdPreview.Entries);
        Assert.Contains("Unable to parse XML", dtdPreview.Note, StringComparison.OrdinalIgnoreCase);

        // Wire through RootAccessService
        var client = new FakeRootMaintenanceClient { SharedPrefBytes = xmlBytes };
        var registry = new StubDeviceRegistry(MakeOnlineAdbDevice("PIX9PRIV"));
        var confirm = new RecordingConfirmationService(approve: true);
        var engine = new OperationEngine(new NoOpOperationRepository(), confirm, new DeviceLockManager(), NullLogger<OperationEngine>.Instance);
        var service = new RootAccessService(client, registry, engine, TimeProvider.System);

        await service.VerifyRootAccessAsync("PIX9PRIV");
        var listing = await service.InspectAppPrivateFilesAsync("PIX9PRIV", "com.example.app", isAdvancedMode: true);
        Assert.True(listing.IsSuccess);
        Assert.Single(listing.Value.SharedPrefFiles);
        Assert.Single(listing.Value.DatabaseFiles);
        Assert.DoesNotContain(listing.Value.DatabaseFiles, d => d.Name.EndsWith("-wal", StringComparison.OrdinalIgnoreCase));

        var prefs = await service.ReadAppSharedPrefsFileAsync("PIX9PRIV", RemotePath.Create("/data/user/0/com.example.app/shared_prefs/app_prefs.xml"), isAdvancedMode: true);
        Assert.True(prefs.IsSuccess);
        Assert.Equal(4, prefs.Value.EntryCount);

        // Paths outside /data/user/0 or /data/data are strictly blocked
        var outside = await service.ReadAppSharedPrefsFileAsync("PIX9PRIV", RemotePath.Create("/data/system/users/0.xml"), isAdvancedMode: true);
        Assert.False(outside.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, outside.Error.Code);

        var invalidPkg = await service.InspectAppPrivateFilesAsync("PIX9PRIV", "../evil", isAdvancedMode: true);
        Assert.False(invalidPkg.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, invalidPkg.Error.Code);
    }

    [Fact]
    public async Task BootImageInspector_AndSamsungTarRoundTrip_ValidatesMagicExtractsInitBootAndCreatesOdinTarMd5()
    {
        var stockImgBytes = new byte[4096];
        Encoding.ASCII.GetBytes("ANDROID!").CopyTo(stockImgBytes, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(stockImgBytes.AsSpan(40, 4), 4u); // boot header v4
        Encoding.ASCII.GetBytes("MAGISK").CopyTo(stockImgBytes, 512);

        var stockPath = Path.Combine(_tempDir, "magisk_patched-28100_abc.img");
        await File.WriteAllBytesAsync(stockPath, stockImgBytes);

        var imgInspection = await BootImageInspector.InspectBootImageAsync(stockPath);
        Assert.Equal("Android Boot/InitBoot (ANDROID! v4)", imgInspection.FormatKind);
        Assert.Equal(4u, imgInspection.HeaderVersion);
        Assert.True(imgInspection.LooksPatchedByRootManager);

        var apTarPath = Path.Combine(_tempDir, "AP_S928BXXU4BXK2_TEST.tar.md5");
        var apTarBytes = BuildUstarTar(("init_boot.img", stockImgBytes), ("system.img", Encoding.ASCII.GetBytes("SYS")));
        var apMd5 = Convert.ToHexStringLower(MD5.HashData(apTarBytes));
        await File.WriteAllBytesAsync(apTarPath, [.. apTarBytes, .. Encoding.ASCII.GetBytes($"{apMd5}  {Path.GetFileName(apTarPath)}\n")]);

        var apPkg = await SamsungTarMd5Inspector.InspectAsync(SamsungOdinSlot.AP, apTarPath);
        var extractedDir = Path.Combine(_tempDir, "extracted_boot");
        var extracted = await SamsungTarMd5Inspector.ExtractSpecificPartitionsAsync(apPkg, extractedDir, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "INIT_BOOT" });
        Assert.Single(extracted);
        Assert.True(extracted.ContainsKey("INIT_BOOT"));
        Assert.Equal(stockImgBytes, await File.ReadAllBytesAsync(extracted["INIT_BOOT"]));

        var odinTarOut = Path.Combine(_tempDir, "AP_PATCHED_init_boot.tar.md5");
        var wrapped = await SamsungTarMd5Inspector.CreateSingleImageOdinTarAsync(stockPath, "init_boot.img", odinTarOut, appendMd5Footer: true);
        Assert.Equal("init_boot.img", wrapped.PartitionEntryName);
        Assert.True(wrapped.IncludesMd5Footer);

        var verifiedWrapped = await SamsungTarMd5Inspector.InspectAsync(SamsungOdinSlot.AP, odinTarOut);
        Assert.True(verifiedWrapped.HasEmbeddedMd5);
        Assert.True(verifiedWrapped.Md5Verified);
        Assert.Single(verifiedWrapped.Entries);
        Assert.Equal("INIT_BOOT", verifiedWrapped.Entries[0].PartitionName);

        var pixelGuidance = BootImageInspector.RecommendPartitionTarget(sdkInt: 35, manufacturer: "Google", supportsAbSlots: true, activeSlotSuffix: "_b", isDynamicPartitions: true);
        Assert.Equal("init_boot", pixelGuidance.RecommendedPartition);
        Assert.Contains("init_boot_b", pixelGuidance.FlashGuidanceSummary, StringComparison.Ordinal);

        var samsungGuidance = BootImageInspector.RecommendPartitionTarget(sdkInt: 34, manufacturer: "samsung", supportsAbSlots: false, activeSlotSuffix: null, isDynamicPartitions: true);
        Assert.True(samsungGuidance.IsSamsungDevice);
        Assert.Contains("Samsung Odin", samsungGuidance.FlashGuidanceSummary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SamsungBinaryPitParser_Parses0x12349876AndSupportsOfflinePitDiffAndNativeLokeValidation()
    {
        var pitBytes = new byte[28 + (2 * 132)];
        BinaryPrimitives.WriteUInt32LittleEndian(pitBytes.AsSpan(0, 4), SamsungBinaryPitParser.PitMagic);
        BinaryPrimitives.WriteInt32LittleEndian(pitBytes.AsSpan(4, 4), 2);
        WritePitEntry(pitBytes.AsSpan(28, 132), identifier: 12, blockCount: 262144, name: "BOOT", flashFile: "boot.img");
        WritePitEntry(pitBytes.AsSpan(28 + 132, 132), identifier: 13, blockCount: 131072, name: "RECOVERY", flashFile: "recovery.img");

        Assert.True(SamsungBinaryPitParser.HasValidMagic(pitBytes));
        var entries = SamsungBinaryPitParser.Parse(pitBytes);
        Assert.Equal(2, entries.Count);
        Assert.Equal("BOOT", entries[0].PartitionName);
        Assert.Equal(12, entries[0].Identifier);

        var formatted = SamsungBinaryPitParser.FormatAsText(entries);
        Assert.Contains("Partition Name: RECOVERY", formatted, StringComparison.Ordinal);

        var pitPath = Path.Combine(_tempDir, "galaxy_e3q.pit");
        await File.WriteAllBytesAsync(pitPath, pitBytes);
        var apPath = Path.Combine(_tempDir, "AP_S928BXXU4BXK2_TEST.tar");
        await File.WriteAllBytesAsync(apPath, BuildUstarTar(("boot.img", Encoding.ASCII.GetBytes("BOOT")), ("recovery.img", Encoding.ASCII.GetBytes("REC"))));

        var dlClient = new FakeSamsungDownloadClient();
        var fwRepo = new InMemoryFirmwareRepository();
        var confirm = new RecordingConfirmationService(approve: true);
        var engine = new OperationEngine(new NoOpOperationRepository(), confirm, new DeviceLockManager(), NullLogger<OperationEngine>.Instance);
        var registry = new StubDeviceRegistry(MakeOnlineAdbDevice("SAMLOKE01"));
        var odinService = new SamsungOdinService(dlClient, fwRepo, registry, engine, TimeProvider.System);

        var pitPkg = (await odinService.InspectSlotPackageAsync(SamsungOdinSlot.Pit, pitPath)).Value;
        Assert.NotNull(pitPkg.PitEntries);
        Assert.Equal(2, pitPkg.PitEntries!.Count);
        var apPkg = (await odinService.InspectSlotPackageAsync(SamsungOdinSlot.AP, apPath)).Value;

        // Offline local .pit file populates Check #7 even with capturedPitOutput: null, and NativeLokeUsb accepts Loke device without Heimdall CLI
        var lokeInfo = new SamsungDownloadDeviceInfo(true, "Native Loke USB (WinUSB ODIN/LOKE)", "VID_04E8", "Loke ready", false, null, null, DateTimeOffset.UtcNow);
        var report = await odinService.ValidateOdinPlanAsync([apPkg, pitPkg], samsungDiagnostics: null, lokeInfo, capturedPitOutput: null, SamsungOdinTransportMode.NativeLokeUsb);
        Assert.True(report.IsSuccess);
        Assert.True(report.Value.CanFlash);
        Assert.Equal(SamsungOdinTransportMode.NativeLokeUsb, report.Value.TransportMode);
        Assert.Equal(2, report.Value.PitEntryCount);
        Assert.Contains(report.Value.Checks, c => c.Index == 6 && c.Status == FirmwareCheckStatus.Pass);
        Assert.Contains(report.Value.Checks, c => c.Index == 7 && c.Status == FirmwareCheckStatus.Pass);

        static void WritePitEntry(Span<byte> slot, int identifier, uint blockCount, string name, string flashFile)
        {
            BinaryPrimitives.WriteInt32LittleEndian(slot.Slice(8, 4), identifier);
            BinaryPrimitives.WriteUInt32LittleEndian(slot.Slice(24, 4), blockCount);
            Encoding.ASCII.GetBytes(name).CopyTo(slot.Slice(36, 32));
            Encoding.ASCII.GetBytes(flashFile).CopyTo(slot.Slice(68, 32));
        }
    }

    [Fact]
    public void SamsungFirmwareSafetyParser_ExtractsSwRevBinaryBitsAndParsesPitEntries()
    {
        Assert.True(SamsungFirmwareSafetyParser.TryParseSwRevBinaryBit("S928BXXU3AXE1", out var bit3));
        Assert.Equal(3, bit3);

        Assert.True(SamsungFirmwareSafetyParser.TryParseSwRevBinaryBit("BL_S928BXXS4BX12_CL12345_REV00_user_low_ship.tar.md5", out var bit4));
        Assert.Equal(4, bit4);

        Assert.True(SamsungFirmwareSafetyParser.TryParseSwRevBinaryBit("G998BXXSAHVK1", out var bitA));
        Assert.Equal(10, bitA);
        Assert.Equal("A", SamsungFirmwareSafetyParser.FormatSwRevChar(bitA));

        Assert.True(SamsungFirmwareSafetyParser.TryParseSwRevBinaryBit("S928BXXU1", out var bit1));
        Assert.Equal(1, bit1);

        Assert.False(SamsungFirmwareSafetyParser.TryParseSwRevBinaryBit("AP_SM-S928B_TEST.tar", out _));

        const string samplePit = """
            --- Entry #0 ---
            Binary Type: 0 (AP)
            Identifier: 12
            Partition Block Count: 262144
            Partition Name: BOOT
            Flash Filename: boot.img

            --- Entry #1 ---
            Binary Type: 0 (AP)
            Identifier: 13
            Partition Block Count: 131072
            Partition Name: RECOVERY
            Flash Filename: recovery.img
            """;

        var parsed = SamsungFirmwareSafetyParser.ParsePitEntries(samplePit);
        Assert.Equal(2, parsed.Count);
        Assert.Equal("BOOT", parsed[0].PartitionName);
        Assert.Equal(12, parsed[0].Identifier);
        Assert.Equal("boot.img", parsed[0].FlashFileName);
        Assert.Equal(262144L, parsed[0].BlockSizeOrCount);
        Assert.Equal("RECOVERY", parsed[1].PartitionName);

        var winHint = SamsungFirmwareSafetyParser.BuildReadinessGuidance(isWindows: true, isMacOs: false, isLinux: false, heimdallAvailable: false, downloadDeviceDetected: false);
        Assert.Contains("Zadig", winHint, StringComparison.OrdinalIgnoreCase);

        var readyHint = SamsungFirmwareSafetyParser.BuildReadinessGuidance(isWindows: true, isMacOs: false, isLinux: false, heimdallAvailable: true, downloadDeviceDetected: true);
        Assert.Contains("Print PIT", readyHint, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SamsungOdinService_BlocksSwRevAntiRollbackDowngrade_AndEvaluatesPitPartitionDiff()
    {
        var oldBlPath = Path.Combine(_tempDir, "BL_S928BXXS2AXE1_TEST.tar");
        await File.WriteAllBytesAsync(oldBlPath, BuildUstarTar(("boot.img", Encoding.ASCII.GetBytes("BOOT-OLD"))));

        var newBlPath = Path.Combine(_tempDir, "BL_S928BXXU4BXK2_TEST.tar");
        await File.WriteAllBytesAsync(newBlPath, BuildUstarTar(("boot.img", Encoding.ASCII.GetBytes("BOOT-NEW")), ("recovery.img", Encoding.ASCII.GetBytes("REC-NEW"))));

        var dlClient = new FakeSamsungDownloadClient { OverrideBootloaderVersion = "S928BXXU3AXE1" };
        var fwRepo = new InMemoryFirmwareRepository();
        var confirm = new RecordingConfirmationService(approve: true);
        var engine = new OperationEngine(new NoOpOperationRepository(), confirm, new DeviceLockManager(), NullLogger<OperationEngine>.Instance);
        var registry = new StubDeviceRegistry(MakeOnlineAdbDevice("SAM928REV"));
        var odinService = new SamsungOdinService(dlClient, fwRepo, registry, engine, TimeProvider.System);

        var diag = (await odinService.ReadSamsungDiagnosticsAsync("SAM928REV")).Value;
        var dlInfo = (await odinService.DetectDownloadModeDeviceAsync()).Value;
        var oldPkg = (await odinService.InspectSlotPackageAsync(SamsungOdinSlot.BL, oldBlPath)).Value;
        Assert.Equal(2, oldPkg.SwRevBinary);

        const string matchingPit = """
            --- Entry #0 ---
            Identifier: 10
            Partition Name: BOOT
            Flash Filename: boot.img
            --- Entry #1 ---
            Identifier: 11
            Partition Name: RECOVERY
            Flash Filename: recovery.img
            """;

        // Downgrade U2 < U3 MUST hard-block even when PIT matches
        var blockedReport = await odinService.ValidateOdinPlanAsync([oldPkg], diag, dlInfo, matchingPit);
        Assert.True(blockedReport.IsSuccess);
        Assert.False(blockedReport.Value.CanFlash);
        Assert.Equal(3, blockedReport.Value.DeviceSwRevBinary);
        Assert.Equal(2, blockedReport.Value.PackageMinSwRevBinary);
        Assert.Contains(blockedReport.Value.Checks, c => c.Index == 5 && c.Status == FirmwareCheckStatus.Block && c.Detail.Contains("anti-rollback", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(blockedReport.Value.Checks, c => c.Index == 7 && c.Status == FirmwareCheckStatus.Pass);

        var blockedFlash = await odinService.FlashOdinPackagesAsync([oldPkg], diag, noReboot: false, isAdvancedMode: true);
        Assert.False(blockedFlash.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, blockedFlash.Error.Code);

        // Upgrade U4 >= U3 passes SW REV check; mismatched PIT hard-blocks Check #7
        var newPkg = (await odinService.InspectSlotPackageAsync(SamsungOdinSlot.BL, newBlPath)).Value;
        Assert.Equal(4, newPkg.SwRevBinary);

        const string wrongDevicePit = """
            --- Entry #0 ---
            Identifier: 99
            Partition Name: VENDOR_UNKNOWN
            Flash Filename: vendor_unknown.img
            """;
        var pitMismatch = await odinService.ValidateOdinPlanAsync([newPkg], diag, dlInfo, wrongDevicePit);
        Assert.True(pitMismatch.IsSuccess);
        Assert.False(pitMismatch.Value.CanFlash);
        Assert.Contains(pitMismatch.Value.Checks, c => c.Index == 5 && c.Status == FirmwareCheckStatus.Pass);
        Assert.Contains(pitMismatch.Value.Checks, c => c.Index == 7 && c.Status == FirmwareCheckStatus.Block);

        // Upgrade + matching PIT -> Ready!
        var okReport = await odinService.ValidateOdinPlanAsync([newPkg], diag, dlInfo, matchingPit);
        Assert.True(okReport.IsSuccess);
        Assert.True(okReport.Value.CanFlash);
        Assert.Equal(2, okReport.Value.PitEntryCount);
    }

    [Fact]
    public async Task SamsungOdinService_BlocksSmLessModelMismatchParsesCarrierSwRevAndEnforcesPitOnFlash()
    {
        // Carrier/Multi-CSC build IDs (CSC OXM, US carrier OYN/SQU) extract SW REV bit accurately
        Assert.True(SamsungFirmwareSafetyParser.TryParseSwRevBinaryBit("CSC_OXM_S928BOXM3AXE1_MQB.tar.md5", out var oxmBit));
        Assert.Equal(3, oxmBit);
        Assert.True(SamsungFirmwareSafetyParser.TryParseSwRevBinaryBit("HOME_CSC_OYN_S928UOYN4BXK2_CL.tar.md5", out var oynBit));
        Assert.Equal(4, oynBit);
        Assert.True(SamsungFirmwareSafetyParser.TryParseSwRevBinaryBit("CP_G998USQS6HVK1_CL.tar", out var sqsBit));
        Assert.Equal(6, sqsBit);

        // SM-less filename for wrong model (A546E on SM-S928B) MUST block Check #5
        var wrongModelApPath = Path.Combine(_tempDir, "AP_A546EXXU2AXE1_TEST.tar");
        await File.WriteAllBytesAsync(wrongModelApPath, BuildUstarTar(("boot.img", Encoding.ASCII.GetBytes("BOOT-A54"))));

        var dlClient = new FakeSamsungDownloadClient { OverrideBootloaderVersion = "S928BXXU3AXE1" };
        var fwRepo = new InMemoryFirmwareRepository();
        var confirm = new RecordingConfirmationService(approve: true);
        var engine = new OperationEngine(new NoOpOperationRepository(), confirm, new DeviceLockManager(), NullLogger<OperationEngine>.Instance);
        var registry = new StubDeviceRegistry(MakeOnlineAdbDevice("SAM928MODEL"));
        var odinService = new SamsungOdinService(dlClient, fwRepo, registry, engine, TimeProvider.System);

        var diag = (await odinService.ReadSamsungDiagnosticsAsync("SAM928MODEL")).Value;
        var dlInfo = (await odinService.DetectDownloadModeDeviceAsync()).Value;
        var wrongModelPkg = (await odinService.InspectSlotPackageAsync(SamsungOdinSlot.AP, wrongModelApPath)).Value;

        var mismatchReport = await odinService.ValidateOdinPlanAsync([wrongModelPkg], diag, dlInfo);
        Assert.True(mismatchReport.IsSuccess);
        Assert.False(mismatchReport.Value.CanFlash);
        Assert.Contains(mismatchReport.Value.Checks, c => c.Index == 5 && c.Status == FirmwareCheckStatus.Block && c.Detail.Contains("A546E", StringComparison.OrdinalIgnoreCase));

        // FlashOdinPackagesAsync with matching model + live mismatched PIT must block via carried-through OR live PIT
        var rightModelApPath = Path.Combine(_tempDir, "AP_S928BXXU4BXK2_TEST.tar");
        await File.WriteAllBytesAsync(rightModelApPath, BuildUstarTar(("boot.img", Encoding.ASCII.GetBytes("BOOT-S24"))));
        var rightPkg = (await odinService.InspectSlotPackageAsync(SamsungOdinSlot.AP, rightModelApPath)).Value;

        const string mismatchedPit = """
            --- Entry #0 ---
            Identifier: 99
            Partition Name: VENDOR_OTHER
            Flash Filename: vendor_other.img
            """;

        var blockedByCapturedPit = await odinService.FlashOdinPackagesAsync(
            [rightPkg],
            diag,
            noReboot: true,
            isAdvancedMode: true,
            SamsungOdinTransportMode.Auto,
            mismatchedPit,
            progress: null);
        Assert.False(blockedByCapturedPit.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, blockedByCapturedPit.Error.Code);

        // Even with capturedPitOutput: null, FlashOdinPackagesAsync queries live PIT when download device is connected
        dlClient.OverridePitOutput = mismatchedPit;
        var blockedByLivePit = await odinService.FlashOdinPackagesAsync(
            [rightPkg],
            diag,
            noReboot: true,
            isAdvancedMode: true,
            SamsungOdinTransportMode.Auto,
            progress: null);
        Assert.False(blockedByLivePit.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, blockedByLivePit.Error.Code);
        Assert.Empty(dlClient.LastFlashedPartitions);
    }

    [Fact]
    public void Lz4FrameDecoder_VerifiesHeaderBlockAndContentXxHash32Checksums()
    {
        var payload = Encoding.ASCII.GetBytes("SAMSUNG-ODIN-LZ4-CHECKSUMS-VERIFY");
        var validWithAllChecksums = BuildUncompressedOrSimpleLz4Frame(
            payload,
            includeSkippableFrame: false,
            includeBlockChecksum: true,
            includeContentChecksum: true);

        using (var src = new MemoryStream(validWithAllChecksums))
        using (var dst = new MemoryStream())
        {
            Lz4FrameDecoder.DecompressStream(src, dst, maxOutputBytes: 1024 * 1024);
            Assert.Equal(payload, dst.ToArray());
        }

        // Corrupt Header Checksum byte (index 6) -> rejected
        var badHc = (byte[])validWithAllChecksums.Clone();
        badHc[6] ^= 0xFF;
        Assert.Throws<InvalidDataException>(() => Lz4FrameDecoder.DecompressStream(new MemoryStream(badHc), new MemoryStream(), 1024 * 1024));

        // Corrupt Content Checksum (last 4 bytes) -> rejected
        var badContent = (byte[])validWithAllChecksums.Clone();
        badContent[^1] ^= 0xFF;
        Assert.Throws<InvalidDataException>(() => Lz4FrameDecoder.DecompressStream(new MemoryStream(badContent), new MemoryStream(), 1024 * 1024));
    }

    private static AndroidDevice MakeOnlineAdbDevice(string serial) => new()
    {
        Serial = serial,
        Engine = DeviceEngine.Adb,
        Status = DeviceStatus.Online,
        Mode = DeviceMode.System,
        ConnectionType = ConnectionType.Usb,
        RawState = "device",
    };

    private static byte[] BuildUncompressedOrSimpleLz4Frame(
        byte[] payload,
        bool includeSkippableFrame,
        bool includeBlockChecksum = false,
        bool includeContentChecksum = false)
    {
        using var ms = new MemoryStream();
        Span<byte> buf4 = stackalloc byte[4];

        if (includeSkippableFrame)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buf4, 0x184D2A50u);
            ms.Write(buf4);
            BinaryPrimitives.WriteUInt32LittleEndian(buf4, 2);
            ms.Write(buf4);
            ms.Write([0xAA, 0xBB]);
        }

        byte flg = 0x60; // ver=01, B.Indep=1
        if (includeBlockChecksum) flg |= 0x10;
        if (includeContentChecksum) flg |= 0x04;
        const byte bd = 0x40; // 64KB
        var hc = (byte)((Lz4FrameDecoder.ComputeXxHash32([flg, bd]) >> 8) & 0xFF);

        BinaryPrimitives.WriteUInt32LittleEndian(buf4, 0x184D2204u);
        ms.Write(buf4);
        ms.WriteByte(flg);
        ms.WriteByte(bd);
        ms.WriteByte(hc);

        // Uncompressed block (bit 31 set)
        BinaryPrimitives.WriteUInt32LittleEndian(buf4, 0x8000_0000u | (uint)payload.Length);
        ms.Write(buf4);
        ms.Write(payload);
        if (includeBlockChecksum)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buf4, Lz4FrameDecoder.ComputeXxHash32(payload));
            ms.Write(buf4);
        }

        // EndMark
        BinaryPrimitives.WriteUInt32LittleEndian(buf4, 0u);
        ms.Write(buf4);

        if (includeContentChecksum)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buf4, Lz4FrameDecoder.ComputeXxHash32(payload));
            ms.Write(buf4);
        }

        return ms.ToArray();
    }

    private static byte[] BuildUstarTar(params (string Name, byte[] Data)[] entries)
    {
        using var ms = new MemoryStream();
        foreach (var (name, data) in entries)
        {
            var header = new byte[512];
            Encoding.ASCII.GetBytes(name).CopyTo(header, 0);
            Encoding.ASCII.GetBytes("0000644\0").CopyTo(header, 100);
            Encoding.ASCII.GetBytes("0000000\0").CopyTo(header, 108);
            Encoding.ASCII.GetBytes("0000000\0").CopyTo(header, 116);
            Encoding.ASCII.GetBytes(Convert.ToString(data.Length, 8).PadLeft(11, '0') + "\0").CopyTo(header, 124);
            Encoding.ASCII.GetBytes("00000000000\0").CopyTo(header, 136);
            for (var i = 148; i < 156; i++) header[i] = (byte)' ';
            header[156] = (byte)'0';
            Encoding.ASCII.GetBytes("ustar\0").CopyTo(header, 257);
            Encoding.ASCII.GetBytes("00").CopyTo(header, 263);

            var checksum = header.Sum(b => (int)b);
            Encoding.ASCII.GetBytes(Convert.ToString(checksum, 8).PadLeft(6, '0') + "\0 ").CopyTo(header, 148);
            ms.Write(header);
            ms.Write(data);
            var pad = (512 - (data.Length % 512)) % 512;
            if (pad > 0) ms.Write(new byte[pad]);
        }

        ms.Write(new byte[1024]); // end-of-archive zero blocks
        return ms.ToArray();
    }

    private sealed class StubDeviceRegistry(AndroidDevice device) : IDeviceRegistry
    {
        private IReadOnlyList<AndroidDevice> _devices = [device];
        public IReadOnlyList<AndroidDevice> Devices => _devices;
        public AndroidDevice? SelectedDevice => _devices.FirstOrDefault();
        public ConnectionState ConnectionState => new() { AdbTool = new ToolInfo { Kind = ToolKind.Adb, Status = ToolStatus.Available, Path = "adb" } };
        public IReadOnlyList<DeviceSession> Sessions => [];
        public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices => [];
        public event EventHandler? StateChanged;
        public void SetDevices(IReadOnlyList<AndroidDevice> devices)
        {
            _devices = devices;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
        public void SelectDevice(string? serial) { }
        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<AndroidDevice>>.Success(Devices));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
    }

    private sealed class RecordingConfirmationService(bool approve) : IConfirmationService
    {
        public bool Approve { get; set; } = approve;
        public List<ConfirmationRequest> Requests { get; } = [];
        public Task<bool> ConfirmAsync(ConfirmationRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(Approve);
        }
    }

    private sealed class NoOpOperationRepository : IOperationRepository
    {
        public Task SaveAsync(OperationRecord operation, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<OperationRecord>> GetRecentAsync(int limit, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<OperationRecord>>([]);
        public Task<OperationRecord?> GetAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<OperationRecord?>(null);
        public Task<int> MarkInterruptedAsync(DateTimeOffset now, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<int> DeleteAllAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
    }

    private sealed class InMemoryFirmwareRepository : IFirmwareRepository
    {
        public List<FirmwareHistoryEntry> History { get; } = [];
        public Task<IReadOnlyList<FirmwarePackageRecord>> GetAllPackagesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<FirmwarePackageRecord>>([]);
        public Task<FirmwarePackageRecord?> GetPackageByIdAsync(string packageId, CancellationToken cancellationToken = default) => Task.FromResult<FirmwarePackageRecord?>(null);
        public Task UpsertPackageAsync(FirmwarePackageRecord record, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeletePackageAsync(string packageId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RecordHistoryAsync(FirmwareHistoryEntry entry, CancellationToken cancellationToken = default) { History.Add(entry); return Task.CompletedTask; }
        public Task<IReadOnlyList<FirmwareHistoryEntry>> GetHistoryAsync(string? packageId = null, int limit = 100, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<FirmwareHistoryEntry>>(History);
    }

    private sealed class FakeRootMaintenanceClient : IRootMaintenanceClient
    {
        public byte[] SharedPrefBytes { get; set; } = [];
        public Result<IReadOnlyList<RootModuleInfo>>? ListModulesOverride { get; set; }
        public Task<Result<RootCapabilities>> ProbeNonIntrusiveAsync(DeviceSerial serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<RootCapabilities>.Success(new RootCapabilities(serial.Value, true, false, RootProvider.Magisk, "/debug_ramdisk/su", null, "Enforcing", null, DateTimeOffset.UtcNow)));

        public Task<Result<RootCapabilities>> VerifySuIdAsync(DeviceSerial serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<RootCapabilities>.Success(new RootCapabilities(serial.Value, true, true, RootProvider.Magisk, "/debug_ramdisk/su", "28.1", "Enforcing", "uid=0(root)", DateTimeOffset.UtcNow)));

        public Task<Result<IReadOnlyList<RootModuleInfo>>> ListModulesAsync(DeviceSerial serial, string? suBinaryPath = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(ListModulesOverride ?? Result<IReadOnlyList<RootModuleInfo>>.Success([new RootModuleInfo("zygisk_lsposed", "LSPosed", "v1.9.2", "LSPosed", "Framework", true, false, false, "/data/adb/modules/zygisk_lsposed")]));

        public Task<Result> SetModuleEnabledAsync(DeviceSerial serial, string moduleId, bool enabled, string? suBinaryPath = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());

        public Task<Result> SetModulePendingRemoveAsync(DeviceSerial serial, string moduleId, bool pendingRemove, string? suBinaryPath = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());

        public Task<Result<string>> InstallModuleZipAsync(DeviceSerial serial, string localZipPath, RootProvider providerHint, string? suBinaryPath = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<string>.Success("Installed"));

        public Task<Result<RootPartitionDumpResult>> ExtractPartitionImageAsync(DeviceSerial serial, RootPartitionTarget target, string localDestinationDirectory, string? suBinaryPath = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<RootPartitionDumpResult>.Success(new RootPartitionDumpResult(serial.Value, target, "init_boot_a", "/dev/block/by-name/init_boot_a", Path.Combine(localDestinationDirectory, "init_boot_a.img"), 1024, new string('a', 64), DateTimeOffset.UtcNow)));

        public Task<Result<RootAppBackupResult>> BackupAppAndPrivateDataAsync(DeviceSerial serial, AndroidPackageName packageName, string localDestinationRootDirectory, string? suBinaryPath = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<RootAppBackupResult>.Success(new RootAppBackupResult(serial.Value, packageName.Value, Path.Combine(localDestinationRootDirectory, "rootapp"), null, "data.tar", "root-app-manifest.json", 4096, new string('b', 64), 10234, DateTimeOffset.UtcNow)));

        public Task<Result<RootAppRestoreResult>> RestoreAppAndPrivateDataAsync(DeviceSerial serial, string backupDirectory, bool restoreApk, string? suBinaryPath = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<RootAppRestoreResult>.Success(new RootAppRestoreResult(serial.Value, "com.example.app", backupDirectory, restoreApk, true, "chown -R 10234:10234", "restorecon -R completed", DateTimeOffset.UtcNow)));

        public Task<Result<IReadOnlyList<AdbSyncEntry>>> ListRootDirectoryAsync(DeviceSerial serial, RemotePath path, string? suBinaryPath = null, CancellationToken cancellationToken = default)
        {
            if (path.Value.EndsWith("/shared_prefs", StringComparison.Ordinal))
            {
                return Task.FromResult(Result<IReadOnlyList<AdbSyncEntry>>.Success([
                    new AdbSyncEntry { Name = "app_prefs.xml", FullPath = path.Value + "/app_prefs.xml", Mode = 0x81A4, Size = SharedPrefBytes.Length },
                ]));
            }

            if (path.Value.EndsWith("/databases", StringComparison.Ordinal))
            {
                return Task.FromResult(Result<IReadOnlyList<AdbSyncEntry>>.Success([
                    new AdbSyncEntry { Name = "cache.db", FullPath = path.Value + "/cache.db", Mode = 0x81A4, Size = 4096 },
                    new AdbSyncEntry { Name = "cache.db-wal", FullPath = path.Value + "/cache.db-wal", Mode = 0x81A4, Size = 1024 },
                ]));
            }

            return Task.FromResult(Result<IReadOnlyList<AdbSyncEntry>>.Success([]));
        }

        public Task<Result<byte[]>> ReadRootFileBytesAsync(DeviceSerial serial, RemotePath path, int maxBytes, string? suBinaryPath = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<byte[]>.Success(SharedPrefBytes));

        public Task<Result> RootCreateDirectoryAsync(DeviceSerial serial, RemotePath path, string? suBinaryPath = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());

        public Task<Result> RootRenameAsync(DeviceSerial serial, RemotePath sourcePath, RemotePath destinationPath, string? suBinaryPath = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());

        public Task<Result> RootDeleteAsync(DeviceSerial serial, RemotePath path, bool recursive, string? suBinaryPath = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());

        public Task<Result<string>> CaptureKernelDmesgAsync(DeviceSerial serial, string? suBinaryPath = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<string>.Success("[0.123] serial=PIX9ROOT user=secret@example.com init ok\n"));

        public Task<Result<RootSecurityDiagnostics>> InspectSecurityAndBootDiagnosticsAsync(DeviceSerial serial, string? suBinaryPath = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<RootSecurityDiagnostics>.Success(RootSecurityDiagnosticsParser.Parse(
                serial.Value,
                RootProvider.Magisk,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["ro.boot.verifiedbootstate"] = "orange",
                    ["ro.boot.vbmeta.device_state"] = "unlocked",
                    ["ro.boot.flash.locked"] = "0",
                    ["ro.boot.veritymode"] = "enforcing",
                    ["ro.build.ab_update"] = "true",
                    ["ro.boot.slot_suffix"] = "_a",
                    ["ro.boot.dynamic_partitions"] = "true",
                },
                suBinaryPath is not null ? "zygisk|1\ndenylist|1\n" : null,
                suBinaryPath is not null ? "Denylist is enforced\n" : null,
                suBinaryPath is not null ? "com.example.bank|com.example.bank\ncom.example.wallet\n" : null,
                suBinaryPath is not null ? "0\n" : null,
                null,
                usedRootPrivileges: suBinaryPath is not null,
                DateTimeOffset.UtcNow)));
    }

    private sealed class FakeSamsungDownloadClient : ISamsungDownloadFlashClient
    {
        public string OverrideBootloaderVersion { get; set; } = "S928BXXU1";
        public string OverridePitOutput { get; set; } = "PIT Entries: BOOT, RECOVERY, SUPER";
        public Dictionary<string, string> LastFlashedPartitions { get; private set; } = [];
        public bool LastNoReboot { get; private set; }

        public Task<Result<SamsungDeviceDiagnostics>> ReadSamsungAdbDiagnosticsAsync(DeviceSerial serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<SamsungDeviceDiagnostics>.Success(new SamsungDeviceDiagnostics(serial.Value, "SM-S928B", "e3qxxx", "EUX", OverrideBootloaderVersion, "S928BXXU1MOD", OverrideBootloaderVersion, 0, "EUX", true, DateTimeOffset.UtcNow)));

        public Task<Result> RebootToDownloadModeAsync(DeviceSerial serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());

        public Task<Result<SamsungDownloadDeviceInfo>> DetectDownloadModeDeviceAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<SamsungDownloadDeviceInfo>.Success(new SamsungDownloadDeviceInfo(true, "Heimdall Detect", "VID_04E8", "Samsung Download Mode detected", true, "2.1.0", "/usr/bin/heimdall", DateTimeOffset.UtcNow)));

        public Task<Result<string>> ReadPitAsync(string? outputPitPath = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<string>.Success(OverridePitOutput));

        public Task<Result<string>> FlashOdinPartitionsAsync(IReadOnlyDictionary<string, string> partitionImagePaths, string? pitPath = null, bool noReboot = false, CancellationToken cancellationToken = default) =>
            FlashOdinPartitionsAsync(partitionImagePaths, pitPath, noReboot, SamsungOdinTransportMode.Auto, progress: null, cancellationToken);

        public Task<Result<string>> FlashOdinPartitionsAsync(
            IReadOnlyDictionary<string, string> partitionImagePaths,
            string? pitPath,
            bool noReboot,
            SamsungOdinTransportMode transportMode,
            IProgress<SamsungFlashProgress>? progress,
            CancellationToken cancellationToken = default)
        {
            LastFlashedPartitions = new Dictionary<string, string>(partitionImagePaths, StringComparer.OrdinalIgnoreCase);
            LastNoReboot = noReboot;
            progress?.Report(new SamsungFlashProgress(50, 100, "BOOT", 50.0, "Flashing BOOT (50%)"));
            progress?.Report(new SamsungFlashProgress(100, 100, "BOOT", 100.0, "Flashing BOOT (100%)"));
            return Task.FromResult(Result<string>.Success("Heimdall flash succeeded"));
        }
    }
}
