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

public sealed class FileManagerViewModelTests
{
    [Fact]
    public void InitialState_NoDeviceSelected_DisablesRemoteActionsAndShowsDisconnectedBanner()
    {
        var service = new FakeFileManagerService();
        var registry = new FakeDeviceRegistry();
        var workspace = new WorkspaceContext();
        using var vm = new FileManagerViewModel(service, new StubTransferQueueService(), registry, workspace, new StubHostFilePicker(), new InlineUiDispatcher());

        Assert.False(vm.HasSelectedDevice);
        Assert.False(vm.IsDeviceBrowsable);
        Assert.False(vm.CanRefresh);
        Assert.False(vm.CanNavigateUp);
        Assert.False(vm.HasStorageRoots);
        Assert.False(vm.HasEntries);
        Assert.False(vm.IsEmptyDirectory);
        Assert.Equal("Disconnected", vm.DeviceConnectionBadge);
        Assert.Equal("No device selected", vm.SelectedDeviceTitle);
        Assert.Contains("No Android device", vm.DeviceUnavailableMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, service.DiscoverCalls);
    }

    [Fact]
    public async Task LoadStorageRoots_LoadsRootsFromService_AutoLoadsInternalStorage_AndRespectsAdvancedMode()
    {
        var service = new FakeFileManagerService();
        var registry = new FakeDeviceRegistry();
        var workspace = new WorkspaceContext { IsAdvancedMode = false };
        registry.SetDevices(CreateOnlineAdbDevice("DEV_A", "Galaxy S20 FE"));

        using var vm = new FileManagerViewModel(service, new StubTransferQueueService(), registry, workspace, new StubHostFilePicker(), new InlineUiDispatcher());

        Assert.True(vm.IsDeviceBrowsable);
        Assert.True(vm.CanRefresh);
        Assert.Equal("Online • ADB", vm.DeviceConnectionBadge);

        await vm.LoadStorageRootsAsync();

        Assert.Equal(1, service.DiscoverCalls);
        Assert.False(service.LastIncludeAdvancedRoots);
        Assert.Single(vm.StorageRoots);
        Assert.Equal("/storage/emulated/0", vm.CurrentPath?.Value);
        Assert.True(vm.HasLoadedDirectory);
        Assert.Equal(2, vm.Entries.Count);

        // Verify directories display "—" for size (never fabricated "0 B") and files show formatted size & real timestamp.
        var folder = vm.Entries.Single(e => e.Name == "Download");
        Assert.True(folder.IsDirectory);
        Assert.Equal("—", folder.SizeDisplay);

        var file = vm.Entries.Single(e => e.Name == "readme.txt");
        Assert.True(file.IsRegularFile);
        Assert.Equal("2.0 KB", file.SizeDisplay);
        Assert.NotEqual("Unavailable", file.ModifiedDisplay);

        // Enabling Advanced Mode while on File Manager reloads storage roots with includeAdvancedRoots: true.
        workspace.NavigateTo(NavigationSectionId.FileManager);
        workspace.IsAdvancedMode = true;
        for (var i = 0; i < 150 && (!service.LastIncludeAdvancedRoots || vm.StorageRoots.Count < 3); i++)
        {
            await Task.Delay(20);
        }

        Assert.True(service.LastIncludeAdvancedRoots);
        Assert.Equal(3, vm.StorageRoots.Count);
        Assert.Contains(vm.StorageRoots, r => r.PathDisplay == "/");
        Assert.Contains(vm.StorageRoots, r => r.PathDisplay == "/data/data");
    }

    [Fact]
    public async Task DirectoryNavigation_OpensSubdirectoryUpdatesBreadcrumbsAndNavigatesUp()
    {
        var service = new FakeFileManagerService();
        var registry = new FakeDeviceRegistry();
        var workspace = new WorkspaceContext();
        registry.SetDevices(CreateOnlineAdbDevice("DEV_A", "Pixel 9"));

        using var vm = new FileManagerViewModel(service, new StubTransferQueueService(), registry, workspace, new StubHostFilePicker(), new InlineUiDispatcher());
        await vm.LoadStorageRootsAsync();

        var downloadFolder = vm.Entries.Single(e => e.Name == "Download");
        await vm.OpenEntryAsync(downloadFolder);

        Assert.Equal("/storage/emulated/0/Download", vm.CurrentPath?.Value);
        Assert.True(vm.CanNavigateUp);
        Assert.Equal(["/", "storage", "emulated", "0", "Download"], vm.Breadcrumbs.Select(b => b.Label).ToArray());
        Assert.Single(vm.Entries);
        Assert.Equal("sample.pdf", vm.Entries[0].Name);

        // Navigate up returns to /storage/emulated/0.
        await vm.NavigateUpCommand.ExecuteAsync(null);
        Assert.Equal("/storage/emulated/0", vm.CurrentPath?.Value);
        Assert.Equal(2, vm.Entries.Count);
    }

