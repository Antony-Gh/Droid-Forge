using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using DroidForge.Application.Operations;
using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using DroidForge.Desktop.Dialogs;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;
using DroidForge.Desktop.ViewModels;
using DroidForge.Desktop.Views;
using DroidForge.Infrastructure.Database;
using DroidForge.Modules;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DroidForge.Desktop.Tests;

/// <summary>
/// End-to-end integration tests exercising real <see cref="FileManagerViewModel"/>, <see cref="TransferQueueViewModel"/>,
/// <see cref="FileManagerService"/>, <see cref="TransferQueueService"/>, <see cref="OperationEngine"/>,
/// <see cref="ModalConfirmationService"/>, and SQLite persistence together over controlled ADB Sync/Mutation doubles.
/// </summary>
public sealed class FileManagerWorkflowIntegrationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _downloadDir;
    private readonly string _dbPath;

    public FileManagerWorkflowIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "droidforge-fm-e2e-" + Guid.NewGuid().ToString("N"));
        _downloadDir = Path.Combine(_tempDir, "downloads");
        _dbPath = Path.Combine(_tempDir, "droidforge.db");
        Directory.CreateDirectory(_downloadDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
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
    public async Task Flow1_SelectDevice_SelectStorage_NavigateDirectory_AndContextMenuCapabilities()
    {
        var remote = new ControlledRemoteDeviceFs();
        remote.SeedDirectory("DEV_A", "/storage/emulated/0");
        remote.SeedDirectory("DEV_A", "/storage/emulated/0/Download");
        remote.SeedFile("DEV_A", "/storage/emulated/0/Download/report.txt", Encoding.UTF8.GetBytes("hello-world"));
        remote.SeedDirectory("DEV_A", "/system");
        remote.SeedFile("DEV_A", "/system/build.prop", Encoding.UTF8.GetBytes("ro.build.id=TEST"));

        await using var harness = await CreateRealStackHarnessAsync(remote);
        harness.Registry.SetDevices(MakeOnlineAdbDevice("DEV_A", "Galaxy S20 FE"));

        await harness.Vm.LoadStorageRootsAsync();
        Assert.Single(harness.Vm.StorageRoots);
        Assert.Equal("/storage/emulated/0", harness.Vm.CurrentPath?.Value);

        // Select Download folder -> OpenSelected AND Download Folder... both enabled!
        var downloadFolder = harness.Vm.Entries.Single(e => e.Name == "Download");
        harness.Vm.SelectedEntry = downloadFolder;
        Assert.True(harness.Vm.CanOpenSelected);
        Assert.False(harness.Vm.SelectedIsRegularFile);
        Assert.True(harness.Vm.CanDownload);
        Assert.True(harness.Vm.HasDownloadableSelection);
        Assert.Equal("Download Folder...", harness.Vm.DownloadButtonLabel);
        Assert.True(harness.Vm.CanRename);
        Assert.True(harness.Vm.CanDelete);

        // Navigate into Download via OpenSelectedCommand
        await harness.Vm.OpenSelectedCommand.ExecuteAsync(null);
        Assert.Equal("/storage/emulated/0/Download", harness.Vm.CurrentPath?.Value);
        Assert.Equal(["/", "storage", "emulated", "0", "Download"], harness.Vm.Breadcrumbs.Select(b => b.Label).ToArray());

        var reportFile = Assert.Single(harness.Vm.Entries);
        harness.Vm.SelectedEntry = reportFile;
        Assert.False(harness.Vm.CanOpenSelected);
        Assert.True(harness.Vm.SelectedIsRegularFile);
        Assert.True(harness.Vm.CanDownload);

        // Navigate to read-only /system -> Upload/Create/Rename/Delete disabled, Download still allowed for regular file
        await harness.Vm.NavigateToPathAsync(RemotePath.Create("/system"));
        Assert.True(harness.Vm.IsAccessReadOnly);
        Assert.False(harness.Vm.CanUpload);
        Assert.False(harness.Vm.CanCreateDirectory);
        harness.Vm.SelectedEntry = harness.Vm.Entries.Single(e => e.Name == "build.prop");
        Assert.True(harness.Vm.CanDownload);
        Assert.False(harness.Vm.CanRename);
        Assert.False(harness.Vm.CanDelete);
    }

    [Fact]
    public async Task Flow2And3_UploadAndDownload_EndToEndThroughRealQueueAndSqlite()
    {
        var uploadBytes = Encoding.UTF8.GetBytes("real-upload-content-2026-gate-4d");
        var uploadSha = Convert.ToHexString(SHA256.HashData(uploadBytes));
        var hostUploadFile = Path.Combine(_tempDir, "notes_upload.txt");
        await File.WriteAllBytesAsync(hostUploadFile, uploadBytes);

        var downloadBytes = Encoding.UTF8.GetBytes("real-download-content-verified-atomically");
        var downloadSha = Convert.ToHexString(SHA256.HashData(downloadBytes));

        var remote = new ControlledRemoteDeviceFs();
        remote.SeedDirectory("DEV_A", "/storage/emulated/0");
        remote.SeedFile("DEV_A", "/storage/emulated/0/device_doc.bin", downloadBytes);

        await using var harness = await CreateRealStackHarnessAsync(remote);
        harness.Registry.SetDevices(MakeOnlineAdbDevice("DEV_A", "Galaxy S20 FE"));
        await harness.Vm.LoadStorageRootsAsync();

        // --- Flow 2: Upload -> Queued -> Running -> Completed ---
        var observedUploadStates = new List<TransferJobState>();
        harness.QueueService.JobUpdated += (_, j) =>
        {
            if (j.Direction == TransferDirection.Upload)
            {
                observedUploadStates.Add(j.State);
            }
        };

        harness.Picker.NextUploadFile = hostUploadFile;
        await harness.Vm.UploadFileCommand.ExecuteAsync(null);

        var uploadJob = harness.QueueService.Jobs.Single(j => j.Direction == TransferDirection.Upload);
        var uploadFinal = await harness.QueueService.WaitForJobAsync(uploadJob.Id);
        Assert.NotNull(uploadFinal);
        Assert.Equal(TransferJobState.Completed, uploadFinal!.State);
        Assert.Equal(TransferIntegrityStatus.HashCalculated, uploadFinal.IntegrityStatus);
        Assert.Equal(uploadSha, uploadFinal.LocalSha256);
        Assert.Contains(TransferJobState.Queued, observedUploadStates);
        Assert.Contains(TransferJobState.Running, observedUploadStates);
        Assert.Contains(TransferJobState.Completed, observedUploadStates);

        // Verify TransferQueueViewModel reflects exact completed job + remote double has exact bytes!
        var uploadUiItem = harness.Vm.TransferQueue.VisibleJobs.Single(i => i.JobId == uploadJob.Id);
        Assert.True(uploadUiItem.IsCompleted);
        Assert.True(uploadUiItem.IsIntegrityHashCalculated);
        Assert.Equal("100%", uploadUiItem.ProgressPercentDisplay);
        Assert.Equal(uploadBytes, remote.GetFileBytes("DEV_A", "/storage/emulated/0/notes_upload.txt"));

        // --- Flow 3: Download -> Completed (atomic .part -> File.Move) ---
        harness.Vm.SelectedEntry = harness.Vm.Entries.Single(e => e.Name == "device_doc.bin");
        harness.Picker.NextDestinationFolder = _downloadDir;
        await harness.Vm.DownloadSelectedCommand.ExecuteAsync(null);

        var dlJob = harness.QueueService.Jobs.Single(j => j.Direction == TransferDirection.Download);
        var dlFinal = await harness.QueueService.WaitForJobAsync(dlJob.Id);
        Assert.NotNull(dlFinal);
        Assert.Equal(TransferJobState.Completed, dlFinal!.State);
        Assert.Equal(downloadSha, dlFinal.LocalSha256);

        var downloadedFile = Path.Combine(_downloadDir, "device_doc.bin");
        Assert.True(File.Exists(downloadedFile));
        Assert.Equal(downloadBytes, await File.ReadAllBytesAsync(downloadedFile));
        Assert.Empty(Directory.GetFiles(_downloadDir, "*.droidforge.part"));

        var dlUiItem = harness.Vm.TransferQueue.VisibleJobs.Single(i => i.JobId == dlJob.Id);
        Assert.True(dlUiItem.IsCompleted);
        Assert.Equal("100%", dlUiItem.ProgressPercentDisplay);
    }

    [Fact]
    public async Task Flow3B_HiddenFolderDotAme_EnablesDownloadAndDownloadsNestedAndEmptyFoldersEndToEnd()
    {
        var nestedBytes = Encoding.UTF8.GetBytes("ame-nested-payload-v4");
        var hiddenDotFileBytes = Encoding.UTF8.GetBytes("ame-dotfile-secret");
        var emptyFolderBytes = Encoding.UTF8.GetBytes("direct-file-bytes");

        var remote = new ControlledRemoteDeviceFs();
        remote.SeedDirectory("DEV_A", "/storage/emulated/0");
        remote.SeedDirectory("DEV_A", "/storage/emulated/0/.AME");
        remote.SeedDirectory("DEV_A", "/storage/emulated/0/.AME/configs");
        remote.SeedDirectory("DEV_A", "/storage/emulated/0/.AME/empty_sub");
        remote.SeedDirectory("DEV_A", "/storage/emulated/0/.EmptyHidden");
        remote.SeedFile("DEV_A", "/storage/emulated/0/.AME/configs/profile.json", nestedBytes);
        remote.SeedFile("DEV_A", "/storage/emulated/0/.AME/.manifest", hiddenDotFileBytes);
        remote.SeedFile("DEV_A", "/storage/emulated/0/direct.txt", emptyFolderBytes);

        await using var harness = await CreateRealStackHarnessAsync(remote);
        harness.Registry.SetDevices(MakeOnlineAdbDevice("DEV_A", "Galaxy S20 FE"));
        await harness.Vm.LoadStorageRootsAsync();

        // 1. Selecting hidden '.AME' folder enables Download immediately with clear label
        var ameFolder = harness.Vm.Entries.Single(e => e.Name == ".AME");
        Assert.True(ameFolder.IsHidden);
        Assert.True(ameFolder.IsDirectory);
        harness.Vm.SelectedEntry = ameFolder;

        Assert.True(harness.Vm.CanDownload);
        Assert.True(harness.Vm.HasDownloadableSelection);
        Assert.Equal("Download Folder...", harness.Vm.DownloadButtonLabel);

        // 2. Download '.AME' folder -> creates '.AME', '.AME/configs', '.AME/empty_sub' and downloads both files atomically
        harness.Picker.NextDestinationFolder = _downloadDir;
        await harness.Vm.DownloadSelectedCommand.ExecuteAsync(null);

        var ameJobs = harness.QueueService.Jobs.Where(j => j.Direction == TransferDirection.Download).ToArray();
        Assert.Equal(2, ameJobs.Length);
        foreach (var job in ameJobs)
        {
            var done = await harness.QueueService.WaitForJobAsync(job.Id);
            Assert.NotNull(done);
            Assert.Equal(TransferJobState.Completed, done!.State);
        }

        Assert.True(Directory.Exists(Path.Combine(_downloadDir, ".AME")));
        Assert.True(Directory.Exists(Path.Combine(_downloadDir, ".AME", "empty_sub")));
        Assert.Equal(nestedBytes, await File.ReadAllBytesAsync(Path.Combine(_downloadDir, ".AME", "configs", "profile.json")));
        Assert.Equal(hiddenDotFileBytes, await File.ReadAllBytesAsync(Path.Combine(_downloadDir, ".AME", ".manifest")));
        Assert.Empty(Directory.GetFiles(Path.Combine(_downloadDir, ".AME"), "*.droidforge.part", SearchOption.AllDirectories));

        // 3. Selecting an empty hidden folder '.EmptyHidden' also downloads & creates the folder cleanly
        var emptyHidden = harness.Vm.Entries.Single(e => e.Name == ".EmptyHidden");
        harness.Vm.SelectedEntry = emptyHidden;
        Assert.True(harness.Vm.CanDownload);
        await harness.Vm.DownloadSelectedCommand.ExecuteAsync(null);
        Assert.True(Directory.Exists(Path.Combine(_downloadDir, ".EmptyHidden")));
        Assert.True(harness.Vm.IsOperationFeedbackSuccess);

        // 4. Special device node (FIFO) is NOT downloadable and explains why in DownloadToolTip
        var specialNode = new RemoteFileItemViewModel(
            new AdbSyncEntry
            {
                Name = "pipe.sock",
                FullPath = "/storage/emulated/0/pipe.sock",
                Mode = AdbSyncEntry.FifoMode | 0x180u,
                IsProtocolV2 = true,
            },
            _ => Task.CompletedTask);
        harness.Vm.Entries.Add(specialNode);
        harness.Vm.SetSelection([specialNode]);
        Assert.False(harness.Vm.CanDownload);
        Assert.Contains("cannot be downloaded", harness.Vm.DownloadToolTip, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Flow4And5_DeleteConfirmation_RejectPreservesItem_AcceptDeletesDirectoryWithRecursiveWarning()
    {
        var remote = new ControlledRemoteDeviceFs();
        remote.SeedDirectory("DEV_A", "/storage/emulated/0");
        remote.SeedDirectory("DEV_A", "/storage/emulated/0/DisposableFolder");
        remote.SeedFile("DEV_A", "/storage/emulated/0/DisposableFolder/child.txt", Encoding.UTF8.GetBytes("child"));

        await using var harness = await CreateRealStackHarnessAsync(remote);
        harness.Registry.SetDevices(MakeOnlineAdbDevice("DEV_A", "Galaxy S20 FE"));
        await harness.Vm.LoadStorageRootsAsync();

        // --- Flow 4: Reject deletion confirmation ---
        harness.Vm.SelectedEntry = harness.Vm.Entries.Single(e => e.Name == "DisposableFolder");
        var rejectTask = harness.Vm.DeleteSelectedCommand.ExecuteAsync(null);

        // Real ModalConfirmationService prompt appears with exact path & recursive directory warning!
        var prompt1 = await WaitForConfirmationPromptAsync(harness.Confirmation);
        Assert.Contains("/storage/emulated/0/DisposableFolder", prompt1.Message, StringComparison.Ordinal);
        Assert.True(prompt1.DataLossPossible);
        Assert.Contains(prompt1.Details, d => d.Contains("recursively", StringComparison.OrdinalIgnoreCase) || d.Contains("recursive", StringComparison.OrdinalIgnoreCase));

        prompt1.CancelCommand.Execute(null);
        await rejectTask;

        Assert.True(remote.Exists("DEV_A", "/storage/emulated/0/DisposableFolder"));
        Assert.False(harness.Vm.IsOperationFeedbackError);
        Assert.Contains("preserved", harness.Vm.OperationFeedback, StringComparison.OrdinalIgnoreCase);

        // --- Flow 5: Accept deletion confirmation ---
        var acceptTask = harness.Vm.DeleteSelectedCommand.ExecuteAsync(null);
        var prompt2 = await WaitForConfirmationPromptAsync(harness.Confirmation);
        prompt2.ConfirmCommand.Execute(null);
        await acceptTask;

        Assert.False(remote.Exists("DEV_A", "/storage/emulated/0/DisposableFolder"));
        Assert.True(harness.Vm.IsOperationFeedbackSuccess);
        Assert.DoesNotContain(harness.Vm.Entries, e => e.Name == "DisposableFolder");
    }

    [Fact]
    public async Task Flow6And7_DeviceDisconnectDuringNavigationAndTransfer_NeverMarksFailedOrInterruptedAsCompleted()
    {
        var navStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseNav = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var uploadDisconnectTriggered = false;

        var remote = new ControlledRemoteDeviceFs
        {
            OnListHook = async (_, path, _) =>
            {
                if (path.Value == "/storage/emulated/0/SlowDir")
                {
                    navStarted.TrySetResult();
                    await releaseNav.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }
            },
            OnSendHook = (_, _, _) =>
            {
                uploadDisconnectTriggered = true;
                return Task.FromResult<Result<long>?>(Result<long>.Failure(ErrorCode.DeviceOffline, "USB disconnected before OKAY."));
            },
        };
        remote.SeedDirectory("DEV_A", "/storage/emulated/0");
        remote.SeedDirectory("DEV_A", "/storage/emulated/0/SlowDir");
        remote.SeedFile("DEV_A", "/storage/emulated/0/SlowDir/stale.bin", Encoding.UTF8.GetBytes("stale"));

        var hostSrc = Path.Combine(_tempDir, "disconnect_upload.bin");
        await File.WriteAllBytesAsync(hostSrc, Encoding.UTF8.GetBytes("upload-bytes"));

        await using var harness = await CreateRealStackHarnessAsync(remote);
        var dev = MakeOnlineAdbDevice("DEV_A", "Galaxy S20 FE");
        harness.Registry.SetDevices(dev);
        await harness.Vm.LoadStorageRootsAsync();

        // --- Flow 7: Disconnect during transfer -> Failed (NEVER Completed!) + PartialFileState + Retryable ---
        harness.Picker.NextUploadFile = hostSrc;
        await harness.Vm.UploadFileCommand.ExecuteAsync(null);

        var uploadJob = harness.QueueService.Jobs.Single(j => j.Direction == TransferDirection.Upload);
        var uploadDone = await harness.QueueService.WaitForJobAsync(uploadJob.Id);
        Assert.True(uploadDisconnectTriggered);
        Assert.Equal(TransferJobState.Failed, uploadDone!.State);

        var uiJob = harness.Vm.TransferQueue.VisibleJobs.Single(i => i.JobId == uploadJob.Id);
        Assert.True(uiJob.IsFailed);
        Assert.False(uiJob.IsCompleted);
        Assert.True(uiJob.CanRetry);
        Assert.True(uiJob.HasPartialFileState);
        Assert.True(harness.Vm.HasPartialUploadNotice);

        // --- Flow 6: Disconnect during navigation -> stale result suppressed & remote actions disabled ---
        var slowNav = harness.Vm.NavigateToPathAsync(RemotePath.Create("/storage/emulated/0/SlowDir"));
        await navStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        harness.Registry.SetDevices(dev with { Status = DeviceStatus.Offline });
        releaseNav.TrySetResult();
        await slowNav;

        Assert.False(harness.Vm.IsDeviceBrowsable);
        Assert.False(harness.Vm.CanRefresh);
        Assert.False(harness.Vm.CanUpload);
        Assert.NotEqual("/storage/emulated/0/SlowDir", harness.Vm.CurrentPath?.Value);
        Assert.DoesNotContain(harness.Vm.Entries, e => e.Name == "stale.bin");
    }

    [Fact]
    public async Task Flow8_SwitchDevicesWhileLoadPending_AndReopenPageDoesNotDuplicateSubscriptions()
    {
        var devAStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDevA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var remote = new ControlledRemoteDeviceFs
        {
            OnListHook = async (serial, _, _) =>
            {
                if (serial == "DEV_A")
                {
                    devAStarted.TrySetResult();
                    await releaseDevA.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }
            },
        };
        remote.SeedDirectory("DEV_A", "/storage/emulated/0");
        remote.SeedFile("DEV_A", "/storage/emulated/0/only_on_a.txt", Encoding.UTF8.GetBytes("A"));
        remote.SeedDirectory("DEV_B", "/storage/emulated/0");
        remote.SeedFile("DEV_B", "/storage/emulated/0/only_on_b.txt", Encoding.UTF8.GetBytes("B"));

        await using var harness = await CreateRealStackHarnessAsync(remote);
        var devA = MakeOnlineAdbDevice("DEV_A", "Device A");
        var devB = MakeOnlineAdbDevice("DEV_B", "Device B");
        harness.Registry.SetDevices(devA, devB);
        harness.Registry.SelectDevice("DEV_A");

        var loadA = harness.Vm.LoadStorageRootsAsync();
        await devAStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Switch to DEV_B while DEV_A's load is pending!
        harness.Registry.SelectDevice("DEV_B");
        await harness.Vm.LoadStorageRootsAsync();

        releaseDevA.TrySetResult();
        await loadA;

        // Browser MUST display DEV_B's files only — DEV_A's stale response discarded!
        Assert.Equal("Device B", harness.Vm.SelectedDeviceTitle);
        var onlyEntry = Assert.Single(harness.Vm.Entries);
        Assert.Equal("only_on_b.txt", onlyEntry.Name);

        // Reopen FileManager page repeatedly -> verify queue remains consistent without duplicate items!
        harness.Workspace.NavigateTo(NavigationSectionId.Dashboard);
        harness.Workspace.NavigateTo(NavigationSectionId.FileManager);
        harness.Workspace.NavigateTo(NavigationSectionId.Settings);
        harness.Workspace.NavigateTo(NavigationSectionId.FileManager);
        harness.Vm.TransferQueue.Activate();

        var hostSrc = Path.Combine(_tempDir, "single_sub.txt");
        await File.WriteAllBytesAsync(hostSrc, Encoding.UTF8.GetBytes("single"));
        harness.Picker.NextUploadFile = hostSrc;
        await harness.Vm.UploadFileCommand.ExecuteAsync(null);

        var job = Assert.Single(harness.QueueService.Jobs);
        await harness.QueueService.WaitForJobAsync(job.Id);
        Assert.Single(harness.Vm.TransferQueue.VisibleJobs);
    }

    [AvaloniaFact]
    public async Task ResponsiveLayout_FileManagerViewRendersCleanlyAtNarrowNormalAndWideDesktopSizes()
    {
        var remote = new ControlledRemoteDeviceFs();
        remote.SeedDirectory("DEV_A", "/storage/emulated/0");
        remote.SeedFile("DEV_A", "/storage/emulated/0/very_long_android_backup_filename_with_many_segments_2026_12_01.tar.gz", Encoding.UTF8.GetBytes("payload"));

        await using var harness = await CreateRealStackHarnessAsync(remote, dispatcher: new AvaloniaUiDispatcher());
        harness.Registry.SetDevices(MakeOnlineAdbDevice("DEV_A", "Galaxy S20 FE"));
        await harness.Vm.LoadStorageRootsAsync();
        Dispatcher.UIThread.RunJobs();

        var view = new FileManagerView { DataContext = harness.Vm };
        var window = new Window
        {
            Content = view,
            Width = 1040,
            Height = 680,
        };

        window.Show();
        try
        {
            foreach (var (w, h) in new[] { (1040.0, 680.0), (1360.0, 860.0), (1920.0, 1080.0) })
            {
                window.Width = w;
                window.Height = h;
                window.Measure(new Size(w, h));
                window.Arrange(new Rect(0, 0, w, h));
                Dispatcher.UIThread.RunJobs();

                Assert.True(view.Bounds.Width > 0 && !double.IsNaN(view.Bounds.Width));
                Assert.True(view.Bounds.Height > 0 && !double.IsNaN(view.Bounds.Height));
            }
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public async Task EndToEnd_MultiSelectBatchDownloadAndConfirmedBatchDelete_WorkThroughRealStack()
    {
        var remote = new ControlledRemoteDeviceFs();
        remote.SeedDirectory("DEV_A", "/storage/emulated/0");
        remote.SeedDirectory("DEV_A", "/storage/emulated/0/BatchFolder");
        var dataA = Encoding.UTF8.GetBytes("batch-file-alpha");
        var dataB = Encoding.UTF8.GetBytes("batch-file-beta-payload");
        remote.SeedFile("DEV_A", "/storage/emulated/0/alpha.txt", dataA);
        remote.SeedFile("DEV_A", "/storage/emulated/0/beta.txt", dataB);
        remote.SeedFile("DEV_A", "/storage/emulated/0/BatchFolder/inner.txt", Encoding.UTF8.GetBytes("nested"));

        await using var harness = await CreateRealStackHarnessAsync(remote);
        harness.Registry.SetDevices(MakeOnlineAdbDevice("DEV_A", "Galaxy S20 FE"));
        await harness.Vm.LoadStorageRootsAsync();
        Assert.Equal(3, harness.Vm.Entries.Count);

        // Select all 3 items (1 folder + 2 files) and execute batch download
        harness.Vm.SelectAllCommand.Execute(null);
        Assert.Equal(3, harness.Vm.SelectedCount);

        var dlDir = Path.Combine(_tempDir, "batch_dl");
        Directory.CreateDirectory(dlDir);
        harness.Picker.NextDestinationFolder = dlDir;
        await harness.Vm.DownloadSelectedCommand.ExecuteAsync(null);

        Assert.Equal(3, harness.QueueService.Jobs.Count);
        foreach (var job in harness.QueueService.Jobs)
        {
            var done = await harness.QueueService.WaitForJobAsync(job.Id);
            Assert.NotNull(done);
            Assert.Equal(TransferJobState.Completed, done.State);
            Assert.Equal(TransferIntegrityStatus.HashCalculated, done.IntegrityStatus);
        }

        Assert.Equal(dataA, await File.ReadAllBytesAsync(Path.Combine(dlDir, "alpha.txt")));
        Assert.Equal(dataB, await File.ReadAllBytesAsync(Path.Combine(dlDir, "beta.txt")));
        Assert.Equal("nested"u8.ToArray(), await File.ReadAllBytesAsync(Path.Combine(dlDir, "BatchFolder", "inner.txt")));

        // Now execute confirmation-gated batch delete across all 3 selected items (1 folder + 2 files)
        var deleteTask = harness.Vm.DeleteSelectedCommand.ExecuteAsync(null);
        var prompt = await WaitForConfirmationPromptAsync(harness.Confirmation);
        Assert.Contains("3 selected items", prompt.Message, StringComparison.OrdinalIgnoreCase);
        prompt.ConfirmCommand.Execute(null);
        await deleteTask;

        Assert.Empty(harness.Vm.Entries);
        Assert.False(remote.Exists("DEV_A", "/storage/emulated/0/alpha.txt"));
        Assert.False(remote.Exists("DEV_A", "/storage/emulated/0/beta.txt"));
        Assert.False(remote.Exists("DEV_A", "/storage/emulated/0/BatchFolder"));
    }

    private static async Task<ConfirmationPromptViewModel> WaitForConfirmationPromptAsync(ModalConfirmationService confirmation)
    {
        for (var i = 0; i < 100; i++)
        {
            if (confirmation.CurrentPrompt is { } prompt)
            {
                return prompt;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException("Expected ModalConfirmationService prompt did not appear.");
    }

    private async Task<RealStackHarness> CreateRealStackHarnessAsync(
        ControlledRemoteDeviceFs remote,
        IUiDispatcher? dispatcher = null)
    {
        var uiDispatcher = dispatcher ?? new InlineDispatcher();
        var factory = new SqliteConnectionFactory(_dbPath);
        await new DatabaseMigrator(factory, NullLogger<DatabaseMigrator>.Instance).MigrateAsync();

        var opRepo = new SqliteOperationRepository(factory);
        var jobRepo = new SqliteTransferJobRepository(factory);
        var workspace = new WorkspaceContext();
        var confirmation = new ModalConfirmationService(uiDispatcher, workspace);
        var engine = new OperationEngine(opRepo, confirmation, new DeviceLockManager(), NullLogger<OperationEngine>.Instance);
        await engine.InitializeAsync();

        var registry = new IntegrationDeviceRegistry();
        var picker = new StubHostFilePicker();

        var fmService = new FileManagerService(remote, remote, registry, engine);
        var queueService = new TransferQueueService(remote, remote, jobRepo, engine, NullLogger<TransferQueueService>.Instance);
        await queueService.InitializeAsync();

        var queueVm = new TransferQueueViewModel(queueService, registry, workspace, uiDispatcher);
        var vm = new FileManagerViewModel(fmService, queueService, registry, workspace, picker, uiDispatcher, queueVm);

        return new RealStackHarness(vm, queueService, engine, confirmation, registry, workspace, picker);
    }

    private static AndroidDevice MakeOnlineAdbDevice(string serial, string model) => new()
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

    private sealed class RealStackHarness(
        FileManagerViewModel vm,
        TransferQueueService queueService,
        OperationEngine engine,
        ModalConfirmationService confirmation,
        IntegrationDeviceRegistry registry,
        WorkspaceContext workspace,
        StubHostFilePicker picker) : IAsyncDisposable
    {
        public FileManagerViewModel Vm { get; } = vm;
        public TransferQueueService QueueService { get; } = queueService;
        public OperationEngine Engine { get; } = engine;
        public ModalConfirmationService Confirmation { get; } = confirmation;
        public IntegrationDeviceRegistry Registry { get; } = registry;
        public WorkspaceContext Workspace { get; } = workspace;
        public StubHostFilePicker Picker { get; } = picker;

        public async ValueTask DisposeAsync()
        {
            Vm.Dispose();
            await QueueService.DisposeAsync();
            Engine.Dispose();
        }
    }

    private sealed class InlineDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;
        public void Post(Action action) => action();
    }

    private sealed class IntegrationDeviceRegistry : IDeviceRegistry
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

    private sealed class ControlledRemoteDeviceFs : IAdbSyncClient, IAdbFileMutationClient
    {
        private readonly ConcurrentDictionary<(string Serial, string Path), bool> _dirs = new();
        private readonly ConcurrentDictionary<(string Serial, string Path), byte[]> _files = new();

        public Func<string, RemotePath, CancellationToken, Task>? OnListHook { get; set; }
        public Func<string, RemotePath, CancellationToken, Task<Result<long>?>>? OnSendHook { get; set; }

        public void SeedDirectory(string serial, string path) => _dirs[(serial, path)] = true;
        public void SeedFile(string serial, string path, byte[] bytes) => _files[(serial, path)] = bytes;
        public bool Exists(string serial, string path) => _dirs.ContainsKey((serial, path)) || _files.ContainsKey((serial, path));
        public byte[] GetFileBytes(string serial, string path) => _files[(serial, path)];

        public Task<Result<AdbSyncCapabilities>> GetCapabilitiesAsync(DeviceSerial serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AdbSyncCapabilities>.Success(new AdbSyncCapabilities(true, true, false, new HashSet<string>(["stat_v2", "ls_v2"]))));

        public Task<Result<AdbSyncEntry>> StatAsync(DeviceSerial serial, RemotePath path, bool followSymlinks = false, CancellationToken cancellationToken = default)
        {
            if (_files.TryGetValue((serial.Value, path.Value), out var data))
            {
                return Task.FromResult(Result<AdbSyncEntry>.Success(new AdbSyncEntry
                {
                    Name = path.FileName,
                    FullPath = path.Value,
                    Mode = AdbSyncEntry.RegularFileMode | 0x1A4u,
                    Size = data.Length,
                    ModifiedAt = DateTimeOffset.UtcNow,
                    IsProtocolV2 = true,
                }));
            }

            if (_dirs.ContainsKey((serial.Value, path.Value)) || path.Value == "/storage")
            {
                return Task.FromResult(Result<AdbSyncEntry>.Success(new AdbSyncEntry
                {
                    Name = path.FileName,
                    FullPath = path.Value,
                    Mode = AdbSyncEntry.DirectoryMode | 0x1EDu,
                    Size = 4096,
                    ModifiedAt = DateTimeOffset.UtcNow,
                    IsProtocolV2 = true,
                }));
            }

            return Task.FromResult(Result<AdbSyncEntry>.Success(new AdbSyncEntry
            {
                Name = path.FileName,
                FullPath = path.Value,
                Mode = 0,
                Errno = 2,
                IsProtocolV2 = true,
            }));
        }

        public async Task<Result<IReadOnlyList<AdbSyncEntry>>> ListDirectoryAsync(DeviceSerial serial, RemotePath path, CancellationToken cancellationToken = default)
        {
            if (OnListHook is not null)
            {
                await OnListHook(serial.Value, path, cancellationToken).ConfigureAwait(false);
            }

            var prefix = path.IsRoot ? "/" : path.Value + "/";
            var result = new List<AdbSyncEntry>();

            foreach (var key in _dirs.Keys.Where(k => k.Serial == serial.Value && k.Path.StartsWith(prefix, StringComparison.Ordinal)))
            {
                var rest = key.Path[prefix.Length..];
                if (rest.Length > 0 && !rest.Contains('/'))
                {
                    result.Add(new AdbSyncEntry
                    {
                        Name = rest,
                        FullPath = key.Path,
                        Mode = AdbSyncEntry.DirectoryMode | 0x1EDu,
                        Size = 4096,
                        ModifiedAt = DateTimeOffset.UtcNow,
                        IsProtocolV2 = true,
                    });
                }
            }

            foreach (var kv in _files.Where(kv => kv.Key.Serial == serial.Value && kv.Key.Path.StartsWith(prefix, StringComparison.Ordinal)))
            {
                var rest = kv.Key.Path[prefix.Length..];
                if (rest.Length > 0 && !rest.Contains('/'))
                {
                    result.Add(new AdbSyncEntry
                    {
                        Name = rest,
                        FullPath = kv.Key.Path,
                        Mode = AdbSyncEntry.RegularFileMode | 0x1A4u,
                        Size = kv.Value.Length,
                        ModifiedAt = DateTimeOffset.UtcNow,
                        IsProtocolV2 = true,
                    });
                }
            }

            return Result<IReadOnlyList<AdbSyncEntry>>.Success(result);
        }

        public async Task<Result<long>> SendFileAsync(DeviceSerial serial, Stream localSource, long? totalBytes, RemotePath remoteDestination, uint unixMode = 33188, DateTimeOffset? modifiedAt = null, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            if (OnSendHook is not null)
            {
                var overridden = await OnSendHook(serial.Value, remoteDestination, cancellationToken).ConfigureAwait(false);
                if (overridden is not null)
                {
                    return overridden.Value;
                }
            }

            using var ms = new MemoryStream();
            await localSource.CopyToAsync(ms, cancellationToken).ConfigureAwait(false);
            var data = ms.ToArray();
            _files[(serial.Value, remoteDestination.Value)] = data;
            progress?.Report(new TransferProgress(data.Length, totalBytes ?? data.Length, 100.0, null, remoteDestination.FileName));
            return Result<long>.Success(data.Length);
        }

        public async Task<Result<long>> ReceiveFileAsync(DeviceSerial serial, RemotePath remoteSource, Stream localDestination, long? expectedTotalBytes = null, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            if (!_files.TryGetValue((serial.Value, remoteSource.Value), out var data))
            {
                return Result<long>.Failure(ErrorCode.CommandFailed, "File not found.");
            }

            await localDestination.WriteAsync(data, cancellationToken).ConfigureAwait(false);
            progress?.Report(new TransferProgress(data.Length, data.Length, 100.0, null, remoteSource.FileName));
            return Result<long>.Success(data.Length);
        }

        public Task<Result<IReadOnlyList<StorageMountInfo>>> GetMountsAsync(DeviceSerial serial, CancellationToken cancellationToken = default)
        {
            IReadOnlyList<StorageMountInfo> mounts =
            [
                new() { Device = "/dev/block/dm-0", MountPoint = "/system", FilesystemType = "erofs", Options = new HashSet<string>(["ro"]) },
                new() { Device = "/dev/fuse", MountPoint = "/storage/emulated", FilesystemType = "fuse", Options = new HashSet<string>(["rw", "noexec"]) },
            ];
            return Task.FromResult(Result<IReadOnlyList<StorageMountInfo>>.Success(mounts));
        }

        public Task<Result> CreateDirectoryAsync(DeviceSerial serial, RemotePath path, CancellationToken cancellationToken = default)
        {
            _dirs[(serial.Value, path.Value)] = true;
            return Task.FromResult(Result.Success());
        }

        public Task<Result> RenameAsync(DeviceSerial serial, RemotePath sourcePath, RemotePath destinationPath, CancellationToken cancellationToken = default)
        {
            if (_files.TryRemove((serial.Value, sourcePath.Value), out var bytes))
            {
                _files[(serial.Value, destinationPath.Value)] = bytes;
                return Task.FromResult(Result.Success());
            }

            if (_dirs.TryRemove((serial.Value, sourcePath.Value), out _))
            {
                _dirs[(serial.Value, destinationPath.Value)] = true;
                return Task.FromResult(Result.Success());
            }

            return Task.FromResult(Result.Failure(ErrorCode.CommandFailed, "Source not found."));
        }

        public Task<Result> DeleteFileAsync(DeviceSerial serial, RemotePath path, CancellationToken cancellationToken = default)
        {
            _files.TryRemove((serial.Value, path.Value), out _);
            return Task.FromResult(Result.Success());
        }

        public Task<Result> DeleteDirectoryAsync(DeviceSerial serial, RemotePath path, CancellationToken cancellationToken = default)
        {
            var prefix = path.Value + "/";
            _dirs.TryRemove((serial.Value, path.Value), out _);
            foreach (var k in _dirs.Keys.Where(k => k.Serial == serial.Value && k.Path.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
            {
                _dirs.TryRemove(k, out _);
            }

            foreach (var k in _files.Keys.Where(k => k.Serial == serial.Value && k.Path.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
            {
                _files.TryRemove(k, out _);
            }

            return Task.FromResult(Result.Success());
        }
    }
}
