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
            StagedVideoPaths =
            {
                ["/storage/emulated/0/clip.mp4"] = @"E:\tmp\video_thumbs\clip.mp4",
            },
        };
        var decoder = new StubThumbnailDecoder();
        var (vm, _) = await CreateLoadedVmAsync(preview, new StubHostFileOpener(), decoder);

        var photo = vm.Entries.Single(e => e.Name == "photo.jpg");
        var video = vm.Entries.Single(e => e.Name == "clip.mp4");
        var doc = vm.Entries.Single(e => e.Name == "notes.txt");
        var folder = vm.Entries.Single(e => e.Name == "DCIM");

        for (var i = 0; i < 150 && (!photo.HasThumbnail || !video.HasThumbnail); i++)
        {
            await Task.Delay(20);
        }

        Assert.True(photo.HasThumbnail);
        Assert.False(photo.ShowVideoThumbnailOverlay);
        Assert.True(video.HasThumbnail);
        Assert.True(video.ShowVideoThumbnailOverlay);
        var fakeImg = Assert.IsType<FakeDisposableImage>(photo.Thumbnail);
        var fakeVidImg = Assert.IsType<FakeDisposableImage>(video.Thumbnail);
        Assert.False(fakeImg.IsDisposed);
        Assert.False(fakeVidImg.IsDisposed);
        Assert.False(doc.HasThumbnail);
        Assert.False(folder.HasThumbnail);
        Assert.Single(preview.ThumbnailRequests);
        Assert.Single(preview.VideoThumbnailRequests);

        // Navigating to a subdirectory disposes previous directory's thumbnails cleanly
        await vm.OpenEntryAsync(folder);
        Assert.True(fakeImg.IsDisposed);
        Assert.True(fakeVidImg.IsDisposed);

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
        Assert.Equal(5, vm.SelectedCount);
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

    [Fact]
    public async Task ExplorerFeatures_BackForwardAddressBarClipboardDragDropDialogViewModeAndAutoDismiss_WorkEndToEnd()
    {
        var fmService = new SimpleBrowseFileManagerService();
        var queue = new StubTransferQueueService();
        var registry = new SimpleOnlineRegistry();
        var workspace = new WorkspaceContext();
        var picker = new StubHostFilePicker();
        var clipboard = new StubClipboardService();
        using var vm = new FileManagerViewModel(
            fmService,
            queue,
            registry,
            workspace,
            picker,
            new SyncUiDispatcher(),
            previewService: new StubPreviewService(),
            hostFileOpener: new StubHostFileOpener(),
            clipboardService: clipboard);

        Assert.Equal(TimeSpan.FromSeconds(4), vm.FeedbackAutoDismissDelay);
        vm.FeedbackAutoDismissDelay = TimeSpan.FromMilliseconds(80);
        await vm.LoadStorageRootsAsync();

        // 1. Show Hidden Files filters dotfiles cleanly
        Assert.Equal(5, vm.Entries.Count); // DCIM, clip.mp4, photo.jpg, notes.txt, .nomedia
        vm.ToggleShowHiddenFilesCommand.Execute(null);
        Assert.False(vm.ShowHiddenFiles);
        Assert.Equal(4, vm.Entries.Count);
        vm.ToggleShowHiddenFilesCommand.Execute(null);
        Assert.Equal(5, vm.Entries.Count);

        // 2. Back / Forward navigation history & Editable Address Bar
        var dcim = vm.Entries.Single(e => e.Name == "DCIM");
        await vm.OpenEntryAsync(dcim);
        Assert.Equal("/storage/emulated/0/DCIM", vm.CurrentPath?.Value);
        Assert.True(vm.CanNavigateBack);
        Assert.False(vm.CanNavigateForward);

        await vm.NavigateBackCommand.ExecuteAsync(null);
        Assert.Equal("/storage/emulated/0", vm.CurrentPath?.Value);
        Assert.True(vm.CanNavigateForward);

        await vm.NavigateForwardCommand.ExecuteAsync(null);
        Assert.Equal("/storage/emulated/0/DCIM", vm.CurrentPath?.Value);

        vm.BeginEditAddressBarCommand.Execute(null);
        Assert.True(vm.IsEditingAddressBar);
        vm.AddressBarInput = "/storage/emulated/0";
        await vm.SubmitAddressBarCommand.ExecuteAsync(null);
        Assert.False(vm.IsEditingAddressBar);
        Assert.Equal("/storage/emulated/0", vm.CurrentPath?.Value);

        // 3. Copy Path & New File
        var photo = vm.Entries.Single(e => e.Name == "photo.jpg");
        vm.SetSelection([photo]);
        await vm.CopyPathCommand.ExecuteAsync(null);
        Assert.Equal("/storage/emulated/0/photo.jpg", clipboard.LastText);

        vm.BeginCreateFileCommand.Execute(null);
        Assert.True(vm.IsCreatingFile);
        vm.InlineNameInput = "todo.txt";
        await vm.SubmitInlineEditorCommand.ExecuteAsync(null);
        Assert.Contains(fmService.CreatedFiles, f => f.FileName == "todo.txt");

        // 4. Cut -> Paste moves items and clears clipboard
        photo = vm.Entries.Single(e => e.Name == "photo.jpg");
        vm.SetSelection([photo]);
        vm.CutSelectedCommand.Execute(null);
        Assert.True(vm.HasClipboardItems);
        Assert.True(photo.IsCutPending);

        await vm.OpenEntryAsync(vm.Entries.Single(e => e.Name == "DCIM"));
        await vm.PasteCommand.ExecuteAsync(null);
        Assert.Single(fmService.MoveCalls);
        Assert.Equal("/storage/emulated/0/DCIM", fmService.MoveCalls[0].Destination.Value);
        Assert.False(vm.HasClipboardItems);

        // 5. Drag-and-Drop interactive "Copy or Move?" dialog
        await vm.NavigateBackCommand.ExecuteAsync(null);
        var notes = vm.Entries.Single(e => e.Name == "notes.txt");
        var dcimTarget = RemotePath.Create("/storage/emulated/0/DCIM");

        // Self-drop is rejected
        Assert.False(vm.RequestDragDropChoice([vm.Entries.Single(e => e.Name == "DCIM")], dcimTarget));
        Assert.False(vm.IsDragDropChoiceOpen);

        // Valid drop opens Copy or Move dialog and executes Copy when user clicks Copy Here
        Assert.True(vm.RequestDragDropChoice([notes], dcimTarget));
        Assert.True(vm.IsDragDropChoiceOpen);
        Assert.Equal("/storage/emulated/0/DCIM", vm.DragDropTargetPathDisplay);
        await vm.ConfirmDragDropCopyCommand.ExecuteAsync(null);
        Assert.False(vm.IsDragDropChoiceOpen);
        Assert.Single(fmService.CopyCalls);
        Assert.Equal("/storage/emulated/0/DCIM", fmService.CopyCalls[0].Destination.Value);

        // Valid drop executes Move when user clicks Move Here
        Assert.True(vm.RequestDragDropChoice([notes], dcimTarget));
        await vm.ConfirmDragDropMoveCommand.ExecuteAsync(null);
        Assert.Equal(2, fmService.MoveCalls.Count);

        // 6. View Mode (Details <-> Grid) & Properties Inspector toggle
        Assert.False(vm.IsGridView);
        vm.ToggleViewModeCommand.Execute(null);
        Assert.True(vm.IsGridView);
        Assert.Equal("Details", vm.ViewModeLabel);
        vm.ToggleDetailsPaneCommand.Execute(null);
        Assert.True(vm.IsDetailsPaneOpen);

        // 7. Operation feedback toast auto-dismisses after configured timeout
        Assert.True(vm.HasOperationFeedback);
        for (var i = 0; i < 150 && vm.HasOperationFeedback; i++)
        {
            await Task.Delay(20);
        }
        Assert.False(vm.HasOperationFeedback);
    }

    [Fact]
    public async Task DeviceManager_CopyDeviceInfo_CopiesFormattedSummaryAndNotifies()
    {
        var registry = new SimpleOnlineRegistry();
        var workspace = new WorkspaceContext();
        var clipboard = new StubClipboardService();
        using var vm = new DeviceManagerViewModel(
            registry,
            new StubMaintenanceService(),
            workspace,
            new SyncUiDispatcher(),
            clipboard);

        Assert.True(vm.HasSelectedDevice);
        await vm.CopyDeviceInfoCommand.ExecuteAsync(null);

        Assert.NotNull(clipboard.LastText);
        Assert.Contains("DEV_A", clipboard.LastText, StringComparison.Ordinal);
        Assert.Contains("Android Version:", clipboard.LastText, StringComparison.Ordinal);
        Assert.Contains("Copied device info", workspace.NotificationMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task HiddenOnlyEmptyState_ReadOnlyDropGuards_AndAdvancedModeExitReset_WorkPredictably()
    {
        var (vm, workspace) = await CreateLoadedVmAsync(preview: null, opener: null, thumbnailDecoder: null);
        using (vm)
        {
            // 1. Navigate to a directory whose only item is hidden ".AME":
            //    with ShowHiddenFiles toggled false, IsHiddenOnlyEmpty must be true and IsEmptyDirectory false!
            await vm.NavigateToPathAsync(RemotePath.Create("/storage/emulated/0/HiddenOnly"));
            Assert.True(vm.ShowHiddenFiles);
            Assert.Single(vm.Entries, e => e.Name == ".AME");
            Assert.False(vm.IsHiddenOnlyEmpty);
            vm.ToggleShowHiddenFilesCommand.Execute(null);
            Assert.False(vm.ShowHiddenFiles);
            Assert.True(vm.IsHiddenOnlyEmpty);
            Assert.False(vm.IsEmptyDirectory);
            vm.ToggleShowHiddenFilesCommand.Execute(null);
            Assert.True(vm.ShowHiddenFiles);
            Assert.False(vm.IsHiddenOnlyEmpty);
            Assert.Single(vm.Entries, e => e.Name == ".AME");

            // 2. Host drop into protected root is rejected immediately with feedback.
            var tmpFile = Path.GetTempFileName();
            try
            {
                await vm.HandleHostFileDropAsync([tmpFile], RemotePath.Root);
                Assert.Contains("read-only or restricted", vm.OperationFeedback, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                File.Delete(tmpFile);
            }

            // 3. Remote drop into protected system root is rejected immediately.
            var notes = vm.Entries.First();
            Assert.False(vm.RequestDragDropChoice([notes], RemotePath.Create("/system")));

            // 4. Exiting Advanced Mode clears Root Browser and Root Write flags cleanly.
            workspace.IsAdvancedMode = true;
            vm.IsRootBrowserActive = true;
            vm.IsRootWriteEnabled = true;
            workspace.IsAdvancedMode = false;
            Assert.False(vm.IsRootBrowserActive);
            Assert.False(vm.IsRootWriteEnabled);
        }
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

        public IImage? DecodeVideoThumbnail(string localVideoPath, int decodeWidth = 96) =>
            !string.IsNullOrWhiteSpace(localVideoPath) ? new FakeDisposableImage() : null;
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
        public Dictionary<string, string> StagedVideoPaths { get; } = new(StringComparer.Ordinal);
        public ErrorInfo? NextStageFailure { get; set; }
        public List<(string Serial, RemotePath Path)> StagedRequests { get; } = [];
        public List<(string Serial, RemotePath Path)> ThumbnailRequests { get; } = [];
        public List<(string Serial, RemotePath Path)> VideoThumbnailRequests { get; } = [];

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

        public Task<Result<string>> StageVideoForThumbnailAsync(
            string serial,
            RemotePath remotePath,
            long knownSizeBytes,
            DateTimeOffset? modifiedAt,
            CancellationToken cancellationToken = default)
        {
            VideoThumbnailRequests.Add((serial, remotePath));
            if (StagedVideoPaths.TryGetValue(remotePath.Value, out var path))
            {
                return Task.FromResult(Result<string>.Success(path));
            }

            return Task.FromResult(Result<string>.Failure(ErrorCode.CommandFailed, "No video"));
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

    private sealed class StubClipboardService : IClipboardService
    {
        public string? LastText { get; private set; }
        public Task<bool> SetTextAsync(string text, CancellationToken cancellationToken = default)
        {
            LastText = text;
            return Task.FromResult(true);
        }
    }

    private sealed class StubMaintenanceService : IDeviceMaintenanceService
    {
        private static OperationRecord Op() => new()
        {
            Id = Guid.NewGuid(),
            Name = "Stub",
            Category = OperationCategory.Diagnostics,
            Risk = RiskLevel.Low,
            State = OperationState.Completed,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        public Task<(OperationRecord Record, Result<IReadOnlyList<AndroidDevice>> Outcome)> ScanDevicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult((Op(), Result<IReadOnlyList<AndroidDevice>>.Success([])));
        public Task<(OperationRecord Record, Result<IReadOnlyList<ToolInfo>> Outcome)> RedetectToolsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult((Op(), Result<IReadOnlyList<ToolInfo>>.Success([])));
        public Task<(OperationRecord Record, Result Outcome)> StartAdbServerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult((Op(), Result.Success()));
        public Task<(OperationRecord Record, Result Outcome)> RestartAdbServerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult((Op(), Result.Success()));
        public Task<(OperationRecord Record, Result Outcome)> RebootDeviceAsync(string serial, RebootMode mode, CancellationToken cancellationToken = default) =>
            Task.FromResult((Op(), Result.Success()));
        public Task<(OperationRecord Record, Result<IReadOnlyList<MdnsWirelessService>> Outcome)> DiscoverWirelessServicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult((Op(), Result<IReadOnlyList<MdnsWirelessService>>.Success([])));
        public Task<(OperationRecord Record, Result<string> Outcome)> PairWirelessDeviceAsync(string endpointText, string pairingCodeText, CancellationToken cancellationToken = default) =>
            Task.FromResult((Op(), Result<string>.Success("ok")));
        public Task<(OperationRecord Record, Result<string> Outcome)> ConnectWirelessDeviceAsync(string endpointText, CancellationToken cancellationToken = default) =>
            Task.FromResult((Op(), Result<string>.Success("ok")));
        public Task<(OperationRecord Record, Result<string> Outcome)> DisconnectWirelessDeviceAsync(string endpointText, CancellationToken cancellationToken = default) =>
            Task.FromResult((Op(), Result<string>.Success("ok")));
    }

    private sealed class SimpleBrowseFileManagerService : IFileManagerService
    {
        public List<RemotePath> CreatedFiles { get; } = [];
        public List<(IReadOnlyList<RemotePath> Sources, RemotePath Destination)> CopyCalls { get; } = [];
        public List<(IReadOnlyList<RemotePath> Sources, RemotePath Destination)> MoveCalls { get; } = [];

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
            IReadOnlyList<AdbSyncEntry> entries = directoryPath.Value switch
            {
                "/storage/emulated/0" =>
                [
                    new AdbSyncEntry { Name = "DCIM", FullPath = "/storage/emulated/0/DCIM", Mode = AdbSyncEntry.DirectoryMode | 0x1FDu, IsProtocolV2 = true },
                    new AdbSyncEntry { Name = "clip.mp4", FullPath = "/storage/emulated/0/clip.mp4", Mode = AdbSyncEntry.RegularFileMode | 0x1A4u, Size = 120_000, ModifiedAt = DateTimeOffset.UtcNow, IsProtocolV2 = true },
                    new AdbSyncEntry { Name = "photo.jpg", FullPath = "/storage/emulated/0/photo.jpg", Mode = AdbSyncEntry.RegularFileMode | 0x1A4u, Size = 42_000, ModifiedAt = DateTimeOffset.UtcNow, IsProtocolV2 = true },
                    new AdbSyncEntry { Name = "notes.txt", FullPath = "/storage/emulated/0/notes.txt", Mode = AdbSyncEntry.RegularFileMode | 0x1A4u, Size = 128, ModifiedAt = DateTimeOffset.UtcNow, IsProtocolV2 = true },
                    new AdbSyncEntry { Name = ".nomedia", FullPath = "/storage/emulated/0/.nomedia", Mode = AdbSyncEntry.RegularFileMode | 0x1A4u, Size = 0, ModifiedAt = DateTimeOffset.UtcNow, IsProtocolV2 = true },
                ],
                "/storage/emulated/0/HiddenOnly" =>
                [
                    new AdbSyncEntry { Name = ".AME", FullPath = "/storage/emulated/0/HiddenOnly/.AME", Mode = AdbSyncEntry.DirectoryMode | 0x1FDu, IsProtocolV2 = true },
                ],
                _ => [],
            };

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

        public Task<(OperationRecord Record, Result<RemotePath> Outcome)> CreateFileAsync(string serial, RemotePath parentDirectory, string fileName, CancellationToken cancellationToken = default)
        {
            var created = parentDirectory.Combine(fileName);
            CreatedFiles.Add(created);
            return Task.FromResult((MakeOp(), Result<RemotePath>.Success(created)));
        }

        public Task<(OperationRecord Record, Result<int> Outcome)> CopyAsync(string serial, IReadOnlyList<RemotePath> sourcePaths, RemotePath destinationDirectory, TransferConflictPolicy conflictPolicy = TransferConflictPolicy.Rename, CancellationToken cancellationToken = default)
        {
            CopyCalls.Add((sourcePaths, destinationDirectory));
            return Task.FromResult((MakeOp(), Result<int>.Success(sourcePaths.Count)));
        }

        public Task<(OperationRecord Record, Result<int> Outcome)> MoveAsync(string serial, IReadOnlyList<RemotePath> sourcePaths, RemotePath destinationDirectory, TransferConflictPolicy conflictPolicy = TransferConflictPolicy.Skip, CancellationToken cancellationToken = default)
        {
            MoveCalls.Add((sourcePaths, destinationDirectory));
            return Task.FromResult((MakeOp(), Result<int>.Success(sourcePaths.Count)));
        }

        public Task<(OperationRecord Record, Result<RemotePath> Outcome)> RenameAsync(string serial, RemotePath sourcePath, string newName, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(OperationRecord Record, Result<int> Outcome)> DeleteAsync(string serial, IReadOnlyList<RemotePath> targetPaths, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        private static OperationRecord MakeOp() => new()
        {
            Id = Guid.NewGuid(),
            Name = "Stub",
            Category = OperationCategory.FileTransfer,
            Risk = RiskLevel.Low,
            State = OperationState.Completed,
            CreatedAt = DateTimeOffset.UtcNow,
        };
    }
}
