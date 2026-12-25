using DroidForge.Application.Operations;
using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Protocols;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using DroidForge.Desktop.Dialogs;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;
using DroidForge.Desktop.ViewModels;
using DroidForge.Modules;
using Xunit;

namespace DroidForge.Desktop.Tests;

public sealed class Stage3DesktopUiAndWorkflowTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "droidforge-stage3-" + Guid.NewGuid().ToString("N"));

    public Stage3DesktopUiAndWorkflowTests() => Directory.CreateDirectory(_tempDir);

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
    public void ConfirmationPromptViewModel_DifferentiatesMediumAndHighRiskDestructivePrompts()
    {
        var medium = new ConfirmationPromptViewModel(
            new ConfirmationRequest
            {
                Title = "Reboot",
                Message = "Reboot device to recovery?",
                Risk = RiskLevel.Medium,
                DataLossPossible = false,
                ConfirmButtonText = "Reboot",
            },
            maskSerial: true,
            _ => { });

        Assert.False(medium.IsHighRisk);
        Assert.True(medium.IsNotHighRisk);
        Assert.False(medium.IsDestructiveConfirm);

        var critical = new ConfirmationPromptViewModel(
            new ConfirmationRequest
            {
                Title = "Unlock Bootloader",
                Message = "This will factory reset the device.",
                Risk = RiskLevel.Critical,
                DataLossPossible = true,
                ConfirmButtonText = "Unlock & Wipe",
            },
            maskSerial: true,
            _ => { });

        Assert.True(critical.IsHighRisk);
        Assert.False(critical.IsNotHighRisk);
        Assert.True(critical.IsDestructiveConfirm);
    }

    [Fact]
    public async Task UnlockCenterViewModel_ExposesToneAwareFeedback_AndIgnoresConcurrentClicks()
    {
        var dev = new AndroidDevice
        {
            Serial = "FB_01",
            Engine = DeviceEngine.Fastboot,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.Bootloader,
            ConnectionType = ConnectionType.Usb,
            Info = new DeviceInfo { Manufacturer = "Google", Model = "Pixel 8" },
            FastbootInfo = new FastbootDeviceInfo { Product = "shiba", LockState = BootloaderLockState.Locked },
        };

        var registry = new SingleDeviceRegistry(dev);
        var workspace = new WorkspaceContext { IsAdvancedMode = true };
        var dispatcher = new SyncDispatcher();

        var slowUnlock = new SlowUnlockService();
        using var unlockVm = new UnlockCenterViewModel(slowUnlock, registry, workspace, dispatcher);

        var t1 = unlockVm.InspectBootloaderCommand.ExecuteAsync(null);
        await slowUnlock.Started.Task;
        Assert.True(unlockVm.IsBusy);
        Assert.False(unlockVm.CanInspect);

        // Concurrent invocation must be ignored while IsBusy is true
        await unlockVm.InspectBootloaderAsync();
        Assert.Equal(1, slowUnlock.CallCount);

        slowUnlock.Release.SetResult();
        await t1;
        Assert.False(unlockVm.IsBusy);
        Assert.True(unlockVm.HasFeedback);
        Assert.True(unlockVm.IsFeedbackSuccess);
        Assert.False(unlockVm.IsFeedbackError);
    }

    [Fact]
    public async Task FileManagerViewModel_PreservesCurrentPath_WhenTogglingAdvancedMode()
    {
        var dev = new AndroidDevice
        {
            Serial = "ADB_01",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
        };
        var registry = new SingleDeviceRegistry(dev);
        var workspace = new WorkspaceContext { IsAdvancedMode = false };
        workspace.NavigateTo(NavigationSectionId.FileManager);

        var fileSvc = new StubFolderFileManagerService();
        using var vm = new FileManagerViewModel(
            fileSvc,
            new StubTransferQueueService(),
            registry,
            workspace,
            new StubHostFilePicker(),
            new SyncDispatcher());

        await vm.LoadStorageRootsCommand.ExecuteAsync(null);
        await vm.NavigateToPathAsync(RemotePath.Create("/storage/emulated/0/.AME"));
        Assert.Equal("/storage/emulated/0/.AME", vm.CurrentPath?.Value);

        // Toggling Advanced Mode must reload roots while preserving /storage/emulated/0/.AME
        workspace.IsAdvancedMode = true;
        for (var i = 0; i < 40 && fileSvc.ListCalls < 3; i++)
        {
            await Task.Delay(10);
        }

        Assert.Equal("/storage/emulated/0/.AME", vm.CurrentPath?.Value);
    }

    [Fact]
    public void FeedbackViewModelBase_TransitionsFeedbackTonesCleanly()
    {
        var vm = new TestFeedbackVm();
        Assert.False(vm.HasFeedback);

        vm.Trigger("Success!", NotificationTone.Success);
        Assert.True(vm.HasFeedback);
        Assert.True(vm.IsFeedbackSuccess);
        Assert.False(vm.IsFeedbackError);

        vm.Trigger("Error!", NotificationTone.Error);
        Assert.True(vm.IsFeedbackError);
        Assert.False(vm.IsFeedbackSuccess);

        vm.Reset();
        Assert.False(vm.HasFeedback);
        Assert.False(vm.IsFeedbackError);
    }

    private sealed class TestFeedbackVm : FeedbackViewModelBase
    {
        public void Trigger(string msg, NotificationTone tone) => SetFeedback(msg, tone);
        public void Reset() => ClearFeedback();
    }

    private sealed class SyncDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;
        public void Post(Action action) => action();
    }

    private sealed class SingleDeviceRegistry(AndroidDevice dev) : IDeviceRegistry
    {
        public IReadOnlyList<AndroidDevice> Devices => [dev];
        public AndroidDevice? SelectedDevice => dev;
        public ConnectionState ConnectionState => new();
        public IReadOnlyList<DeviceSession> Sessions => [];
        public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices => [];
        public event EventHandler? StateChanged { add { } remove { } }
        public void SelectDevice(string? serial) { }
        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AndroidDevice>>.Success(Devices));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
    }

    private sealed class SlowUnlockService : IUnlockCenterService
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int CallCount { get; private set; }
        public IReadOnlyList<OemUnlockGuide> OemGuides => [];

        public async Task<Result<BootloaderUnlockStatus>> InspectBootloaderStatusAsync(string serial, CancellationToken cancellationToken = default)
        {
            CallCount++;
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return Result<BootloaderUnlockStatus>.Success(new BootloaderUnlockStatus(
                serial, "Pixel 8", BootloaderLockState.Locked, true, true, true, "Bootloader ready.", []));
        }

        public Task<Result<string>> ExecuteAuditedUnlockAsync(string serial, bool isAdvancedMode, bool acknowledgedDataErasure, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<string>.Success("Unlocked"));
    }

    private sealed class StubFolderFileManagerService : IFileManagerService
    {
        public int ListCalls { get; private set; }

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

        public Task<Result<DirectoryListingResult>> ListDirectoryAsync(string serial, RemotePath directoryPath, CancellationToken cancellationToken = default)
        {
            ListCalls++;
            var ame = new AdbSyncEntry
            {
                Name = ".AME",
                FullPath = "/storage/emulated/0/.AME",
                Mode = AdbSyncEntry.DirectoryMode | 0x1EDu,
            };
            var entries = directoryPath.Value == "/storage/emulated/0"
                ? new[] { ame }
                : Array.Empty<AdbSyncEntry>();

            return Task.FromResult(Result<DirectoryListingResult>.Success(new DirectoryListingResult
            {
                Path = directoryPath,
                UsedProtocolV2 = true,
                Entries = entries,
                Capability = new DirectoryCapabilityInfo
                {
                    Path = directoryPath,
                    AccessState = PathAccessState.Accessible,
                    CanBrowse = true,
                    CanCreateDirectory = true,
                    CanUpload = true,
                    CanRename = true,
                    CanDelete = true,
                },
            }));
        }

        public Task<Result<AdbSyncEntry>> StatPathAsync(string serial, RemotePath path, bool followSymlinks = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AdbSyncEntry>.Success(new AdbSyncEntry { Name = path.FileName, FullPath = path.Value, Mode = AdbSyncEntry.DirectoryMode | 0x1EDu }));
        public Task<(OperationRecord Record, Result<RemotePath> Outcome)> CreateDirectoryAsync(string serial, RemotePath parentDirectory, string folderName, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<RemotePath> Outcome)> RenameAsync(string serial, RemotePath sourcePath, string newName, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<int> Outcome)> DeleteAsync(string serial, IReadOnlyList<RemotePath> targetPaths, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class DummyClipboard : IClipboardService
    {
        public Task<bool> SetTextAsync(string text, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private sealed class DummyOpener : IHostFileOpener
    {
        public Task<Result> OpenFileAsync(string localFilePath, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
    }
}