    [Fact]
    public async Task BreadcrumbNavigation_NavigatesDirectlyToAncestorDirectory()
    {
        var service = new FakeFileManagerService();
        var registry = new FakeDeviceRegistry();
        var workspace = new WorkspaceContext();
        registry.SetDevices(CreateOnlineAdbDevice("DEV_A", "Pixel 9"));

        using var vm = new FileManagerViewModel(service, new StubTransferQueueService(), registry, workspace, new StubHostFilePicker(), new InlineUiDispatcher());
        await vm.LoadStorageRootsAsync();
        await vm.NavigateToPathAsync(RemotePath.Create("/storage/emulated/0/Download"));

        var zeroSegment = vm.Breadcrumbs.Single(b => b.Label == "0");
        await zeroSegment.NavigateCommand.ExecuteAsync(null);

        Assert.Equal("/storage/emulated/0", vm.CurrentPath?.Value);
        Assert.Equal(["/", "storage", "emulated", "0"], vm.Breadcrumbs.Select(b => b.Label).ToArray());
    }

    [Fact]
    public async Task Refresh_ReloadsCurrentDirectoryWithUpdatedEntries()
    {
        var service = new FakeFileManagerService();
        var registry = new FakeDeviceRegistry();
        var workspace = new WorkspaceContext();
        registry.SetDevices(CreateOnlineAdbDevice("DEV_A", "Pixel 9"));

        using var vm = new FileManagerViewModel(service, new StubTransferQueueService(), registry, workspace, new StubHostFilePicker(), new InlineUiDispatcher());
        await vm.LoadStorageRootsAsync();
        Assert.Equal(2, vm.Entries.Count);

        // Mutate backend listing and invoke RefreshCommand.
        service.AddRemoteEntry("DEV_A", "/storage/emulated/0", new AdbSyncEntry
        {
            Name = "fresh_log.txt",
            FullPath = "/storage/emulated/0/fresh_log.txt",
            Mode = AdbSyncEntry.RegularFileMode | 0x1A4u,
            Size = 512,
            ModifiedAt = null, // Verify null timestamp renders honestly as "Unavailable"
            IsProtocolV2 = true,
        });

        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(3, vm.Entries.Count);
        var added = vm.Entries.Single(e => e.Name == "fresh_log.txt");
        Assert.Equal("512 B", added.SizeDisplay);
        Assert.Equal("Unavailable", added.ModifiedDisplay);
    }

    [Fact]
    public async Task EmptyDirectory_ShowsEmptyStateWithoutError()
    {
        var service = new FakeFileManagerService();
        var registry = new FakeDeviceRegistry();
        var workspace = new WorkspaceContext();
        registry.SetDevices(CreateOnlineAdbDevice("DEV_A", "Pixel 9"));

        using var vm = new FileManagerViewModel(service, new StubTransferQueueService(), registry, workspace, new StubHostFilePicker(), new InlineUiDispatcher());
        await vm.LoadStorageRootsAsync();
        await vm.NavigateToPathAsync(RemotePath.Create("/storage/emulated/0/EmptyDir"));

        Assert.False(vm.HasError);
        Assert.False(vm.HasEntries);
        Assert.True(vm.IsEmptyDirectory);
        Assert.Equal("/storage/emulated/0/EmptyDir", vm.CurrentPath?.Value);
    }

