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

public sealed class FileManagerServiceTests
{
    [Fact]
    public async Task DiscoverStorageRoots_DistinguishesAccessibleExternalReadOnlyAndRestrictedRoots()
    {
        var (service, _, _, _, _) = BuildHarness(confirmOutcome: true);

        var normalRoots = await service.DiscoverStorageRootsAsync("DEV001", includeAdvancedRoots: false);
        Assert.True(normalRoots.IsSuccess);
        Assert.Equal(2, normalRoots.Value.Count);

        var internalRoot = normalRoots.Value.Single(r => r.Kind == StorageRootKind.InternalShared);
        Assert.Equal(PathAccessState.Accessible, internalRoot.AccessState);
        Assert.Equal("/storage/emulated/0", internalRoot.Path.Value);

        var sdRoot = normalRoots.Value.Single(r => r.Kind == StorageRootKind.ExternalRemovable);
        Assert.Equal(PathAccessState.Accessible, sdRoot.AccessState);
        Assert.Equal("/storage/1A2B-3C4D", sdRoot.Path.Value);
        Assert.Contains("4 GiB", sdRoot.Notes ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // Advanced mode surfaces '/' as ReadOnly (NOT universally accessible!) and '/data/data' as Restricted.
        var advRoots = await service.DiscoverStorageRootsAsync("DEV001", includeAdvancedRoots: true);
        Assert.True(advRoots.IsSuccess);
        Assert.Equal(4, advRoots.Value.Count);
        Assert.Equal(PathAccessState.ReadOnly, advRoots.Value.Single(r => r.Kind == StorageRootKind.SystemRoot).AccessState);
        Assert.Equal(PathAccessState.Restricted, advRoots.Value.Single(r => r.Kind == StorageRootKind.AppSandbox).AccessState);

        // Fastboot / non-system device rejected cleanly.
        var fbRes = await service.DiscoverStorageRootsAsync("FB001");
        Assert.False(fbRes.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, fbRes.Error.Code);
    }

    [Fact]
    public async Task ListDirectory_UsesAdbSyncAndReportsScopedStorageAndRestrictedStates()
    {
        var (service, _, _, _, _) = BuildHarness(confirmOutcome: true);

        // 1. Accessible shared storage directory
        var dlRes = await service.ListDirectoryAsync("DEV001", RemotePath.Create("/storage/emulated/0/Download"));
        Assert.True(dlRes.IsSuccess);
        Assert.Equal(PathAccessState.Accessible, dlRes.Value.Capability.AccessState);
        Assert.True(dlRes.Value.Capability.CanBrowse);
        Assert.True(dlRes.Value.Capability.CanUpload);
        Assert.Equal(2, dlRes.Value.Entries.Count);
        Assert.True(dlRes.Value.Entries[0].IsDirectory); // directories sorted first

        // 2. Scoped storage path flagged clearly
        var androidData = await service.ListDirectoryAsync("DEV001", RemotePath.Create("/storage/emulated/0/Android/data"));
        Assert.True(androidData.IsSuccess);
        Assert.True(androidData.Value.Capability.IsScopedStoragePath);
        Assert.Contains("scoped-storage", androidData.Value.Capability.RestrictionNotice ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // 3. Restricted /data/data (EACCES) returns Restricted capability without crashing
        var dataData = await service.ListDirectoryAsync("DEV001", RemotePath.Create("/data/data"));
        Assert.True(dataData.IsSuccess);
        Assert.Equal(PathAccessState.Restricted, dataData.Value.Capability.AccessState);
        Assert.False(dataData.Value.Capability.CanBrowse);
        Assert.False(dataData.Value.Capability.CanUpload);
        Assert.Empty(dataData.Value.Entries);

        // 4. Read-only /system directory disables mutations
        var sys = await service.ListDirectoryAsync("DEV001", RemotePath.Create("/system"));
        Assert.True(sys.IsSuccess);
        Assert.Equal(PathAccessState.ReadOnly, sys.Value.Capability.AccessState);
        Assert.True(sys.Value.Capability.CanBrowse);
        Assert.False(sys.Value.Capability.CanDelete);
        Assert.False(sys.Value.Capability.CanCreateDirectory);
    }

    [Fact]
    public async Task Mutations_RouteThroughOperationEngine_GateDeletionAndNeverRecurseThroughSymlinks()
    {
        var (service, sync, mutation, opRepo, confirm) = BuildHarness(confirmOutcome: true);

        // 1. Create folder -> succeeds and verifies via Sync Stat
        var (mkRec, mkRes) = await service.CreateDirectoryAsync("DEV001", RemotePath.Create("/storage/emulated/0/Download"), "Reports");
        Assert.True(mkRes.IsSuccess);
        Assert.Equal(OperationState.Completed, mkRec.State);
        Assert.Equal("/storage/emulated/0/Download/Reports", mkRes.Value.Value);

        // 2. Rename folder -> succeeds and verifies via Sync Stat
        var (rnRec, rnRes) = await service.RenameAsync("DEV001", mkRes.Value, "Reports_2026");
        Assert.True(rnRes.IsSuccess);
        Assert.Equal(OperationState.Completed, rnRec.State);
        Assert.Equal("/storage/emulated/0/Download/Reports_2026", rnRes.Value.Value);

        // 3. Delete on a read-only mount or protected root is blocked during ValidateAsync BEFORE confirmation!
        var (roRec, roRes) = await service.DeleteAsync("DEV001", [RemotePath.Create("/system/build.prop")]);
        Assert.False(roRes.IsSuccess);
        Assert.Equal(ErrorCode.PermissionDenied, roRes.Error.Code);
        Assert.Equal(0, confirm.CallCount);

        var (protRec, protRes) = await service.DeleteAsync("DEV001", [RemotePath.Create("/storage/emulated/0")]);
        Assert.False(protRes.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, protRes.Error.Code);
        Assert.Equal(0, confirm.CallCount);

        // 4. Delete declined by user -> Cancelled without touching device!
        confirm.ShouldConfirm = false;
        var (declinedRec, declinedRes) = await service.DeleteAsync("DEV001", [rnRes.Value]);
        Assert.False(declinedRes.IsSuccess);
        Assert.Equal(ErrorCode.ConfirmationDeclined, declinedRes.Error.Code);
        Assert.Equal(OperationState.Cancelled, declinedRec.State);
        Assert.Equal(1, confirm.CallCount);
        Assert.Empty(mutation.DeletedFiles);
        Assert.Empty(mutation.DeletedDirectories);

        // 5. Delete symlink pointing to a directory -> MUST invoke DeleteFileAsync (rm -f), NOT DeleteDirectoryAsync (rm -rf)!
        confirm.ShouldConfirm = true;
        var symlinkPath = RemotePath.Create("/storage/emulated/0/Download/link_to_dir");
        sync.Entries[symlinkPath.Value] = new AdbSyncEntry
        {
            Name = "link_to_dir",
            FullPath = symlinkPath.Value,
            Mode = AdbSyncEntry.SymlinkMode | 0x1FFu,
            IsProtocolV2 = true,
        };

        var (delRec, delRes) = await service.DeleteAsync("DEV001", [symlinkPath, rnRes.Value]);
        Assert.True(delRes.IsSuccess);
        Assert.Equal(2, delRes.Value);
        Assert.Equal(OperationState.Completed, delRec.State);
        Assert.Contains(symlinkPath.Value, mutation.DeletedFiles);
        Assert.DoesNotContain(symlinkPath.Value, mutation.DeletedDirectories);
        Assert.Contains(rnRes.Value.Value, mutation.DeletedDirectories);
        Assert.True(opRepo.SavedIds.Count >= 4);

        // 6. Verify RenameAsync fails VerificationFailed if 'mv -n' returned 0 without actually moving source!
        var raceSrc = RemotePath.Create("/storage/emulated/0/Download/race_src.txt");
        var raceDst = RemotePath.Create("/storage/emulated/0/Download/race_dst.txt");
        sync.Entries[raceSrc.Value] = new AdbSyncEntry { Name = "race_src.txt", FullPath = raceSrc.Value, Mode = AdbSyncEntry.RegularFileMode | 0x1A4u, IsProtocolV2 = true };
        mutation.SimulateSilentNoClobberSkip = true;
        var (raceRec, raceRes) = await service.RenameAsync("DEV001", raceSrc, "race_dst.txt");
        Assert.False(raceRes.IsSuccess);
        Assert.Equal(ErrorCode.VerificationFailed, raceRes.Error.Code);
        Assert.Equal(OperationState.Failed, raceRec.State);
    }

    [Fact]
    public async Task ListDirectory_SilentZeroPacketAdbdDenial_ReportsRestrictedAndBlocksMutations()
    {
        var (service, sync, mutation, _, _) = BuildHarness(confirmOutcome: true);

        // Model real Android 13 S20 FE behavior: /data is rw f2fs, STA2 succeeds (Errno=0) on /data/data & /data/system,
        // and LIS2 emits zero packets (SawAnyRawEntry=false) because adbd's opendir() hit EACCES/SELinux.
        mutation.ExtraMounts.Add(new StorageMountInfo
        {
            Device = "/dev/block/sda",
            MountPoint = "/data",
            FilesystemType = "f2fs",
            Options = new HashSet<string>(["rw", "seclabel", "nosuid", "nodev"]),
        });

        sync.Entries["/data/data"] = new() { Name = "data", FullPath = "/data/data", Mode = AdbSyncEntry.DirectoryMode | 0x1F9u, Errno = 0, IsProtocolV2 = true };
        sync.Entries["/data/system"] = new() { Name = "system", FullPath = "/data/system", Mode = AdbSyncEntry.DirectoryMode | 0x1FDu, Errno = 0, IsProtocolV2 = true };
        sync.Entries["/data/local/tmp/empty"] = new() { Name = "empty", FullPath = "/data/local/tmp/empty", Mode = AdbSyncEntry.DirectoryMode | 0x1F9u, Errno = 0, IsProtocolV2 = true };
        sync.Entries["/storage/emulated/0/EmptyUserFolder"] = new() { Name = "EmptyUserFolder", FullPath = "/storage/emulated/0/EmptyUserFolder", Mode = AdbSyncEntry.DirectoryMode | 0x1F8u, Errno = 0, IsProtocolV2 = true };

        sync.RawPacketOverrides["/data/data"] = false;
        sync.RawPacketOverrides["/data/system"] = false;
        sync.RawPacketOverrides["/data/local/tmp/empty"] = true;        // f2fs empty dir emits "." and ".."
        sync.RawPacketOverrides["/storage/emulated/0/EmptyUserFolder"] = false; // Android 13 FUSE omits "." and ".."

        // 1. /data/data must be Restricted (not Accessible) with accurate sandbox notice and zero mutation capabilities.
        var dataData = await service.ListDirectoryAsync("DEV001", RemotePath.Create("/data/data"));
        Assert.True(dataData.IsSuccess);
        Assert.Equal(PathAccessState.Restricted, dataData.Value.Capability.AccessState);
        Assert.False(dataData.Value.Capability.CanBrowse);
        Assert.False(dataData.Value.Capability.CanUpload);
        Assert.False(dataData.Value.Capability.CanCreateDirectory);
        Assert.False(dataData.Value.Capability.CanDelete);
        Assert.Contains("sandbox", dataData.Value.Capability.RestrictionNotice ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // 2. /data/system must be Restricted (not Accessible empty!) with all mutation capabilities disabled.
        var dataSystem = await service.ListDirectoryAsync("DEV001", RemotePath.Create("/data/system"));
        Assert.True(dataSystem.IsSuccess);
        Assert.Equal(PathAccessState.Restricted, dataSystem.Value.Capability.AccessState);
        Assert.False(dataSystem.Value.Capability.CanBrowse);
        Assert.False(dataSystem.Value.Capability.CanUpload);
        Assert.False(dataSystem.Value.Capability.CanCreateDirectory);
        Assert.False(dataSystem.Value.Capability.CanRename);
        Assert.False(dataSystem.Value.Capability.CanDelete);

        // 3. Genuinely empty readable directories remain Accessible (both f2fs with "."/".." and FUSE without "."/"..").
        var emptyPosix = await service.ListDirectoryAsync("DEV001", RemotePath.Create("/data/local/tmp/empty"));
        Assert.True(emptyPosix.IsSuccess);
        Assert.Equal(PathAccessState.Accessible, emptyPosix.Value.Capability.AccessState);
        Assert.Empty(emptyPosix.Value.Entries);
        Assert.True(emptyPosix.Value.Capability.CanUpload);

        var emptyFuse = await service.ListDirectoryAsync("DEV001", RemotePath.Create("/storage/emulated/0/EmptyUserFolder"));
        Assert.True(emptyFuse.IsSuccess);
        Assert.Equal(PathAccessState.Accessible, emptyFuse.Value.Capability.AccessState);
        Assert.Empty(emptyFuse.Value.Entries);
        Assert.True(emptyFuse.Value.Capability.CanUpload);

        // 4. Inaccessible directories MUST NEVER be treated as safe to modify or delete.
        var (_, mkDeny) = await service.CreateDirectoryAsync("DEV001", RemotePath.Create("/data/system"), "probe");
        Assert.False(mkDeny.IsSuccess);
        Assert.Equal(ErrorCode.PermissionDenied, mkDeny.Error.Code);

        var (_, delSysDeny) = await service.DeleteAsync("DEV001", [RemotePath.Create("/data/system")]);
        Assert.False(delSysDeny.IsSuccess);
        Assert.Equal(ErrorCode.PermissionDenied, delSysDeny.Error.Code);

        var (_, delSandboxRootDeny) = await service.DeleteAsync("DEV001", [RemotePath.Create("/data/data")]);
        Assert.False(delSandboxRootDeny.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, delSandboxRootDeny.Error.Code);

        var (_, delSandboxChildDeny) = await service.DeleteAsync("DEV001", [RemotePath.Create("/data/data/com.example.app")]);
        Assert.False(delSandboxChildDeny.IsSuccess);
        Assert.Equal(ErrorCode.PermissionDenied, delSandboxChildDeny.Error.Code);

        // 5. FUSE-backed scoped-storage directory with zero packets is classified honestly as Indeterminate (Unverified)
        //    rather than claiming Restricted OR authorizing mutations!
        sync.Entries["/storage/emulated/0/Android/data/com.example.empty"] = new()
        {
            Name = "com.example.empty",
            FullPath = "/storage/emulated/0/Android/data/com.example.empty",
            Mode = AdbSyncEntry.DirectoryMode | 0x1F8u,
            Errno = 0,
            IsProtocolV2 = true,
        };
        sync.RawPacketOverrides["/storage/emulated/0/Android/data/com.example.empty"] = false;

        var scopedFuseEmpty = await service.ListDirectoryAsync("DEV001", RemotePath.Create("/storage/emulated/0/Android/data/com.example.empty"));
        Assert.True(scopedFuseEmpty.IsSuccess);
        Assert.Equal(PathAccessState.Unverified, scopedFuseEmpty.Value.Capability.AccessState);
        Assert.False(scopedFuseEmpty.Value.Capability.CanUpload);
        Assert.False(scopedFuseEmpty.Value.Capability.CanCreateDirectory);
        Assert.False(scopedFuseEmpty.Value.Capability.CanDelete);

        var (_, mkIndeterminateDeny) = await service.CreateDirectoryAsync("DEV001", RemotePath.Create("/storage/emulated/0/Android/data/com.example.empty"), "probe");
        Assert.False(mkIndeterminateDeny.IsSuccess);
        Assert.Equal(ErrorCode.PermissionDenied, mkIndeterminateDeny.Error.Code);

        // 6. Unknown mount (when /proc/mounts fails) on non-shared path is Indeterminate (Unverified) and blocks mutations!
        mutation.FailGetMounts = true;
        var unknownMountListing = await service.ListDirectoryAsync("DEV001", RemotePath.Create("/data/local/tmp/empty"));
        Assert.True(unknownMountListing.IsSuccess);
        Assert.Equal(PathAccessState.Unverified, unknownMountListing.Value.Capability.AccessState);
        Assert.False(unknownMountListing.Value.Capability.CanCreateDirectory);
        Assert.False(unknownMountListing.Value.Capability.CanDelete);

        var (_, mkUnknownMountDeny) = await service.CreateDirectoryAsync("DEV001", RemotePath.Create("/data/local/tmp/empty"), "probe");
        Assert.False(mkUnknownMountDeny.IsSuccess);
        Assert.Equal(ErrorCode.PermissionDenied, mkUnknownMountDeny.Error.Code);

        Assert.Empty(mutation.DeletedDirectories);
        Assert.Empty(mutation.DeletedFiles);
    }

    [Fact]
    public async Task CreateFileCopyAndMove_ValidateTargetsHandleCollisionsAndBlockSelfRecursion()
    {
        var (service, sync, _, _, _) = BuildHarness(confirmOutcome: true);

        var dl = RemotePath.Create("/storage/emulated/0/Download");
        var targetDir = RemotePath.Create("/storage/emulated/0/Archive");
        sync.Entries[targetDir.Value] = new AdbSyncEntry { Name = "Archive", FullPath = targetDir.Value, Mode = AdbSyncEntry.DirectoryMode | 0x1FDu, IsProtocolV2 = true };

        // 1. CreateFileAsync creates and verifies an empty file
        var (_, createdFile) = await service.CreateFileAsync("DEV001", dl, "notes.md");
        Assert.True(createdFile.IsSuccess);
        Assert.Equal("/storage/emulated/0/Download/notes.md", createdFile.Value.Value);
        Assert.True(sync.Entries.ContainsKey("/storage/emulated/0/Download/notes.md"));

        // 2. CopyAsync copies into destination folder and preserves source
        var (_, copied) = await service.CopyAsync("DEV001", [createdFile.Value], targetDir, TransferConflictPolicy.Rename);
        Assert.True(copied.IsSuccess);
        Assert.Equal(1, copied.Value);
        Assert.True(sync.Entries.ContainsKey("/storage/emulated/0/Download/notes.md"));
        Assert.True(sync.Entries.ContainsKey("/storage/emulated/0/Archive/notes.md"));

        // 3. Second CopyAsync with Rename policy creates "notes (1).md" without overwriting
        var (_, copiedAgain) = await service.CopyAsync("DEV001", [createdFile.Value], targetDir, TransferConflictPolicy.Rename);
        Assert.True(copiedAgain.IsSuccess);
        Assert.True(sync.Entries.ContainsKey("/storage/emulated/0/Archive/notes (1).md"));

        // 4. MoveAsync moves file and verifies source removed
        var secondFile = RemotePath.Create("/storage/emulated/0/Download/move_me.txt");
        sync.Entries[secondFile.Value] = new AdbSyncEntry { Name = "move_me.txt", FullPath = secondFile.Value, Mode = AdbSyncEntry.RegularFileMode | 0x1A4u, Size = 10, IsProtocolV2 = true };
        var (_, moved) = await service.MoveAsync("DEV001", [secondFile], targetDir, TransferConflictPolicy.Skip);
        Assert.True(moved.IsSuccess);
        Assert.Equal(1, moved.Value);
        Assert.False(sync.Entries.ContainsKey(secondFile.Value));
        Assert.True(sync.Entries.ContainsKey("/storage/emulated/0/Archive/move_me.txt"));

        // 5. Copying or moving a directory into itself is rejected
        var (_, selfCopy) = await service.CopyAsync("DEV001", [dl], dl);
        Assert.False(selfCopy.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, selfCopy.Error.Code);

        // 6. Moving into read-only /system is rejected
        var (_, roMove) = await service.MoveAsync("DEV001", [createdFile.Value], RemotePath.Create("/system"));
        Assert.False(roMove.IsSuccess);
    }

    [Fact]
    public async Task CopyAndMove_HonorOverwriteWithConfirmation_AndRejectBrokenSymlinkSource()
    {
        var (service, sync, mutation, _, confirm) = BuildHarness(confirmOutcome: false);
        var targetDir = RemotePath.Create("/storage/emulated/0/Archive");
        sync.Entries[targetDir.Value] = new AdbSyncEntry { Name = "Archive", FullPath = targetDir.Value, Mode = AdbSyncEntry.DirectoryMode | 0x1FDu, IsProtocolV2 = true };

        var srcFile = RemotePath.Create("/storage/emulated/0/Download/report.txt");
        var dstFile = RemotePath.Create("/storage/emulated/0/Archive/report.txt");
        sync.Entries[srcFile.Value] = new AdbSyncEntry { Name = "report.txt", FullPath = srcFile.Value, Mode = AdbSyncEntry.RegularFileMode | 0x1A4u, Size = 42, IsProtocolV2 = true };
        sync.Entries[dstFile.Value] = new AdbSyncEntry { Name = "report.txt", FullPath = dstFile.Value, Mode = AdbSyncEntry.RegularFileMode | 0x1A4u, Size = 10, IsProtocolV2 = true };

        // 1. OverwriteWithConfirmation declined -> operation cancelled cleanly, destination preserved, no delete
        confirm.ShouldConfirm = false;
        var (_, declinedCopy) = await service.CopyAsync("DEV001", [srcFile], targetDir, TransferConflictPolicy.OverwriteWithConfirmation);
        Assert.False(declinedCopy.IsSuccess);
        Assert.Equal(ErrorCode.ConfirmationDeclined, declinedCopy.Error.Code);
        Assert.Equal(1, confirm.CallCount);
        Assert.Empty(mutation.DeletedFiles);
        Assert.Equal(10, sync.Entries[dstFile.Value].Size);

        // 2. OverwriteWithConfirmation approved -> destination deleted and overwritten cleanly
        confirm.ShouldConfirm = true;
        var (_, approvedCopy) = await service.CopyAsync("DEV001", [srcFile], targetDir, TransferConflictPolicy.OverwriteWithConfirmation);
        Assert.True(approvedCopy.IsSuccess);
        Assert.Equal(1, approvedCopy.Value);
        Assert.Contains(dstFile.Value, mutation.DeletedFiles);
        Assert.Equal(42, sync.Entries[dstFile.Value].Size);

        // 3. Broken symlink source -> rejected with ValidationFailed before copying
        var brokenLink = RemotePath.Create("/storage/emulated/0/Download/dangling.link");
        sync.Entries[brokenLink.Value] = new AdbSyncEntry { Name = "dangling.link", FullPath = brokenLink.Value, Mode = AdbSyncEntry.SymlinkMode | 0x1FFu, IsProtocolV2 = true };
        sync.BrokenSymlinks.Add(brokenLink.Value);

        var (_, brokenCopy) = await service.CopyAsync("DEV001", [brokenLink], targetDir, TransferConflictPolicy.Skip);
        Assert.False(brokenCopy.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, brokenCopy.Error.Code);
        Assert.Contains("dangling", brokenCopy.Error.Message, StringComparison.OrdinalIgnoreCase);

        // 4. Dot-prefixed conflict rename preserves leading dot (".AME" -> ".AME (1)")
        var ameFile = RemotePath.Create("/storage/emulated/0/Download/.AME");
        var existingDstAme = RemotePath.Create("/storage/emulated/0/Archive/.AME");
        sync.Entries[ameFile.Value] = new AdbSyncEntry { Name = ".AME", FullPath = ameFile.Value, Mode = AdbSyncEntry.RegularFileMode | 0x1A4u, Size = 12, IsProtocolV2 = true };
        sync.Entries[existingDstAme.Value] = new AdbSyncEntry { Name = ".AME", FullPath = existingDstAme.Value, Mode = AdbSyncEntry.RegularFileMode | 0x1A4u, Size = 5, IsProtocolV2 = true };

        var (_, ameRenameCopy) = await service.CopyAsync("DEV001", [ameFile], targetDir, TransferConflictPolicy.Rename);
        Assert.True(ameRenameCopy.IsSuccess);
        Assert.True(sync.Entries.ContainsKey("/storage/emulated/0/Archive/.AME (1)"));
    }

    private static (
        FileManagerService Service,
        FakeSyncClient Sync,
        FakeMutationClient Mutation,
        RecordingOpRepo OpRepo,
        ToggleConfirmation Confirm) BuildHarness(bool confirmOutcome)
    {
        var sync = new FakeSyncClient();
        var mutation = new FakeMutationClient(sync);
        var opRepo = new RecordingOpRepo();
        var confirm = new ToggleConfirmation { ShouldConfirm = confirmOutcome };
        var engine = new OperationEngine(opRepo, confirm, new DeviceLockManager(), NullLogger<OperationEngine>.Instance);
        var registry = new StaticDeviceRegistry();
        var service = new FileManagerService(sync, mutation, registry, engine, confirm);
        return (service, sync, mutation, opRepo, confirm);
    }

    private sealed class ToggleConfirmation : IConfirmationService
    {
        public bool ShouldConfirm { get; set; } = true;
        public int CallCount { get; private set; }
        public Task<bool> ConfirmAsync(ConfirmationRequest request, CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(ShouldConfirm);
        }
    }

    private sealed class StaticDeviceRegistry : IDeviceRegistry
    {
        public IReadOnlyList<AndroidDevice> Devices { get; } =
        [
            new AndroidDevice { Serial = "DEV001", Engine = DeviceEngine.Adb, Status = DeviceStatus.Online, Mode = DeviceMode.System, ConnectionType = ConnectionType.Usb },
            new AndroidDevice { Serial = "FB001", Engine = DeviceEngine.Fastboot, Status = DeviceStatus.Online, Mode = DeviceMode.Bootloader, ConnectionType = ConnectionType.Usb },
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

    private sealed class RecordingOpRepo : IOperationRepository
    {
        public HashSet<Guid> SavedIds { get; } = [];
        public Task SaveAsync(OperationRecord record, CancellationToken cancellationToken = default) { SavedIds.Add(record.Id); return Task.CompletedTask; }
        public Task<OperationRecord?> GetAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<OperationRecord?>(null);
        public Task<IReadOnlyList<OperationRecord>> GetRecentAsync(int limit = 100, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<OperationRecord>>([]);
        public Task<int> MarkInterruptedAsync(DateTimeOffset recoveredAt, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<int> DeleteAllAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
    }

    private sealed class FakeSyncClient : IAdbSyncClient
    {
        public Dictionary<string, bool?> RawPacketOverrides { get; } = new(StringComparer.Ordinal);
        public HashSet<string> BrokenSymlinks { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, AdbSyncEntry> Entries { get; } = new(StringComparer.Ordinal)
        {
            ["/"] = new() { Name = "/", FullPath = "/", Mode = AdbSyncEntry.DirectoryMode | 0x1EDu, IsProtocolV2 = true },
            ["/system"] = new() { Name = "system", FullPath = "/system", Mode = AdbSyncEntry.DirectoryMode | 0x1EDu, IsProtocolV2 = true },
            ["/storage"] = new() { Name = "storage", FullPath = "/storage", Mode = AdbSyncEntry.DirectoryMode | 0x1EDu, IsProtocolV2 = true },
            ["/storage/emulated/0"] = new() { Name = "0", FullPath = "/storage/emulated/0", Mode = AdbSyncEntry.DirectoryMode | 0x1FDu, IsProtocolV2 = true },
            ["/storage/emulated/0/Download"] = new() { Name = "Download", FullPath = "/storage/emulated/0/Download", Mode = AdbSyncEntry.DirectoryMode | 0x1FDu, IsProtocolV2 = true },
            ["/storage/emulated/0/Android/data"] = new() { Name = "data", FullPath = "/storage/emulated/0/Android/data", Mode = AdbSyncEntry.DirectoryMode | 0x1FDu, IsProtocolV2 = true },
            ["/storage/1A2B-3C4D"] = new() { Name = "1A2B-3C4D", FullPath = "/storage/1A2B-3C4D", Mode = AdbSyncEntry.DirectoryMode | 0x1FDu, IsProtocolV2 = true },
            ["/data/data"] = new() { Name = "data", FullPath = "/data/data", Mode = 0, Errno = 13, IsProtocolV2 = true },
        };

        public Task<Result<AdbSyncCapabilities>> GetCapabilitiesAsync(DeviceSerial serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AdbSyncCapabilities>.Success(new AdbSyncCapabilities(true, true, false, new HashSet<string>(["stat_v2", "ls_v2"]))));

        public Task<Result<AdbSyncEntry>> StatAsync(DeviceSerial serial, RemotePath path, bool followSymlinks = false, CancellationToken cancellationToken = default)
        {
            if (followSymlinks && BrokenSymlinks.Contains(path.Value))
            {
                return Task.FromResult(Result<AdbSyncEntry>.Success(new AdbSyncEntry { Name = path.FileName, FullPath = path.Value, Mode = 0, Errno = 2, IsProtocolV2 = true }));
            }

            if (Entries.TryGetValue(path.Value, out var entry))
            {
                return Task.FromResult(Result<AdbSyncEntry>.Success(entry));
            }

            return Task.FromResult(Result<AdbSyncEntry>.Success(new AdbSyncEntry { Name = path.FileName, FullPath = path.Value, Mode = 0, Errno = 2, IsProtocolV2 = true }));
        }

        public Task<Result<IReadOnlyList<AdbSyncEntry>>> ListDirectoryAsync(DeviceSerial serial, RemotePath path, CancellationToken cancellationToken = default)
        {
            if (path.Value == "/storage")
            {
                IReadOnlyList<AdbSyncEntry> vols =
                [
                    new() { Name = "emulated", FullPath = "/storage/emulated", Mode = AdbSyncEntry.DirectoryMode | 0x1EDu, IsProtocolV2 = true },
                    new() { Name = "self", FullPath = "/storage/self", Mode = AdbSyncEntry.DirectoryMode | 0x1EDu, IsProtocolV2 = true },
                    new() { Name = "1A2B-3C4D", FullPath = "/storage/1A2B-3C4D", Mode = AdbSyncEntry.DirectoryMode | 0x1FDu, IsProtocolV2 = true },
                ];
                return Task.FromResult(Result<IReadOnlyList<AdbSyncEntry>>.Success(vols));
            }

            if (path.Value == "/storage/emulated/0/Download")
            {
                IReadOnlyList<AdbSyncEntry> items =
                [
                    new() { Name = "notes.txt", FullPath = "/storage/emulated/0/Download/notes.txt", Mode = AdbSyncEntry.RegularFileMode | 0x1A4u, Size = 100, IsProtocolV2 = true },
                    new() { Name = "Subfolder", FullPath = "/storage/emulated/0/Download/Subfolder", Mode = AdbSyncEntry.DirectoryMode | 0x1FDu, IsProtocolV2 = true },
                ];
                return Task.FromResult(Result<IReadOnlyList<AdbSyncEntry>>.Success(items));
            }

            return Task.FromResult(Result<IReadOnlyList<AdbSyncEntry>>.Success([]));
        }

        public async Task<Result<AdbSyncDirectoryListing>> ListDirectoryWithMetadataAsync(DeviceSerial serial, RemotePath path, CancellationToken cancellationToken = default)
        {
            var res = await ListDirectoryAsync(serial, path, cancellationToken).ConfigureAwait(false);
            if (!res.IsSuccess)
            {
                return Result<AdbSyncDirectoryListing>.Failure(res.Error);
            }

            var sawRaw = RawPacketOverrides.TryGetValue(path.Value, out var overrideVal)
                ? overrideVal
                : (res.Value.Count > 0 ? true : (bool?)null);
            return Result<AdbSyncDirectoryListing>.Success(new AdbSyncDirectoryListing(res.Value, sawRaw));
        }

        public Task<Result<long>> SendFileAsync(DeviceSerial serial, Stream localSource, long? totalBytes, RemotePath remoteDestination, uint unixMode = 33188, DateTimeOffset? modifiedAt = null, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<long>.Success(0));

        public Task<Result<long>> ReceiveFileAsync(DeviceSerial serial, RemotePath remoteSource, Stream localDestination, long? expectedTotalBytes = null, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<long>.Success(0));
    }

    private sealed class FakeMutationClient(FakeSyncClient sync) : IAdbFileMutationClient
    {
        public bool SimulateSilentNoClobberSkip { get; set; }
        public bool FailGetMounts { get; set; }
        public List<StorageMountInfo> ExtraMounts { get; } = [];
        public List<string> DeletedFiles { get; } = [];
        public List<string> DeletedDirectories { get; } = [];

        public Task<Result<IReadOnlyList<StorageMountInfo>>> GetMountsAsync(DeviceSerial serial, CancellationToken cancellationToken = default)
        {
            if (FailGetMounts)
            {
                return Task.FromResult(Result<IReadOnlyList<StorageMountInfo>>.Failure(ErrorCode.CommandFailed, "/proc/mounts unavailable"));
            }

            var mounts = new List<StorageMountInfo>
            {
                new() { Device = "/dev/block/dm-0", MountPoint = "/", FilesystemType = "ext4", Options = new HashSet<string>(["ro"]) },
                new() { Device = "/dev/block/dm-1", MountPoint = "/system", FilesystemType = "ext4", Options = new HashSet<string>(["ro"]) },
                new() { Device = "/dev/fuse", MountPoint = "/storage/emulated", FilesystemType = "fuse", Options = new HashSet<string>(["rw", "noexec", "noatime"]) },
                new() { Device = "/dev/block/vold", MountPoint = "/storage/1A2B-3C4D", FilesystemType = "vfat", Options = new HashSet<string>(["rw", "noexec"]) },
            };
            mounts.AddRange(ExtraMounts);
            return Task.FromResult(Result<IReadOnlyList<StorageMountInfo>>.Success(mounts));
        }

        public Task<Result> CreateDirectoryAsync(DeviceSerial serial, RemotePath path, CancellationToken cancellationToken = default)
        {
            sync.Entries[path.Value] = new AdbSyncEntry { Name = path.FileName, FullPath = path.Value, Mode = AdbSyncEntry.DirectoryMode | 0x1FDu, IsProtocolV2 = true };
            return Task.FromResult(Result.Success());
        }

        public Task<Result> CreateFileAsync(DeviceSerial serial, RemotePath path, CancellationToken cancellationToken = default)
        {
            sync.Entries[path.Value] = new AdbSyncEntry { Name = path.FileName, FullPath = path.Value, Mode = AdbSyncEntry.RegularFileMode | 0x1A4u, Size = 0, IsProtocolV2 = true };
            return Task.FromResult(Result.Success());
        }

        public Task<Result> CopyAsync(DeviceSerial serial, RemotePath sourcePath, RemotePath destinationPath, CancellationToken cancellationToken = default)
        {
            if (sync.Entries.TryGetValue(sourcePath.Value, out var existing))
            {
                sync.Entries[destinationPath.Value] = existing with { Name = destinationPath.FileName, FullPath = destinationPath.Value };
            }

            return Task.FromResult(Result.Success());
        }

        public Task<Result> RenameAsync(DeviceSerial serial, RemotePath sourcePath, RemotePath destinationPath, CancellationToken cancellationToken = default)
        {
            if (SimulateSilentNoClobberSkip)
            {
                // Simulate 'mv -n' returning exit 0 when a concurrent writer created destinationPath, leaving sourcePath intact.
                sync.Entries[destinationPath.Value] = new AdbSyncEntry { Name = destinationPath.FileName, FullPath = destinationPath.Value, Mode = AdbSyncEntry.RegularFileMode | 0x1A4u, IsProtocolV2 = true };
                return Task.FromResult(Result.Success());
            }

            if (sync.Entries.Remove(sourcePath.Value, out var existing))
            {
                sync.Entries[destinationPath.Value] = existing with { Name = destinationPath.FileName, FullPath = destinationPath.Value };
            }

            return Task.FromResult(Result.Success());
        }

        public Task<Result> DeleteFileAsync(DeviceSerial serial, RemotePath path, CancellationToken cancellationToken = default)
        {
            DeletedFiles.Add(path.Value);
            sync.Entries.Remove(path.Value);
            return Task.FromResult(Result.Success());
        }

        public Task<Result> DeleteDirectoryAsync(DeviceSerial serial, RemotePath path, CancellationToken cancellationToken = default)
        {
            DeletedDirectories.Add(path.Value);
            sync.Entries.Remove(path.Value);
            return Task.FromResult(Result.Success());
        }
    }
}
