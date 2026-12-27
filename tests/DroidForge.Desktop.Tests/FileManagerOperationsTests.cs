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
using Xunit;

namespace DroidForge.Desktop.Tests;

public sealed class FileManagerOperationsTests
{
    [Fact]
    public async Task Upload_PickerCancelled_DoesNotEnqueueTransfer()
    {
        var (vm, _, queue, _, picker) = await CreateLoadedHarnessAsync();
        using var _ = vm;

        picker.NextUploadFile = null; // User cancelled native file picker
        await vm.UploadFileCommand.ExecuteAsync(null);

        Assert.Empty(queue.EnqueuedUploads);
        Assert.Contains("cancelled", vm.OperationFeedback, StringComparison.OrdinalIgnoreCase);
        Assert.False(vm.IsOperationFeedbackError);
    }

    [Fact]
    public async Task Upload_PickerSuccess_EnqueuesViaQueue_AndReportsCompletionOnlyWhenQueueConfirms()
    {
        var (vm, fmService, queue, _, picker) = await CreateLoadedHarnessAsync();
        using var _ = vm;

        picker.NextUploadFile = @"E:\host\firmware_notes.txt";
        await vm.UploadFileCommand.ExecuteAsync(null);

        var enqueued = Assert.Single(queue.EnqueuedUploads);
        Assert.Equal("DEV_A", enqueued.Serial);
        Assert.Equal(@"E:\host\firmware_notes.txt", enqueued.HostSource);
        Assert.Equal("/storage/emulated/0", enqueued.RemoteDir.Value);
        Assert.Equal(TransferConflictPolicy.Skip, enqueued.Policy);

        // Must NOT claim completion yet — only queued!
        Assert.Contains("queued", vm.OperationFeedback, StringComparison.OrdinalIgnoreCase);
        Assert.False(vm.IsOperationFeedbackSuccess);

        // Queue signals Running -> still not completed
        var job = queue.Jobs.Single();
        queue.PublishUpdate(job with { State = TransferJobState.Running, TotalBytes = 1000, TransferredBytes = 500 });
        Assert.Contains("50%", vm.OperationFeedback, StringComparison.Ordinal);
        Assert.False(vm.IsOperationFeedbackSuccess);

        // Queue confirms Completed -> NOW UI reports completion with integrity status and refreshes listing!
        var listsBefore = fmService.ListCalls;
        queue.PublishUpdate(job with
        {
            State = TransferJobState.Completed,
            TotalBytes = 1000,
            TransferredBytes = 1000,
            IntegrityStatus = TransferIntegrityStatus.HashCalculated,
        });
        Assert.True(vm.IsOperationFeedbackSuccess);
        Assert.Contains("HashCalculated", vm.OperationFeedback, StringComparison.Ordinal);
        Assert.True(fmService.ListCalls > listsBefore);
    }