    [Fact]
    public async Task ServiceFailureAndUnexpectedException_ShowErrorStateAndRecoverOnRetry()
    {
        var service = new FakeFileManagerService
        {
            NextListFailure = new ErrorInfo(ErrorCode.ConnectionRefused, "Local ADB server is not running."),
        };
        var registry = new FakeDeviceRegistry();
        var workspace = new WorkspaceContext();
        registry.SetDevices(CreateOnlineAdbDevice("DEV_A", "Pixel 9"));

        using var vm = new FileManagerViewModel(service, new StubTransferQueueService(), registry, workspace, new StubHostFilePicker(), new InlineUiDispatcher());
        await vm.LoadStorageRootsAsync();

        Assert.True(vm.HasError);
        Assert.Contains("ADB server", vm.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.False(vm.IsEmptyDirectory);

        // Clear failure and retry -> recovers cleanly!
        service.NextListFailure = null;
        await vm.RetryCommand.ExecuteAsync(null);
        Assert.False(vm.HasError);
        Assert.Equal(2, vm.Entries.Count);

        // Unexpected exception from service is caught cleanly without crashing!
        service.ThrowOnNextList = new InvalidOperationException("Simulated transport blowup");
        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.True(vm.HasError);
        Assert.Contains("Simulated transport blowup", vm.ErrorMessage, StringComparison.Ordinal);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task DeviceDisconnect_DisablesRemoteActionsAndDisplaysDisconnectState()
    {
        var service = new FakeFileManagerService();
        var registry = new FakeDeviceRegistry();
        var workspace = new WorkspaceContext();
        var dev = CreateOnlineAdbDevice("DEV_A", "Galaxy S20 FE");
        registry.SetDevices(dev);

        using var vm = new FileManagerViewModel(service, new StubTransferQueueService(), registry, workspace, new StubHostFilePicker(), new InlineUiDispatcher());
        await vm.LoadStorageRootsAsync();
        Assert.True(vm.IsDeviceBrowsable);
        Assert.Equal(2, vm.Entries.Count);

        // Device goes offline -> disables remote actions and clearly displays disconnected state.
        registry.SetDevices(dev with { Status = DeviceStatus.Offline });

        Assert.False(vm.IsDeviceBrowsable);
        Assert.False(vm.CanRefresh);
        Assert.False(vm.CanNavigateUp);
        Assert.Equal("Offline", vm.DeviceConnectionBadge);
        Assert.Contains("Offline", vm.DeviceUnavailableMessage, StringComparison.OrdinalIgnoreCase);

        // Fastboot mode also disables ADB File Manager actions clearly.
        registry.SetDevices(dev with { Engine = DeviceEngine.Fastboot, Status = DeviceStatus.Online, Mode = DeviceMode.Bootloader });
        Assert.False(vm.IsDeviceBrowsable);
        Assert.Contains("Fastboot", vm.DeviceUnavailableMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DeviceSwitchDuringPendingLoad_CancelsOldLoadAndSuppressesStaleResults()
    {
        var devAStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDevA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var devACancelled = false;

        var service = new FakeFileManagerService
        {
            OnListHook = async (serial, _, ct) =>
            {
                if (serial == "DEV_A")
                {
                    devAStarted.TrySetResult();
                    using var reg = ct.Register(() => devACancelled = true);
                    await releaseDevA.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }
            },
        };

        var registry = new FakeDeviceRegistry();
        var workspace = new WorkspaceContext();
        var devA = CreateOnlineAdbDevice("DEV_A", "Device A");
        var devB = CreateOnlineAdbDevice("DEV_B", "Device B");
        registry.SetDevices(devA, devB);
        registry.SelectDevice("DEV_A");

        using var vm = new FileManagerViewModel(service, new StubTransferQueueService(), registry, workspace, new StubHostFilePicker(), new InlineUiDispatcher());
        var loadATask = vm.LoadStorageRootsAsync();
        await devAStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Switch to DEV_B while DEV_A's listing is still in flight!
        registry.SelectDevice("DEV_B");
        Assert.True(devACancelled);
        Assert.Empty(vm.Entries);

        await vm.LoadStorageRootsAsync();
        Assert.Equal("Device B", vm.SelectedDeviceTitle);
        Assert.Contains(vm.Entries, e => e.Name == "device_b_only.txt");

        // Now release DEV_A's slow response -> MUST be strictly discarded and NEVER overwrite DEV_B!
        releaseDevA.TrySetResult();
        await loadATask;

        Assert.Equal("Device B", vm.SelectedDeviceTitle);
        Assert.Contains(vm.Entries, e => e.Name == "device_b_only.txt");
        Assert.DoesNotContain(vm.Entries, e => e.Name == "readme.txt");
    }

    [Fact]
    public async Task RapidDirectoryNavigation_CancelsPreviousLoadAndSuppressesOutOfOrderStaleResponse()
    {
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSlow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowTokenCancelled = false;

        var service = new FakeFileManagerService
        {
            OnListHook = async (_, path, ct) =>
            {
                if (path.Value == "/storage/emulated/0/Download")
                {
                    slowStarted.TrySetResult();
                    using var reg = ct.Register(() => slowTokenCancelled = true);
                    await releaseSlow.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }
            },
        };

        var registry = new FakeDeviceRegistry();
        var workspace = new WorkspaceContext();
        registry.SetDevices(CreateOnlineAdbDevice("DEV_A", "Pixel 9"));

        using var vm = new FileManagerViewModel(service, new StubTransferQueueService(), registry, workspace, new StubHostFilePicker(), new InlineUiDispatcher());
        await vm.LoadStorageRootsAsync();

        // Start navigating to /Download (slow), then immediately navigate to /EmptyDir (fast).
        var slowTask = vm.NavigateToPathAsync(RemotePath.Create("/storage/emulated/0/Download"));
        await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await vm.NavigateToPathAsync(RemotePath.Create("/storage/emulated/0/EmptyDir"));
        Assert.True(slowTokenCancelled);
        Assert.Equal("/storage/emulated/0/EmptyDir", vm.CurrentPath?.Value);
        Assert.True(vm.IsEmptyDirectory);

        // Release slow /Download response -> MUST NOT overwrite /EmptyDir!
        releaseSlow.TrySetResult();
        await slowTask;

        Assert.Equal("/storage/emulated/0/EmptyDir", vm.CurrentPath?.Value);
        Assert.True(vm.IsEmptyDirectory);
        Assert.Empty(vm.Entries);
    }

    [Fact]
    public async Task AccessStates_AccessibleReadOnlyRestrictedAndUnverified_RenderAccurateBadgesAndNotices()
    {
        var service = new FakeFileManagerService();
        var registry = new FakeDeviceRegistry();
        var workspace = new WorkspaceContext { IsAdvancedMode = true };
        registry.SetDevices(CreateOnlineAdbDevice("DEV_A", "Galaxy S20 FE"));

        using var vm = new FileManagerViewModel(service, new StubTransferQueueService(), registry, workspace, new StubHostFilePicker(), new InlineUiDispatcher());
        await vm.LoadStorageRootsAsync();

        // 1. Accessible
        Assert.Equal(PathAccessState.Accessible, vm.CurrentAccessState);
        Assert.Equal("Accessible", vm.AccessBadgeText);
        Assert.True(vm.IsAccessAccessible);
        Assert.False(vm.IsAccessReadOnly);
        Assert.False(vm.IsAccessRestricted);
        Assert.False(vm.IsAccessUnverified);
        Assert.Contains("fuse", vm.CurrentMountSummary, StringComparison.OrdinalIgnoreCase);

        // 2. Read-Only (/system)
        await vm.NavigateToPathAsync(RemotePath.Create("/system"));
        Assert.Equal(PathAccessState.ReadOnly, vm.CurrentAccessState);
        Assert.Equal("Read-Only", vm.AccessBadgeText);
        Assert.True(vm.IsAccessReadOnly);
        Assert.True(vm.HasRestrictionNotice);
        Assert.Contains("erofs", vm.CurrentMountSummary, StringComparison.OrdinalIgnoreCase);

        // 3. Restricted (/storage/emulated/0/Android/data)
        await vm.NavigateToPathAsync(RemotePath.Create("/storage/emulated/0/Android/data"));
        Assert.Equal(PathAccessState.Restricted, vm.CurrentAccessState);
        Assert.Equal("Restricted", vm.AccessBadgeText);
        Assert.True(vm.IsAccessRestricted);
        Assert.True(vm.IsScopedStoragePath);
        Assert.True(vm.HasRestrictionNotice);
        Assert.False(vm.IsEmptyDirectory); // Restricted directories must NOT show "This directory is empty"

        // 4. Unverified (/custom_mount)
        await vm.NavigateToPathAsync(RemotePath.Create("/custom_mount"));
        Assert.Equal(PathAccessState.Unverified, vm.CurrentAccessState);
        Assert.Equal("Unverified", vm.AccessBadgeText);
        Assert.True(vm.IsAccessUnverified);
    }

    [Fact]
    public void Dispose_UnsubscribesFromEventsSafely()
    {
        var service = new FakeFileManagerService();
        var registry = new FakeDeviceRegistry();
        var workspace = new WorkspaceContext();
        var dev = CreateOnlineAdbDevice("DEV_A", "Pixel 9");
        registry.SetDevices(dev);

        var vm = new FileManagerViewModel(service, new StubTransferQueueService(), registry, workspace, new StubHostFilePicker(), new InlineUiDispatcher());
        vm.Dispose();

        // Raising events after Dispose must not throw or mutate state.
        registry.SetDevices(CreateOnlineAdbDevice("DEV_B", "After Dispose"));
        workspace.IsAdvancedMode = true;
        workspace.NavigateTo(NavigationSectionId.FileManager);

        Assert.Equal("Pixel 9", vm.SelectedDeviceTitle);
        Assert.Equal(0, service.DiscoverCalls);
    }

    private static AndroidDevice CreateOnlineAdbDevice(string serial, string model) => new()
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

    private sealed class InlineUiDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;
        public void Post(Action action) => action();
    }

    private sealed class FakeDeviceRegistry : IDeviceRegistry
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

    private sealed class FakeFileManagerService : IFileManagerService
    {
        private readonly Dictionary<(string Serial, string Path), List<AdbSyncEntry>> _entries = new();

        public int DiscoverCalls { get; private set; }
        public bool LastIncludeAdvancedRoots { get; private set; }
        public ErrorInfo? NextListFailure { get; set; }
        public Exception? ThrowOnNextList { get; set; }
        public Func<string, RemotePath, CancellationToken, Task>? OnListHook { get; set; }

        public FakeFileManagerService()
        {
            var mtime = new DateTimeOffset(2026, 11, 20, 14, 0, 0, TimeSpan.Zero);
            _entries[("DEV_A", "/storage/emulated/0")] =
            [
                new AdbSyncEntry { Name = "Download", FullPath = "/storage/emulated/0/Download", Mode = AdbSyncEntry.DirectoryMode | 0x1EDu, Size = 4096, ModifiedAt = mtime, IsProtocolV2 = true },
                new AdbSyncEntry { Name = "readme.txt", FullPath = "/storage/emulated/0/readme.txt", Mode = AdbSyncEntry.RegularFileMode | 0x1A4u, Size = 2048, ModifiedAt = mtime, IsProtocolV2 = true },
            ];
            _entries[("DEV_A", "/storage/emulated/0/Download")] =
            [
                new AdbSyncEntry { Name = "sample.pdf", FullPath = "/storage/emulated/0/Download/sample.pdf", Mode = AdbSyncEntry.RegularFileMode | 0x1A4u, Size = 1048576, ModifiedAt = mtime, IsProtocolV2 = true },
            ];
            _entries[("DEV_A", "/storage/emulated/0/EmptyDir")] = [];
            _entries[("DEV_A", "/system")] =
            [
                new AdbSyncEntry { Name = "bin", FullPath = "/system/bin", Mode = AdbSyncEntry.DirectoryMode | 0x1EDu, Size = 4096, ModifiedAt = mtime, IsProtocolV2 = true },
            ];
            _entries[("DEV_A", "/custom_mount")] = [];

            _entries[("DEV_B", "/storage/emulated/0")] =
            [
                new AdbSyncEntry { Name = "device_b_only.txt", FullPath = "/storage/emulated/0/device_b_only.txt", Mode = AdbSyncEntry.RegularFileMode | 0x1A4u, Size = 128, ModifiedAt = mtime, IsProtocolV2 = true },
            ];
        }

        public void AddRemoteEntry(string serial, string dir, AdbSyncEntry entry)
        {
            if (!_entries.TryGetValue((serial, dir), out var list))
            {
                list = [];
                _entries[(serial, dir)] = list;
            }

            list.Add(entry);
        }

        public Task<Result<IReadOnlyList<StorageRootEntry>>> DiscoverStorageRootsAsync(
            string serial,
            bool includeAdvancedRoots = false,
            CancellationToken cancellationToken = default)
        {
            DiscoverCalls++;
            LastIncludeAdvancedRoots = includeAdvancedRoots;

            var roots = new List<StorageRootEntry>
            {
                new()
                {
                    DisplayName = "Internal Shared Storage",
                    Path = RemotePath.Create("/storage/emulated/0"),
                    Kind = StorageRootKind.InternalShared,
                    AccessState = PathAccessState.Accessible,
                    MountInfo = new StorageMountInfo { Device = "/dev/fuse", MountPoint = "/storage/emulated", FilesystemType = "fuse", Options = new HashSet<string>(["rw"]) },
                    Space = new StorageInfo { MountPoint = "/storage/emulated", TotalBytes = 128L * 1024 * 1024 * 1024, UsedBytes = 64L * 1024 * 1024 * 1024, AvailableBytes = 64L * 1024 * 1024 * 1024 },
                },
            };

            if (includeAdvancedRoots)
            {
                roots.Add(new StorageRootEntry
                {
                    DisplayName = "Device Root (/)",
                    Path = RemotePath.Root,
                    Kind = StorageRootKind.SystemRoot,
                    AccessState = PathAccessState.ReadOnly,
                    RequiresAdvancedMode = true,
                });
                roots.Add(new StorageRootEntry
                {
                    DisplayName = "Private App Sandboxes (/data/data)",
                    Path = RemotePath.Create("/data/data"),
                    Kind = StorageRootKind.AppSandbox,
                    AccessState = PathAccessState.Restricted,
                    RequiresAdvancedMode = true,
                });
            }

            return Task.FromResult(Result<IReadOnlyList<StorageRootEntry>>.Success(roots));
        }

        public async Task<Result<DirectoryListingResult>> ListDirectoryAsync(
            string serial,
            RemotePath path,
            CancellationToken cancellationToken = default)
        {
            if (OnListHook is not null)
            {
                await OnListHook(serial, path, cancellationToken).ConfigureAwait(false);
            }

            if (ThrowOnNextList is not null)
            {
                var ex = ThrowOnNextList;
                ThrowOnNextList = null;
                throw ex;
            }

            if (NextListFailure is not null)
            {
                return Result<DirectoryListingResult>.Failure(NextListFailure);
            }

            if (path.Value == "/storage/emulated/0/Android/data")
            {
                return Result<DirectoryListingResult>.Success(new DirectoryListingResult
                {
                    Path = path,
                    Entries = [],
                    UsedProtocolV2 = true,
                    Capability = new DirectoryCapabilityInfo
                    {
                        Path = path,
                        AccessState = PathAccessState.Restricted,
                        CanBrowse = false,
                        IsScopedStoragePath = true,
                        RestrictionNotice = "Android denied access to this directory (EACCES).",
                    },
                });
            }

            if (path.Value == "/system")
            {
                return Result<DirectoryListingResult>.Success(new DirectoryListingResult
                {
                    Path = path,
                    Entries = _entries.TryGetValue((serial, path.Value), out var sysEntries) ? sysEntries.ToArray() : [],
                    UsedProtocolV2 = true,
                    Capability = new DirectoryCapabilityInfo
                    {
                        Path = path,
                        AccessState = PathAccessState.ReadOnly,
                        CanBrowse = true,
                        MountInfo = new StorageMountInfo { Device = "/dev/block/dm-0", MountPoint = "/system", FilesystemType = "erofs", Options = new HashSet<string>(["ro"]) },
                        RestrictionNotice = "Read-only mount (/system, erofs). Modifications are disabled.",
                    },
                });
            }

            if (path.Value == "/custom_mount")
            {
                return Result<DirectoryListingResult>.Success(new DirectoryListingResult
                {
                    Path = path,
                    Entries = [],
                    UsedProtocolV2 = true,
                    Capability = new DirectoryCapabilityInfo
                    {
                        Path = path,
                        AccessState = PathAccessState.Unverified,
                        CanBrowse = true,
                    },
                });
            }

            var items = _entries.TryGetValue((serial, path.Value), out var found) ? found.ToArray() : [];
            return Result<DirectoryListingResult>.Success(new DirectoryListingResult
            {
                Path = path,
                Entries = items,
                UsedProtocolV2 = true,
                Capability = new DirectoryCapabilityInfo
                {
                    Path = path,
                    AccessState = PathAccessState.Accessible,
                    CanBrowse = true,
                    CanCreateDirectory = true,
                    CanUpload = true,
                    CanRename = true,
                    CanDelete = true,
                    MountInfo = new StorageMountInfo { Device = "/dev/fuse", MountPoint = "/storage/emulated", FilesystemType = "fuse", Options = new HashSet<string>(["rw"]) },
                },
            });
        }

        public Task<Result<AdbSyncEntry>> StatPathAsync(string serial, RemotePath path, bool followSymlinks = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AdbSyncEntry>.Failure(ErrorCode.ValidationFailed, "Not used in Phase 4A."));

        public Task<(OperationRecord Record, Result<RemotePath> Outcome)> CreateDirectoryAsync(string serial, RemotePath parentDirectory, string folderName, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Not used in Phase 4A.");

        public Task<(OperationRecord Record, Result<RemotePath> Outcome)> RenameAsync(string serial, RemotePath sourcePath, string newName, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Not used in Phase 4A.");

        public Task<(OperationRecord Record, Result<int> Outcome)> DeleteAsync(string serial, IReadOnlyList<RemotePath> targetPaths, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Not used in Phase 4A.");
    }
}
