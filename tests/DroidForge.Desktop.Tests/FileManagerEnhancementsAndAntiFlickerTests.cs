using Avalonia;
using Avalonia.Media;
using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;
using DroidForge.Desktop.ViewModels;
using DroidForge.Modules;
using Xunit;

namespace DroidForge.Desktop.Tests;

public sealed class FileManagerEnhancementsAndAntiFlickerTests
{
    [Fact]
    public async Task OpenEntryAsync_RegularFile_StagesAndLaunchesHostOpener_AndReportsFailures()
    {
        var preview = new StubPreviewService
        {
            StagedPaths = { ["/storage/emulated/0/photo.jpg"] = @"E:\tmp\cache\abc_photo.jpg" },
        };
        var opener = new StubHostFileOpener();
        var (vm, _) = await CreateLoadedVmAsync(preview, opener, thumbnailDecoder: null);
        using var _ = vm;

        var photo = vm.Entries.Single(e => e.Name == "photo.jpg");
        vm.SetSelection([photo]);

        Assert.True(vm.CanOpenSelected);
        Assert.Equal("Open File", vm.OpenSelectedLabel);

        await vm.OpenSelectedCommand.ExecuteAsync(null);

        Assert.Single(preview.StagedRequests);
        Assert.Equal("/storage/emulated/0/photo.jpg", preview.StagedRequests[0].Path.Value);
        Assert.Equal([@"E:\tmp\cache\abc_photo.jpg"], opener.OpenedPaths);
        Assert.True(vm.IsOperationFeedbackSuccess);
        Assert.Contains("Opened 'photo.jpg'", vm.OperationFeedback, StringComparison.Ordinal);

        // Staging failure surfaces clear error without invoking host opener
        preview.NextStageFailure = new ErrorInfo(ErrorCode.ValidationFailed, "Exceeds 256 MiB limit.");
        await vm.OpenEntryAsync(photo);
        Assert.Single(opener.OpenedPaths);
        Assert.True(vm.IsOperationFeedbackError);
        Assert.Contains("256 MiB", vm.OperationFeedback, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DirectoryLoad_PopulatesImageThumbnailsAsynchronously_AndDisposesThemOnNavigationAndDispose()
    {
        var preview = new StubPreviewService
        {
            ThumbnailPayloads =
            {
                ["/storage/emulated/0/photo.jpg"] = [1, 2, 3, 4],
            },
        };
        var decoder = new StubThumbnailDecoder();
        var (vm, _) = await CreateLoadedVmAsync(preview, new StubHostFileOpener(), decoder);

        var photo = vm.Entries.Single(e => e.Name == "photo.jpg");
        var doc = vm.Entries.Single(e => e.Name == "notes.txt");
        var folder = vm.Entries.Single(e => e.Name == "DCIM");

        for (var i = 0; i < 40 && !photo.HasThumbnail; i++)
        {
            await Task.Delay(15);
        }

        Assert.True(photo.HasThumbnail);
        var fakeImg = Assert.IsType<FakeDisposableImage>(photo.Thumbnail);
        Assert.False(fakeImg.IsDisposed);
        Assert.False(doc.HasThumbnail);
        Assert.False(folder.HasThumbnail);
        Assert.Single(preview.ThumbnailRequests);

        // Navigating to a subdirectory disposes previous directory's thumbnails cleanly
        await vm.OpenEntryAsync(folder);
        Assert.True(fakeImg.IsDisposed);

        vm.Dispose();
    }

    [Fact]
    public async Task SelectionMode_HiddenByDefault_EntersOnLongClick_SupportsFoldersAndFiles_AndExitsCleanly()
    {
        var (vm, _) = await CreateLoadedVmAsync(new StubPreviewService(), new StubHostFileOpener(), null);
        using var _ = vm;

        // Checkboxes and selection bar are hidden until long-click selection mode
        Assert.False(vm.IsSelectionMode);
        Assert.False(vm.ShowSelectionActionBar);

        var folder = vm.Entries.Single(e => e.Name == "DCIM");
        var photo = vm.Entries.Single(e => e.Name == "photo.jpg");

        // Long-click enters selection mode and selects the target item
        vm.EnterSelectionMode(folder);
        Assert.True(vm.IsSelectionMode);
        Assert.True(vm.ShowSelectionActionBar);
        Assert.Single(vm.SelectedEntries);
        Assert.True(folder.IsSelected);

        // Clicking another item toggles it into selection (mixing folders & files)
        vm.ToggleEntrySelection(photo);
        Assert.True(vm.IsSelectionMode);
        Assert.Equal(2, vm.SelectedCount);
        Assert.Equal(1, vm.SelectedFolderCount);
        Assert.Equal(1, vm.SelectedFileCount);

        // Deselecting all items one by one exits selection mode automatically
        vm.ToggleEntrySelection(folder);
        Assert.True(vm.IsSelectionMode);
        vm.ToggleEntrySelection(photo);
        Assert.False(vm.IsSelectionMode);
        Assert.False(vm.ShowSelectionActionBar);
        Assert.Equal(0, vm.SelectedCount);

        // ClearSelection also exits selection mode immediately
        vm.SelectAllCommand.Execute(null);
        Assert.True(vm.IsSelectionMode);
        Assert.Equal(3, vm.SelectedCount);
        vm.ClearSelectionCommand.Execute(null);
        Assert.False(vm.IsSelectionMode);
        Assert.Equal(0, vm.SelectedCount);
    }

    [Fact]
    public async Task EnlargeMode_SyncsWorkspaceFocusMode_CollapsesRootsRail_AndResetsWhenNavigatingAway()
    {
        var (vm, workspace) = await CreateLoadedVmAsync(new StubPreviewService(), new StubHostFileOpener(), null);
        using var _ = vm;

        workspace.NavigateTo(NavigationSectionId.FileManager);
        vm.IsRootsPaneExpanded = true;
        Assert.False(vm.IsEnlarged);
        Assert.False(workspace.IsFocusMode);
        Assert.Equal(32, vm.ThumbnailTileSize);

        vm.ToggleEnlargeCommand.Execute(null);
        Assert.True(vm.IsEnlarged);
        Assert.True(workspace.IsFocusMode);
        Assert.False(vm.IsRootsPaneExpanded);
        Assert.Equal(42, vm.ThumbnailTileSize);
        Assert.Equal("Restore", vm.EnlargeButtonLabel);

        // Navigating away from File Manager automatically restores the shell layout
        workspace.NavigateTo(NavigationSectionId.Dashboard);
        Assert.False(workspace.IsFocusMode);
        Assert.False(vm.IsEnlarged);
        Assert.Equal(32, vm.ThumbnailTileSize);
        Assert.Equal("Enlarge", vm.EnlargeButtonLabel);
    }

    private static async Task<(FileManagerViewModel Vm, WorkspaceContext Workspace)> CreateLoadedVmAsync(
        IRemoteFilePreviewService? preview,
        IHostFileOpener? opener,
        IImageThumbnailDecoder? thumbnailDecoder)
    {
        var fmService = new SimpleBrowseFileManagerService();
        var queue = new StubTransferQueueService();
        var registry = new SimpleOnlineRegistry();
        var workspace = new WorkspaceContext();
        var picker = new StubHostFilePicker();
        var dispatcher = new SyncUiDispatcher();

        var vm = new FileManagerViewModel(
            fmService,
            queue,
            registry,
            workspace,
            picker,
            dispatcher,
            previewService: preview,
            hostFileOpener: opener,
            thumbnailDecoder: thumbnailDecoder);

        await vm.LoadStorageRootsAsync();
        return (vm, workspace);
    }

    private sealed class SyncUiDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;
        public void Post(Action action) => action();
    }

    private sealed class FakeDisposableImage : IImage, IDisposable
    {
        public bool IsDisposed { get; private set; }
        public Size Size => new(64, 64);
        public void Draw(DrawingContext context, Rect sourceRect, Rect destRect) { }
        public void Dispose() => IsDisposed = true;
    }

    private sealed class StubThumbnailDecoder : IImageThumbnailDecoder
    {
        public IImage? DecodeThumbnail(byte[] imageBytes, int decodeWidth = 96) =>
            imageBytes.Length > 0 ? new FakeDisposableImage() : null;
    }

    private sealed class StubHostFileOpener : IHostFileOpener
    {
        public List<string> OpenedPaths { get; } = [];
        public Task<Result> OpenFileAsync(string localFilePath, CancellationToken cancellationToken = default)
        {
            OpenedPaths.Add(localFilePath);
            return Task.FromResult(Result.Success());
        }
    }

    private sealed class StubPreviewService : IRemoteFilePreviewService
    {
        public Dictionary<string, string> StagedPaths { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, byte[]> ThumbnailPayloads { get; } = new(StringComparer.Ordinal);
        public ErrorInfo? NextStageFailure { get; set; }
        public List<(string Serial, RemotePath Path)> StagedRequests { get; } = [];
        public List<(string Serial, RemotePath Path)> ThumbnailRequests { get; } = [];

        public Task<Result<string>> StageFileForOpenAsync(string serial, RemotePath remotePath, CancellationToken cancellationToken = default)
        {
            StagedRequests.Add((serial, remotePath));
            if (NextStageFailure is not null)
            {
                return Task.FromResult(Result<string>.Failure(NextStageFailure));
            }

            if (StagedPaths.TryGetValue(remotePath.Value, out var path))
            {
                return Task.FromResult(Result<string>.Success(path));
            }

            return Task.FromResult(Result<string>.Failure(ErrorCode.CommandFailed, "Not staged"));
        }

        public Task<Result<byte[]>> GetImageThumbnailBytesAsync(
            string serial,
            RemotePath remotePath,
            long knownSizeBytes,
            DateTimeOffset? modifiedAt,
            CancellationToken cancellationToken = default)
        {
            ThumbnailRequests.Add((serial, remotePath));
            if (ThumbnailPayloads.TryGetValue(remotePath.Value, out var bytes))
            {
                return Task.FromResult(Result<byte[]>.Success(bytes));
            }

            return Task.FromResult(Result<byte[]>.Failure(ErrorCode.CommandFailed, "No thumbnail"));
        }
    }

    private sealed class SimpleOnlineRegistry : IDeviceRegistry
    {
        private readonly AndroidDevice _device = new()
        {
            Serial = "DEV_A",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
        };

        public ConnectionState ConnectionState { get; } = new()
        {
            AdbTool = ToolInfo.NotChecked(ToolKind.Adb),
            FastbootTool = ToolInfo.NotChecked(ToolKind.Fastboot),
        };

        public IReadOnlyList<AndroidDevice> Devices => [_device];
        public AndroidDevice? SelectedDevice => _device;
        public IReadOnlyList<DeviceSession> Sessions => [];
        public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices => [];
        public event EventHandler? StateChanged { add { } remove { } }
        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AndroidDevice>>.Success(Devices));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
        public void SelectDevice(string? serial) { }
    }

    private sealed class SimpleBrowseFileManagerService : IFileManagerService
    {
        public Task<Result<IReadOnlyList<StorageRootEntry>>> DiscoverStorageRootsAsync(
            string serial,
            bool includeAdvancedRoots = false,
            CancellationToken cancellationToken = default)
        {
            IReadOnlyList<StorageRootEntry> roots =
            [
                new StorageRootEntry
                {
                    DisplayName = "Internal Shared Storage",
                    Path = RemotePath.Create("/storage/emulated/0"),
                    Kind = StorageRootKind.InternalShared,
                    AccessState = PathAccessState.Accessible,
                },
            ];
            return Task.FromResult(Result<IReadOnlyList<StorageRootEntry>>.Success(roots));
        }

        public Task<Result<DirectoryListingResult>> ListDirectoryAsync(
            string serial,
            RemotePath directoryPath,
            CancellationToken cancellationToken = default)
        {
            IReadOnlyList<AdbSyncEntry> entries = directoryPath.Value == "/storage/emulated/0"
                ? [
                    new AdbSyncEntry { Name = "DCIM", FullPath = "/storage/emulated/0/DCIM", Mode = AdbSyncEntry.DirectoryMode | 0x1FDu, IsProtocolV2 = true },
                    new AdbSyncEntry { Name = "photo.jpg", FullPath = "/storage/emulated/0/photo.jpg", Mode = AdbSyncEntry.RegularFileMode | 0x1A4u, Size = 42_000, ModifiedAt = DateTimeOffset.UtcNow, IsProtocolV2 = true },
                    new AdbSyncEntry { Name = "notes.txt", FullPath = "/storage/emulated/0/notes.txt", Mode = AdbSyncEntry.RegularFileMode | 0x1A4u, Size = 128, ModifiedAt = DateTimeOffset.UtcNow, IsProtocolV2 = true },
                ]
                : [];

            var cap = new DirectoryCapabilityInfo
            {
                Path = directoryPath,
                AccessState = PathAccessState.Accessible,
                CanBrowse = true,
                CanUpload = true,
                CanCreateDirectory = true,
                CanRename = true,
                CanDelete = true,
            };

            return Task.FromResult(Result<DirectoryListingResult>.Success(new DirectoryListingResult
            {
                Path = directoryPath,
                Capability = cap,
                Entries = entries,
                UsedProtocolV2 = true,
            }));
        }

        public Task<Result<AdbSyncEntry>> StatPathAsync(string serial, RemotePath path, bool followSymlinks = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AdbSyncEntry>.Failure(ErrorCode.ValidationFailed, "Unused"));

        public Task<(OperationRecord Record, Result<RemotePath> Outcome)> CreateDirectoryAsync(string serial, RemotePath parentDirectory, string folderName, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(OperationRecord Record, Result<RemotePath> Outcome)> RenameAsync(string serial, RemotePath sourcePath, string newName, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(OperationRecord Record, Result<int> Outcome)> DeleteAsync(string serial, IReadOnlyList<RemotePath> targetPaths, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