    [Fact]
    public async Task Upload_FailureAndPartialUploadState_SurfaceExplicitPartialUploadWarning()
    {
        var (vm, _, queue, _, picker) = await CreateLoadedHarnessAsync();
        using var _ = vm;

        // 1. Enqueue-time validation failure
        picker.NextUploadFile = @"E:\host\doc.bin";
        queue.NextUploadFailure = new ErrorInfo(ErrorCode.PermissionDenied, "Read-only system hierarchy.");
        await vm.UploadFileCommand.ExecuteAsync(null);
        Assert.True(vm.IsOperationFeedbackError);
        Assert.Contains("Read-only", vm.OperationFeedback, StringComparison.OrdinalIgnoreCase);

        // 2. Mid-stream upload disconnect -> Failed with explicit PartialFileState!
        queue.NextUploadFailure = null;
        await vm.UploadFileCommand.ExecuteAsync(null);
        var job = queue.Jobs.Last();

        queue.PublishUpdate(job with
        {
            State = TransferJobState.Failed,
            ErrorMessage = "Device disconnected before OKAY acknowledgement.",
            PartialFileState = "Upload failed before device OKAY acknowledgement; remote destination should be treated as incomplete.",
        });

        Assert.True(vm.IsOperationFeedbackError);
        Assert.True(vm.HasPartialUploadNotice);
        Assert.Contains("incomplete", vm.PartialUploadNotice, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Download_PickerCancelledAndSuccessAndConflictPolicies_RouteThroughPersistentQueue()
    {
        var (vm, _, queue, _, picker) = await CreateLoadedHarnessAsync();
        using var _ = vm;

        // Selecting a folder now enables Download ("Download Folder...")!
        vm.SelectedEntry = vm.Entries.Single(e => e.Name == "Download");
        Assert.True(vm.CanDownload);
        Assert.Equal("Download Folder...", vm.DownloadButtonLabel);

        // Selecting a regular file enables Download
        vm.SelectedEntry = vm.Entries.Single(e => e.Name == "readme.txt");
        Assert.True(vm.CanDownload);
        Assert.Equal("Download...", vm.DownloadButtonLabel);

        // 1. Picker cancelled -> does not enqueue
        picker.NextDestinationFolder = null;
        await vm.DownloadSelectedCommand.ExecuteAsync(null);
        Assert.Empty(queue.EnqueuedDownloads);
        Assert.Contains("cancelled", vm.OperationFeedback, StringComparison.OrdinalIgnoreCase);

        // 2. Select OverwriteWithConfirmation policy & pick folder -> enqueues with exact policy & device
        vm.SelectedConflictPolicyOption = vm.ConflictPolicies.Single(p => p.Policy == TransferConflictPolicy.OverwriteWithConfirmation);
        var hostDestDir = Path.Combine(Path.GetTempPath(), "droidforge-dl-test");
        picker.NextDestinationFolder = hostDestDir;
        await vm.DownloadSelectedCommand.ExecuteAsync(null);

        var dl = Assert.Single(queue.EnqueuedDownloads);
        Assert.Equal("DEV_A", dl.Serial);
        Assert.Equal("/storage/emulated/0/readme.txt", dl.RemoteSource.Value);
        Assert.Equal(Path.GetFullPath(hostDestDir), dl.HostDestDir);
        Assert.Equal(TransferConflictPolicy.OverwriteWithConfirmation, dl.Policy);
        Assert.False(vm.IsOperationFeedbackSuccess);

        // 3. Queue reports Cancelled (e.g. overwrite confirmation declined) -> warning feedback
        var job = queue.Jobs.Single();
        queue.PublishUpdate(job with
        {
            State = TransferJobState.Cancelled,
            ErrorMessage = "Overwrite declined by user.",
            PartialFileState = "Overwrite declined; existing destination was preserved untouched.",
        });
        Assert.True(vm.IsOperationFeedbackWarning);
        Assert.Contains("declined", vm.OperationFeedback, StringComparison.OrdinalIgnoreCase);

        // 4. Rename policy propagates accurately too
        vm.SelectedConflictPolicyOption = vm.ConflictPolicies.Single(p => p.Policy == TransferConflictPolicy.Rename);
        await vm.DownloadSelectedCommand.ExecuteAsync(null);
        Assert.Equal(TransferConflictPolicy.Rename, queue.EnqueuedDownloads.Last().Policy);
    }

    [Fact]
    public async Task CreateDirectory_SuccessAndFailure_UsesFileManagerServiceAndRefreshes()
    {
        var (vm, fmService, _, _, _) = await CreateLoadedHarnessAsync();
        using var _ = vm;

        vm.BeginCreateFolderCommand.Execute(null);
        Assert.True(vm.IsCreatingFolder);
        Assert.True(vm.IsInlineEditorOpen);

        // Failure case keeps inline editor open so user can fix input
        fmService.NextCreateFailure = new ErrorInfo(ErrorCode.ValidationFailed, "Folder already exists.");
        vm.InlineNameInput = "ExistingDir";
        await vm.SubmitInlineEditorCommand.ExecuteAsync(null);
        Assert.True(vm.IsOperationFeedbackError);
        Assert.Contains("already exists", vm.OperationFeedback, StringComparison.OrdinalIgnoreCase);
        Assert.True(vm.IsCreatingFolder);

        // Success case closes editor and refreshes directory
        fmService.NextCreateFailure = null;
        var listBefore = fmService.ListCalls;
        vm.InlineNameInput = "Projects2026";
        await vm.SubmitInlineEditorCommand.ExecuteAsync(null);

        Assert.False(vm.IsInlineEditorOpen);
        Assert.True(vm.IsOperationFeedbackSuccess);
        Assert.Contains("Projects2026", vm.OperationFeedback, StringComparison.Ordinal);
        Assert.Single(fmService.CreatedDirectories, d => d == ("DEV_A", "/storage/emulated/0", "Projects2026"));
        Assert.True(fmService.ListCalls > listBefore);
    }

    [Fact]
    public async Task Rename_SuccessAndFailure_UsesFileManagerServiceAndRefreshes()
    {
        var (vm, fmService, _, _, _) = await CreateLoadedHarnessAsync();
        using var _ = vm;

        vm.SelectedEntry = vm.Entries.Single(e => e.Name == "readme.txt");
        vm.BeginRenameCommand.Execute(null);
        Assert.True(vm.IsRenamingItem);
        Assert.Equal("readme.txt", vm.InlineNameInput);

        // Failure case
        fmService.NextRenameFailure = new ErrorInfo(ErrorCode.ValidationFailed, "Target already exists.");
        vm.InlineNameInput = "clash.txt";
        await vm.SubmitInlineEditorCommand.ExecuteAsync(null);
        Assert.True(vm.IsOperationFeedbackError);
        Assert.True(vm.IsRenamingItem);

        // Success case
        fmService.NextRenameFailure = null;
        var listBefore = fmService.ListCalls;
        vm.InlineNameInput = "readme_v2.txt";
        await vm.SubmitInlineEditorCommand.ExecuteAsync(null);

        Assert.False(vm.IsInlineEditorOpen);
        Assert.True(vm.IsOperationFeedbackSuccess);
        Assert.Single(fmService.RenamedItems, r => r == ("DEV_A", "/storage/emulated/0/readme.txt", "readme_v2.txt"));
        Assert.True(fmService.ListCalls > listBefore);
    }

    [Fact]
    public async Task Delete_ConfirmationDeclinedAndAccepted_HandlesFilesAndDirectoriesSafely()
    {
        var (vm, fmService, _, _, _) = await CreateLoadedHarnessAsync();
        using var _ = vm;

        // 1. Delete file with confirmation declined -> preserved, NOT an error!
        vm.SelectedEntry = vm.Entries.Single(e => e.Name == "readme.txt");
        Assert.Equal("Delete File...", vm.DeleteButtonLabel);
        fmService.NextDeleteFailure = new ErrorInfo(ErrorCode.ConfirmationDeclined, "Operation declined by user.");
        await vm.DeleteSelectedCommand.ExecuteAsync(null);

        Assert.False(vm.IsOperationFeedbackError);
        Assert.Contains("preserved", vm.OperationFeedback, StringComparison.OrdinalIgnoreCase);

        // 2. Delete directory with confirmation accepted -> calls DeleteAsync with exact remote folder path and refreshes!
        vm.SelectedEntry = vm.Entries.Single(e => e.Name == "Download");
        Assert.Equal("Delete Folder...", vm.DeleteButtonLabel);
        fmService.NextDeleteFailure = null;
        var listBefore = fmService.ListCalls;
        await vm.DeleteSelectedCommand.ExecuteAsync(null);

        Assert.True(vm.IsOperationFeedbackSuccess);
        Assert.Contains("Deleted 'Download'", vm.OperationFeedback, StringComparison.Ordinal);
        Assert.Single(fmService.DeletedBatches, b => b.Serial == "DEV_A" && b.Paths.Single().Value == "/storage/emulated/0/Download");
        Assert.True(fmService.ListCalls > listBefore);
    }

    [Fact]
    public async Task DeviceSwitchDuringHostPicker_AbortsWithoutRedirectingUploadOrDownload()
    {
        var (vm, _, queue, registry, picker) = await CreateLoadedHarnessAsync();
        using var _ = vm;

        var pickerOpened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePicker = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        picker.OnPickUploadHook = _ =>
        {
            pickerOpened.TrySetResult();
            return releasePicker.Task;
        };

        var uploadTask = vm.UploadFileCommand.ExecuteAsync(null);
        await pickerOpened.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // User switches from DEV_A to DEV_B while the host file picker is open!
        registry.SetDevices(CreateOnlineDevice("DEV_A", "Device A"), CreateOnlineDevice("DEV_B", "Device B"));
        registry.SelectDevice("DEV_B");

        // Picker returns a file path -> MUST abort cleanly and NEVER enqueue onto DEV_B or DEV_A!
        releasePicker.TrySetResult(@"E:\host\secret.txt");
        await uploadTask;

        Assert.Empty(queue.EnqueuedUploads);
        Assert.True(vm.IsOperationFeedbackWarning);
        Assert.Contains("changed", vm.OperationFeedback, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DeviceDisconnectDuringDeleteOperation_CancelsAndDisablesFurtherMutations()
    {
        var (vm, fmService, _, registry, _) = await CreateLoadedHarnessAsync();
        using var _ = vm;

        var deleteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deleteCancelled = false;
        fmService.OnDeleteHook = async ct =>
        {
            deleteStarted.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                deleteCancelled = true;
                throw;
            }
        };

        vm.SelectedEntry = vm.Entries.Single(e => e.Name == "readme.txt");
        var delTask = vm.DeleteSelectedCommand.ExecuteAsync(null);
        await deleteStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Device disconnects mid-delete!
        registry.SetDevices(CreateOnlineDevice("DEV_A", "Device A") with { Status = DeviceStatus.Offline });
        await delTask;

        Assert.True(deleteCancelled);
        Assert.False(vm.IsDeviceBrowsable);
        Assert.False(vm.CanUpload);
        Assert.False(vm.CanDownload);
        Assert.False(vm.CanCreateDirectory);
        Assert.False(vm.CanRename);
        Assert.False(vm.CanDelete);
    }

    [Fact]
    public async Task ReadOnlyDirectory_DisablesUploadCreateRenameDelete_WhileAllowingRegularFileDownload()
    {
        var (vm, _, _, _, _) = await CreateLoadedHarnessAsync();
        using var _ = vm;

        await vm.NavigateToPathAsync(RemotePath.Create("/system"));
        Assert.True(vm.IsAccessReadOnly);
        Assert.False(vm.CanUpload);
        Assert.False(vm.CanCreateDirectory);
        Assert.False(vm.CanRename);
        Assert.False(vm.CanDelete);

        // Selecting a regular file on a read-only partition still permits read-only download!
        vm.SelectedEntry = vm.Entries.Single(e => e.Name == "build.prop");
        Assert.True(vm.CanDownload);
        Assert.False(vm.CanRename);
        Assert.False(vm.CanDelete);
    }

    [Fact]
    public async Task MultiSelect_ToggleSelectAllClearAndCapabilityGating_BehavesCorrectly()
    {
        var (vm, fmService, _, _, _) = await CreateLoadedHarnessAsync();
        using var _ = vm;

        fmService.ExtraEntries.Add(new AdbSyncEntry { Name = "photo.jpg", FullPath = "/storage/emulated/0/photo.jpg", Mode = AdbSyncEntry.RegularFileMode | 0x1A4u, Size = 2048, ModifiedAt = DateTimeOffset.UtcNow, IsProtocolV2 = true });
        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(3, vm.Entries.Count);

        var folder = vm.Entries.Single(e => e.Name == "Download");
        var file1 = vm.Entries.Single(e => e.Name == "readme.txt");
        var file2 = vm.Entries.Single(e => e.Name == "photo.jpg");

        // Toggle multiple items individually via checkbox-style selection
        vm.ToggleEntrySelection(folder);
        Assert.Equal(1, vm.SelectedCount);
        Assert.True(folder.IsSelected);
        Assert.True(vm.CanRename);
        Assert.True(vm.CanOpenSelected);
        Assert.True(vm.CanDownload);
        Assert.Equal("Download Folder...", vm.DownloadButtonLabel);
        Assert.Equal("Delete Folder...", vm.DeleteButtonLabel);

        vm.ToggleEntrySelection(file1);
        Assert.Equal(2, vm.SelectedCount);
        Assert.True(vm.HasMultipleSelected);
        Assert.True(folder.IsSelected && file1.IsSelected);
        Assert.False(vm.CanRename);          // Rename disabled for multi-select
        Assert.False(vm.CanOpenSelected);    // Open disabled for multi-select
        Assert.True(vm.CanDownload);         // folder + file -> both downloadable!
        Assert.True(vm.CanDelete);
        Assert.Equal("Download 2 Items...", vm.DownloadButtonLabel);
        Assert.Equal("Delete 2 Items...", vm.DeleteButtonLabel);
        Assert.Contains("2 selected", vm.SelectionSummaryText, StringComparison.Ordinal);

        // Select All selects every visible entry
        vm.SelectAllCommand.Execute(null);
        Assert.Equal(3, vm.SelectedCount);
        Assert.True(vm.AllVisibleSelected);
        Assert.True(file2.IsSelected);
        Assert.Equal("Download 3 Items...", vm.DownloadButtonLabel);
        Assert.Equal("Delete 3 Items...", vm.DeleteButtonLabel);

        // Clear Selection empties selection cleanly
        vm.ClearSelectionCommand.Execute(null);
        Assert.Equal(0, vm.SelectedCount);
        Assert.False(vm.HasSelection);
        Assert.Null(vm.SelectedEntry);
        Assert.All(vm.Entries, e => Assert.False(e.IsSelected));
    }

    [Fact]
    public async Task MultiSelect_BatchDelete_SendsAllSelectedFilesAndFoldersInSingleConfirmedOperation()
    {
        var (vm, fmService, _, _, _) = await CreateLoadedHarnessAsync();
        using var _ = vm;

        fmService.ExtraEntries.Add(new AdbSyncEntry { Name = "Archive", FullPath = "/storage/emulated/0/Archive", Mode = AdbSyncEntry.DirectoryMode | 0x1EDu, Size = 4096, IsProtocolV2 = true });
        await vm.RefreshCommand.ExecuteAsync(null);

        vm.SelectAllCommand.Execute(null);
        Assert.Equal(3, vm.SelectedCount);

        // 1. Declined confirmation preserves all 3 selected items with plural feedback
        fmService.NextDeleteFailure = new ErrorInfo(ErrorCode.ConfirmationDeclined, "User declined.");
        await vm.DeleteSelectedCommand.ExecuteAsync(null);
        Assert.Empty(fmService.DeletedBatches);
        Assert.Contains("3 selected items", vm.OperationFeedback, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("preserved", vm.OperationFeedback, StringComparison.OrdinalIgnoreCase);

        // 2. Confirmed batch delete sends all 3 paths (2 folders + 1 file) in ONE DeleteAsync call
        fmService.NextDeleteFailure = null;
        await vm.DeleteSelectedCommand.ExecuteAsync(null);
        var batch = Assert.Single(fmService.DeletedBatches);
        Assert.Equal("DEV_A", batch.Serial);
        Assert.Equal(3, batch.Paths.Count);
        Assert.Contains(batch.Paths, p => p.Value == "/storage/emulated/0/Download");
        Assert.Contains(batch.Paths, p => p.Value == "/storage/emulated/0/Archive");
        Assert.Contains(batch.Paths, p => p.Value == "/storage/emulated/0/readme.txt");
        Assert.True(vm.IsOperationFeedbackSuccess);
        Assert.Contains("Deleted 3 item(s)", vm.OperationFeedback, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MultiSelect_BatchDownload_QueuesAllSelectedFilesAndFoldersRecursively()
    {
        var (vm, fmService, queue, _, picker) = await CreateLoadedHarnessAsync();
        using var _ = vm;

        fmService.ExtraEntries.Add(new AdbSyncEntry { Name = "notes.md", FullPath = "/storage/emulated/0/notes.md", Mode = AdbSyncEntry.RegularFileMode | 0x1A4u, Size = 512, IsProtocolV2 = true });
        await vm.RefreshCommand.ExecuteAsync(null);

        // Select all 3 items (1 folder + 2 regular files)
        vm.SelectAllCommand.Execute(null);
        vm.SelectedConflictPolicyOption = vm.ConflictPolicies.Single(p => p.Policy == TransferConflictPolicy.Rename);
        picker.NextDestinationFolder = Path.Combine(Path.GetTempPath(), "droidforge-batch-dl-test");

        await vm.DownloadSelectedCommand.ExecuteAsync(null);

        Assert.Equal(3, queue.EnqueuedDownloads.Count);
        Assert.Contains(queue.EnqueuedDownloads, d => d.RemoteSource.Value == "/storage/emulated/0/readme.txt" && d.Policy == TransferConflictPolicy.Rename);
        Assert.Contains(queue.EnqueuedDownloads, d => d.RemoteSource.Value == "/storage/emulated/0/notes.md" && d.Policy == TransferConflictPolicy.Rename);
        Assert.Contains(queue.EnqueuedDownloads, d => d.RemoteSource.Value == "/storage/emulated/0/Download/sample.pdf" && d.Policy == TransferConflictPolicy.Rename);
        Assert.False(vm.IsOperationFeedbackError);
        Assert.Contains("Queued 3 file(s)", vm.OperationFeedback, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MultiFileUpload_QueuesAllPickedLocalFilesThroughPersistentQueue()
    {
        var (vm, _, queue, _, picker) = await CreateLoadedHarnessAsync();
        using var _ = vm;

        picker.NextUploadFiles = [@"E:\host\a.bin", @"E:\host\b.bin", @"E:\host\c.bin"];
        vm.SelectedConflictPolicyOption = vm.ConflictPolicies.Single(p => p.Policy == TransferConflictPolicy.Rename);

        await vm.UploadFileCommand.ExecuteAsync(null);

        Assert.Equal(3, queue.EnqueuedUploads.Count);
        Assert.All(queue.EnqueuedUploads, u => Assert.Equal(TransferConflictPolicy.Rename, u.Policy));
        Assert.False(vm.IsOperationFeedbackSuccess); // Queued only, never falsely completed
        Assert.Contains("Queued 3 files", vm.OperationFeedback, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SearchFilterAndSort_PreservesVisibleSelectionAndSupportsCollapsibleTransferQueue()
    {
        var (vm, fmService, _, _, _) = await CreateLoadedHarnessAsync();
        using var _ = vm;

        fmService.ExtraEntries.Add(new AdbSyncEntry { Name = "zeta.log", FullPath = "/storage/emulated/0/zeta.log", Mode = AdbSyncEntry.RegularFileMode | 0x1A4u, Size = 8192, IsProtocolV2 = true });
        await vm.RefreshCommand.ExecuteAsync(null);

        var readme = vm.Entries.Single(e => e.Name == "readme.txt");
        vm.ToggleEntrySelection(readme);
        Assert.Equal(1, vm.SelectedCount);

        // Filter matching readme.txt keeps it visible and selected
        vm.SearchQuery = "read";
        Assert.Single(vm.Entries);
        Assert.Equal("readme.txt", vm.Entries[0].Name);
        Assert.Equal(1, vm.SelectedCount);
        Assert.False(vm.IsFilteredEmpty);

        // Non-matching filter shows IsFilteredEmpty without misreporting directory as empty
        vm.SearchQuery = "nonexistent_xyz";
        Assert.Empty(vm.Entries);
        Assert.True(vm.IsFilteredEmpty);
        Assert.False(vm.IsEmptyDirectory);

        vm.ClearSearchCommand.Execute(null);
        Assert.Equal(3, vm.Entries.Count);

        // Sort by Size descending puts larger file (zeta.log 8192) before readme.txt (1024), folders grouped first
        vm.SortByCommand.Execute("Size");
        Assert.Equal(FileSortColumn.Size, vm.SortColumn);
        Assert.False(vm.SortAscending);
        Assert.Equal("Download", vm.Entries[0].Name);
        Assert.Equal("zeta.log", vm.Entries[1].Name);
        Assert.Equal("readme.txt", vm.Entries[2].Name);

        // Transfer Queue collapse/expand toggle works cleanly
        Assert.True(vm.TransferQueue.IsExpanded);
        vm.TransferQueue.ToggleExpandedCommand.Execute(null);
        Assert.False(vm.TransferQueue.IsExpanded);
        Assert.Equal("▸", vm.TransferQueue.ExpandToggleGlyph);

        // Storage Roots left panel starts minimized to compact icon rail (62px) and expands cleanly (248px)
        Assert.False(vm.IsRootsPaneExpanded);
        Assert.Equal(62, vm.RootsPaneWidth);
        vm.ToggleRootsPaneCommand.Execute(null);
        Assert.True(vm.IsRootsPaneExpanded);
        Assert.Equal(248, vm.RootsPaneWidth);

        // Vector icon classification assigns distinct icons per file category
        var sampleEntries = new (string Name, uint Mode, FileVisualCategory Expected)[]
        {
            ("DCIM", AdbSyncEntry.DirectoryMode | 0x1EDu, FileVisualCategory.Folder),
            ("photo.jpg", AdbSyncEntry.RegularFileMode | 0x1A4u, FileVisualCategory.Image),
            ("clip.mp4", AdbSyncEntry.RegularFileMode | 0x1A4u, FileVisualCategory.Video),
            ("track.mp3", AdbSyncEntry.RegularFileMode | 0x1A4u, FileVisualCategory.Audio),
            ("app.apk", AdbSyncEntry.RegularFileMode | 0x1A4u, FileVisualCategory.Apk),
            ("backup.zip", AdbSyncEntry.RegularFileMode | 0x1A4u, FileVisualCategory.Archive),
            ("notes.pdf", AdbSyncEntry.RegularFileMode | 0x1A4u, FileVisualCategory.Document),
            ("config.json", AdbSyncEntry.RegularFileMode | 0x1A4u, FileVisualCategory.Code),
            ("sdcard", AdbSyncEntry.SymlinkMode | 0x1FFu, FileVisualCategory.Symlink),
        };
        foreach (var (name, mode, expected) in sampleEntries)
        {
            var entry = new AdbSyncEntry { Name = name, FullPath = $"/storage/emulated/0/{name}", Mode = mode, IsProtocolV2 = true };
            var cat = FileManagerIconLibrary.ClassifyEntry(entry);
            Assert.Equal(expected, cat);
            Assert.False(string.IsNullOrWhiteSpace(FileManagerIconLibrary.ForCategoryData(cat)));
        }
    }

    private static async Task<(
        FileManagerViewModel Vm,
        OpsFakeFileManagerService FmService,
        StubTransferQueueService Queue,
        OpsFakeDeviceRegistry Registry,
        StubHostFilePicker Picker)> CreateLoadedHarnessAsync()
    {
        var fmService = new OpsFakeFileManagerService();
        var queue = new StubTransferQueueService();
        var registry = new OpsFakeDeviceRegistry();
        var workspace = new WorkspaceContext();
        var picker = new StubHostFilePicker();

        registry.SetDevices(CreateOnlineDevice("DEV_A", "Galaxy S20 FE"));
        var vm = new FileManagerViewModel(fmService, queue, registry, workspace, picker, new SyncDispatcher());
        await vm.LoadStorageRootsAsync();
        return (vm, fmService, queue, registry, picker);
    }

    private static AndroidDevice CreateOnlineDevice(string serial, string model) => new()
    {
        Serial = serial,
        Engine = DeviceEngine.Adb,
        Status = DeviceStatus.Online,
        Mode = DeviceMode.System,
        ConnectionType = ConnectionType.Usb,
        ListingModel = model,
        FirstSeen = DateTimeOffset.UtcNow,
        LastSeen = DateTimeOffset.UtcNow,
    };

    private sealed class SyncDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;
        public void Post(Action action) => action();
    }

    private sealed class OpsFakeDeviceRegistry : IDeviceRegistry
    {
        private List<AndroidDevice> _devices = [];

        public ConnectionState ConnectionState => new()
        {
            AdbTool = new ToolInfo { Kind = ToolKind.Adb, Status = ToolStatus.Available, Version = "37.0.0" },
            FastbootTool = new ToolInfo { Kind = ToolKind.Fastboot, Status = ToolStatus.Available, Version = "37.0.0" },
        };

        public IReadOnlyList<AndroidDevice> Devices => _devices;
        public AndroidDevice? SelectedDevice { get; private set; }
        public IReadOnlyList<DeviceSession> Sessions => [];
        public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices => [];
        public event EventHandler? StateChanged;

        public void SetDevices(params AndroidDevice[] devices)
        {
            _devices = [.. devices];
            SelectedDevice = SelectedDevice is not null
                ? _devices.FirstOrDefault(d => d.Serial == SelectedDevice.Serial) ?? _devices.FirstOrDefault()
                : _devices.FirstOrDefault();
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public void SelectDevice(string? serial)
        {
            SelectedDevice = serial is null ? null : _devices.FirstOrDefault(d => d.Serial == serial);
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AndroidDevice>>.Success(_devices));

        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
    }

    private sealed class OpsFakeFileManagerService : IFileManagerService
    {
        public int ListCalls { get; private set; }
        public ErrorInfo? NextCreateFailure { get; set; }
        public ErrorInfo? NextRenameFailure { get; set; }
        public ErrorInfo? NextDeleteFailure { get; set; }
        public Func<CancellationToken, Task>? OnDeleteHook { get; set; }

        public List<(string Serial, string Parent, string Name)> CreatedDirectories { get; } = [];
        public List<(string Serial, string Source, string NewName)> RenamedItems { get; } = [];
        public List<(string Serial, IReadOnlyList<RemotePath> Paths)> DeletedBatches { get; } = [];
        public List<AdbSyncEntry> ExtraEntries { get; } = [];

        public Task<Result<IReadOnlyList<StorageRootEntry>>> DiscoverStorageRootsAsync(string serial, bool includeAdvancedRoots = false, CancellationToken cancellationToken = default)
        {
            IReadOnlyList<StorageRootEntry> roots =
            [
                new()
                {
                    DisplayName = "Internal Shared Storage",
                    Path = RemotePath.Create("/storage/emulated/0"),
                    Kind = StorageRootKind.InternalShared,
                    AccessState = PathAccessState.Accessible,
                },
            ];
            return Task.FromResult(Result<IReadOnlyList<StorageRootEntry>>.Success(roots));
        }

        public Task<Result<DirectoryListingResult>> ListDirectoryAsync(string serial, RemotePath path, CancellationToken cancellationToken = default)
        {
            ListCalls++;
            var now = DateTimeOffset.UtcNow;
            if (path.Value == "/system")
            {
                return Task.FromResult(Result<DirectoryListingResult>.Success(new DirectoryListingResult
                {
                    Path = path,
                    UsedProtocolV2 = true,
                    Entries =
                    [
                        new AdbSyncEntry { Name = "build.prop", FullPath = "/system/build.prop", Mode = AdbSyncEntry.RegularFileMode | 0x1A4u, Size = 4096, ModifiedAt = now, IsProtocolV2 = true },
                    ],
                    Capability = new DirectoryCapabilityInfo
                    {
                        Path = path,
                        AccessState = PathAccessState.ReadOnly,
                        CanBrowse = true,
                        CanCreateDirectory = false,
                        CanUpload = false,
                        CanRename = false,
                        CanDelete = false,
                        RestrictionNotice = "Read-only mount (/system, erofs).",
                    },
                }));
            }

            if (path.Value == "/storage/emulated/0/Download")
            {
                return Task.FromResult(Result<DirectoryListingResult>.Success(new DirectoryListingResult
                {
                    Path = path,
                    UsedProtocolV2 = true,
                    Entries =
                    [
                        new AdbSyncEntry { Name = "sample.pdf", FullPath = "/storage/emulated/0/Download/sample.pdf", Mode = AdbSyncEntry.RegularFileMode | 0x1A4u, Size = 4096, ModifiedAt = now, IsProtocolV2 = true },
                    ],
                    Capability = new DirectoryCapabilityInfo
                    {
                        Path = path,
                        AccessState = PathAccessState.Accessible,
                        CanBrowse = true,
                        CanCreateDirectory = true,
                        CanUpload = true,
                        CanRename = true,
                        CanDelete = true,
                    },
                }));
            }

            var entries = new List<AdbSyncEntry>
            {
                new() { Name = "Download", FullPath = "/storage/emulated/0/Download", Mode = AdbSyncEntry.DirectoryMode | 0x1EDu, Size = 4096, ModifiedAt = now, IsProtocolV2 = true },
                new() { Name = "readme.txt", FullPath = "/storage/emulated/0/readme.txt", Mode = AdbSyncEntry.RegularFileMode | 0x1A4u, Size = 1024, ModifiedAt = now, IsProtocolV2 = true },
            };
            entries.AddRange(ExtraEntries);

            return Task.FromResult(Result<DirectoryListingResult>.Success(new DirectoryListingResult
            {
                Path = path,
                UsedProtocolV2 = true,
                Entries = entries,
                Capability = new DirectoryCapabilityInfo
                {
                    Path = path,
                    AccessState = PathAccessState.Accessible,
                    CanBrowse = true,
                    CanCreateDirectory = true,
                    CanUpload = true,
                    CanRename = true,
                    CanDelete = true,
                },
            }));
        }

        public Task<Result<AdbSyncEntry>> StatPathAsync(string serial, RemotePath path, bool followSymlinks = false, CancellationToken cancellationToken = default)
        {
            var now = DateTimeOffset.UtcNow;
            if (path.Value == "/storage/emulated/0/Download")
            {
                return Task.FromResult(Result<AdbSyncEntry>.Success(new AdbSyncEntry { Name = "Download", FullPath = path.Value, Mode = AdbSyncEntry.DirectoryMode | 0x1EDu, Size = 4096, ModifiedAt = now, IsProtocolV2 = true }));
            }

            if (path.Value == "/storage/emulated/0/readme.txt")
            {
                return Task.FromResult(Result<AdbSyncEntry>.Success(new AdbSyncEntry { Name = "readme.txt", FullPath = path.Value, Mode = AdbSyncEntry.RegularFileMode | 0x1A4u, Size = 1024, ModifiedAt = now, IsProtocolV2 = true }));
            }

            var extra = ExtraEntries.FirstOrDefault(e => string.Equals(e.FullPath, path.Value, StringComparison.Ordinal));
            return extra is not null
                ? Task.FromResult(Result<AdbSyncEntry>.Success(extra))
                : Task.FromResult(Result<AdbSyncEntry>.Failure(ErrorCode.CommandFailed, $"Not found: {path.Value}"));
        }

        public Task<(OperationRecord Record, Result<RemotePath> Outcome)> CreateDirectoryAsync(string serial, RemotePath parentDirectory, string folderName, CancellationToken cancellationToken = default)
        {
            var rec = MakeOp($"Create '{folderName}'", serial);
            if (NextCreateFailure is not null)
            {
                return Task.FromResult((rec, Result<RemotePath>.Failure(NextCreateFailure)));
            }

            CreatedDirectories.Add((serial, parentDirectory.Value, folderName));
            return Task.FromResult((rec, Result<RemotePath>.Success(parentDirectory.Combine(folderName))));
        }

        public Task<(OperationRecord Record, Result<RemotePath> Outcome)> RenameAsync(string serial, RemotePath sourcePath, string newName, CancellationToken cancellationToken = default)
        {
            var rec = MakeOp($"Rename '{sourcePath.FileName}'", serial);
            if (NextRenameFailure is not null)
            {
                return Task.FromResult((rec, Result<RemotePath>.Failure(NextRenameFailure)));
            }

            RenamedItems.Add((serial, sourcePath.Value, newName));
            return Task.FromResult((rec, Result<RemotePath>.Success(sourcePath.Parent.Combine(newName))));
        }

        public async Task<(OperationRecord Record, Result<int> Outcome)> DeleteAsync(string serial, IReadOnlyList<RemotePath> targetPaths, CancellationToken cancellationToken = default)
        {
            if (OnDeleteHook is not null)
            {
                await OnDeleteHook(cancellationToken).ConfigureAwait(false);
            }

            var rec = MakeOp("Delete", serial);
            if (NextDeleteFailure is not null)
            {
                return (rec, Result<int>.Failure(NextDeleteFailure));
            }

            DeletedBatches.Add((serial, targetPaths));
            return (rec, Result<int>.Success(targetPaths.Count));
        }

        private static OperationRecord MakeOp(string name, string serial) => new()
        {
            Id = Guid.NewGuid(),
            Name = name,
            Category = OperationCategory.FileTransfer,
            Risk = RiskLevel.Low,
            DeviceSerial = serial,
            State = OperationState.Completed,
            CreatedAt = DateTimeOffset.UtcNow,
        };
    }
}

internal sealed class StubHostFilePicker : IHostFilePicker
{
    public string? NextUploadFile { get; set; }
    public IReadOnlyList<string>? NextUploadFiles { get; set; }
    public string? NextDestinationFolder { get; set; }
    public Func<CancellationToken, Task<string?>>? OnPickUploadHook { get; set; }
    public Func<CancellationToken, Task<string?>>? OnPickDownloadHook { get; set; }

    public Task<string?> PickFileForUploadAsync(string title, CancellationToken cancellationToken = default) =>
        OnPickUploadHook is not null ? OnPickUploadHook(cancellationToken) : Task.FromResult(NextUploadFile);

    public async Task<IReadOnlyList<string>> PickFilesForUploadAsync(string title, CancellationToken cancellationToken = default)
    {
        if (NextUploadFiles is not null)
        {
            return NextUploadFiles;
        }

        var single = await PickFileForUploadAsync(title, cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(single) ? [] : [single];
    }

    public Task<string?> PickDestinationFolderAsync(string title, CancellationToken cancellationToken = default) =>
        OnPickDownloadHook is not null ? OnPickDownloadHook(cancellationToken) : Task.FromResult(NextDestinationFolder);
}

internal sealed class StubTransferQueueService : ITransferQueueService
{
    private readonly List<TransferJob> _jobs = [];

    public IReadOnlyList<TransferJob> Jobs => _jobs;
    public event EventHandler<TransferJob>? JobUpdated;

    public ErrorInfo? NextUploadFailure { get; set; }
    public ErrorInfo? NextDownloadFailure { get; set; }

    public List<(string Serial, string HostSource, RemotePath RemoteDir, TransferConflictPolicy Policy)> EnqueuedUploads { get; } = [];
    public List<(string Serial, RemotePath RemoteSource, string HostDestDir, TransferConflictPolicy Policy)> EnqueuedDownloads { get; } = [];

    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public void StartQueuedJobs() { }

    public Task<Result<TransferJob>> EnqueueDownloadAsync(
        string serial,
        RemotePath remoteSource,
        string hostDestinationDirectory,
        string? hostFileNameOverride = null,
        TransferConflictPolicy conflictPolicy = TransferConflictPolicy.Skip,
        string? expectedSha256 = null,
        CancellationToken cancellationToken = default)
    {
        if (NextDownloadFailure is not null)
        {
            return Task.FromResult(Result<TransferJob>.Failure(NextDownloadFailure));
        }

        EnqueuedDownloads.Add((serial, remoteSource, hostDestinationDirectory, conflictPolicy));
        var job = new TransferJob
        {
            Id = Guid.NewGuid(),
            DeviceSerial = serial,
            Direction = TransferDirection.Download,
            SourcePath = remoteSource.Value,
            DestinationPath = Path.Combine(hostDestinationDirectory, hostFileNameOverride ?? remoteSource.FileName),
            State = TransferJobState.Queued,
            ConflictPolicy = conflictPolicy,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        _jobs.Add(job);
        return Task.FromResult(Result<TransferJob>.Success(job));
    }

    public Task<Result<TransferJob>> EnqueueUploadAsync(
        string serial,
        string hostSourceFile,
        RemotePath remoteDestinationDirectory,
        string? remoteFileNameOverride = null,
        TransferConflictPolicy conflictPolicy = TransferConflictPolicy.Skip,
        CancellationToken cancellationToken = default)
    {
        if (NextUploadFailure is not null)
        {
            return Task.FromResult(Result<TransferJob>.Failure(NextUploadFailure));
        }

        EnqueuedUploads.Add((serial, hostSourceFile, remoteDestinationDirectory, conflictPolicy));
        var targetName = remoteFileNameOverride ?? Path.GetFileName(hostSourceFile);
        var job = new TransferJob
        {
            Id = Guid.NewGuid(),
            DeviceSerial = serial,
            Direction = TransferDirection.Upload,
            SourcePath = hostSourceFile,
            DestinationPath = remoteDestinationDirectory.Combine(targetName).Value,
            State = TransferJobState.Queued,
            ConflictPolicy = conflictPolicy,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        _jobs.Add(job);
        return Task.FromResult(Result<TransferJob>.Success(job));
    }

    public void PublishUpdate(TransferJob updated)
    {
        var idx = _jobs.FindIndex(j => j.Id == updated.Id);
        if (idx >= 0)
        {
            _jobs[idx] = updated;
        }
        else
        {
            _jobs.Add(updated);
        }

        JobUpdated?.Invoke(this, updated);
    }

    public Task<bool> CancelJobAsync(Guid jobId, CancellationToken cancellationToken = default) => Task.FromResult(true);
    public Task<Result<TransferJob>> RetryJobAsync(Guid jobId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<TransferJob>.Failure(ErrorCode.ValidationFailed, "Unused"));
    public Task<int> ClearTerminalJobsAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
    public Task<TransferJob?> WaitForJobAsync(Guid jobId, CancellationToken cancellationToken = default) =>
        Task.FromResult(_jobs.FirstOrDefault(j => j.Id == jobId));

    public void Dispose() { }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
