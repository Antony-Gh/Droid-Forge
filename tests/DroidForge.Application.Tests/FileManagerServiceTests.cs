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
        var service = new FileManagerService(sync, mutation, registry, engine);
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

        public Task<Result<long>> SendFileAsync(DeviceSerial serial, Stream localSource, long? totalBytes, RemotePath remoteDestination, uint unixMode = 33188, DateTimeOffset? modifiedAt = null, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<long>.Success(0));

        public Task<Result<long>> ReceiveFileAsync(DeviceSerial serial, RemotePath remoteSource, Stream localDestination, long? expectedTotalBytes = null, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<long>.Success(0));
    }

    private sealed class FakeMutationClient(FakeSyncClient sync) : IAdbFileMutationClient
    {
        public bool SimulateSilentNoClobberSkip { get; set; }
        public List<string> DeletedFiles { get; } = [];
        public List<string> DeletedDirectories { get; } = [];

        public Task<Result<IReadOnlyList<StorageMountInfo>>> GetMountsAsync(DeviceSerial serial, CancellationToken cancellationToken = default)
        {
            IReadOnlyList<StorageMountInfo> mounts =
            [
                new() { Device = "/dev/block/dm-0", MountPoint = "/", FilesystemType = "ext4", Options = new HashSet<string>(["ro"]) },
                new() { Device = "/dev/block/dm-1", MountPoint = "/system", FilesystemType = "ext4", Options = new HashSet<string>(["ro"]) },
                new() { Device = "/dev/fuse", MountPoint = "/storage/emulated", FilesystemType = "fuse", Options = new HashSet<string>(["rw", "noexec", "noatime"]) },
                new() { Device = "/dev/block/vold", MountPoint = "/storage/1A2B-3C4D", FilesystemType = "vfat", Options = new HashSet<string>(["rw", "noexec"]) },
            ];
            return Task.FromResult(Result<IReadOnlyList<StorageMountInfo>>.Success(mounts));
        }

        public Task<Result> CreateDirectoryAsync(DeviceSerial serial, RemotePath path, CancellationToken cancellationToken = default)
        {
            sync.Entries[path.Value] = new AdbSyncEntry { Name = path.FileName, FullPath = path.Value, Mode = AdbSyncEntry.DirectoryMode | 0x1FDu, IsProtocolV2 = true };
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
