using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using DroidForge.Core.ValueObjects;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;
using DroidForge.Modules;

namespace DroidForge.Desktop.ViewModels;

/// <summary>
/// Presentation-layer File Manager ViewModel consuming <see cref="IFileManagerService"/> and <see cref="IDeviceRegistry"/>.
/// Coordinates storage root discovery, directory navigation, breadcrumbs, access-state indicators, cancellation,
/// and stale-result suppression across device switches without any direct ADB or filesystem protocol logic.
/// </summary>
public sealed partial class FileManagerViewModel : ViewModelBase, IDisposable
{
    private readonly IFileManagerService _fileManagerService;
    private readonly IDeviceRegistry _deviceRegistry;
    private readonly IWorkspaceContext _workspace;
    private readonly IUiDispatcher _dispatcher;

    private CancellationTokenSource? _activeLoadCts;
    private long _loadGeneration;
    private string? _activeDeviceSerial;
    private DeviceStatus? _lastObservedStatus;
    private DeviceMode? _lastObservedMode;
    private DeviceEngine? _lastObservedEngine;
    private bool _lastAdvancedMode;
    private bool _hasAttemptedLoadForDevice;
    private bool _disposed;

    [ObservableProperty]
    private string _selectedDeviceTitle = "No device selected";

    [ObservableProperty]
    private string _selectedDeviceSubtitle = "Connect an authorized Android device over USB or Wireless Debugging to browse storage.";

    [ObservableProperty]
    private string _deviceConnectionBadge = "Disconnected";

    [ObservableProperty]
    private bool _isDeviceBrowsable;

    [ObservableProperty]
    private bool _hasSelectedDevice;

    [ObservableProperty]
    private string _deviceUnavailableMessage = "No Android device selected. Connect an authorized device in System mode to browse accessible storage.";

    [ObservableProperty]
    private bool _isLoadingRoots;

    [ObservableProperty]
    private bool _isLoadingDirectory;

    [ObservableProperty]
    private bool _hasLoadedDirectory;

    [ObservableProperty]
    private RemotePath? _currentPath;

    [ObservableProperty]
    private string _currentPathDisplay = string.Empty;

    [ObservableProperty]
    private PathAccessState _currentAccessState = PathAccessState.Unverified;

    [ObservableProperty]
    private string _accessBadgeText = "Unverified";

    [ObservableProperty]
    private bool _isAccessAccessible;

    [ObservableProperty]
    private bool _isAccessReadOnly;

    [ObservableProperty]
    private bool _isAccessRestricted;

    [ObservableProperty]
    private bool _isAccessUnverified = true;

    [ObservableProperty]
    private bool _isScopedStoragePath;

    [ObservableProperty]
    private string _currentMountSummary = string.Empty;

    [ObservableProperty]
    private string _restrictionNotice = string.Empty;

    [ObservableProperty]
    private bool _hasError;

    [ObservableProperty]
    private string _errorMessage = string.Empty;

    [ObservableProperty]
    private string _statusSummary = "Ready";

    [ObservableProperty]
    private bool _isAdvancedMode;

    [ObservableProperty]
    private RemoteFileItemViewModel? _selectedEntry;

    [ObservableProperty]
    private StorageRootItemViewModel? _selectedRoot;

    public FileManagerViewModel(
        IFileManagerService fileManagerService,
        IDeviceRegistry deviceRegistry,
        IWorkspaceContext workspace,
        IUiDispatcher dispatcher)
    {
        _fileManagerService = fileManagerService ?? throw new ArgumentNullException(nameof(fileManagerService));
        _deviceRegistry = deviceRegistry ?? throw new ArgumentNullException(nameof(deviceRegistry));
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));

        _isAdvancedMode = _workspace.IsAdvancedMode;
        _lastAdvancedMode = _isAdvancedMode;

        _deviceRegistry.StateChanged += OnRegistryStateChanged;
        _workspace.ModeChanged += OnWorkspaceModeChanged;
        _workspace.PrivacyChanged += OnWorkspacePrivacyChanged;
        _workspace.SectionChanged += OnWorkspaceSectionChanged;

        SynchronizeDeviceContext(triggerLoadIfActive: _workspace.CurrentSection == NavigationSectionId.FileManager);
    }

    public ObservableCollection<StorageRootItemViewModel> StorageRoots { get; } = [];

    public ObservableCollection<BreadcrumbSegmentViewModel> Breadcrumbs { get; } = [];

    public ObservableCollection<RemoteFileItemViewModel> Entries { get; } = [];

    public bool IsBusy => IsLoadingRoots || IsLoadingDirectory;

    public bool HasStorageRoots => StorageRoots.Count > 0;

    public bool HasEntries => Entries.Count > 0;

    public bool HasRestrictionNotice => !string.IsNullOrWhiteSpace(RestrictionNotice);

    public bool HasMountSummary => !string.IsNullOrWhiteSpace(CurrentMountSummary);

    public bool IsEmptyDirectory =>
        IsDeviceBrowsable
        && HasLoadedDirectory
        && !IsBusy
        && !HasError
        && !IsAccessRestricted
        && Entries.Count == 0;

    public bool CanRefresh => IsDeviceBrowsable && !IsBusy;

    public bool CanNavigateUp => IsDeviceBrowsable && !IsBusy && CurrentPath is { IsRoot: false };

    partial void OnIsLoadingRootsChanged(bool value) => NotifyComputedStateChanged();

    partial void OnIsLoadingDirectoryChanged(bool value) => NotifyComputedStateChanged();

    partial void OnIsDeviceBrowsableChanged(bool value) => NotifyComputedStateChanged();

    partial void OnHasLoadedDirectoryChanged(bool value) => NotifyComputedStateChanged();

    partial void OnHasErrorChanged(bool value) => NotifyComputedStateChanged();

    partial void OnCurrentPathChanged(RemotePath? value)
    {
        CurrentPathDisplay = value?.Value ?? string.Empty;
        NotifyComputedStateChanged();
    }

    partial void OnCurrentAccessStateChanged(PathAccessState value)
    {
        AccessBadgeText = StorageRootItemViewModel.FormatAccessState(value);
        IsAccessAccessible = value == PathAccessState.Accessible;
        IsAccessReadOnly = value == PathAccessState.ReadOnly;
        IsAccessRestricted = value == PathAccessState.Restricted;
        IsAccessUnverified = value == PathAccessState.Unverified;
        NotifyComputedStateChanged();
    }

    partial void OnRestrictionNoticeChanged(string value) => OnPropertyChanged(nameof(HasRestrictionNotice));

    partial void OnCurrentMountSummaryChanged(string value) => OnPropertyChanged(nameof(HasMountSummary));

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    public async Task RefreshAsync()
    {
        if (!IsDeviceBrowsable || string.IsNullOrWhiteSpace(_activeDeviceSerial))
        {
            return;
        }

        if (CurrentPath is { } path)
        {
            await LoadDirectoryInternalAsync(_activeDeviceSerial, path).ConfigureAwait(true);
        }
        else
        {
            await LoadStorageRootsAsync().ConfigureAwait(true);
        }
    }

    [RelayCommand]
    public async Task RetryAsync()
    {
        if (!IsDeviceBrowsable || string.IsNullOrWhiteSpace(_activeDeviceSerial))
        {
            return;
        }

        if (CurrentPath is { } path && StorageRoots.Count > 0)
        {
            await LoadDirectoryInternalAsync(_activeDeviceSerial, path).ConfigureAwait(true);
        }
        else
        {
            await LoadStorageRootsAsync().ConfigureAwait(true);
        }
    }

    [RelayCommand(CanExecute = nameof(CanNavigateUp))]
    public async Task NavigateUpAsync()
    {
        if (!IsDeviceBrowsable || string.IsNullOrWhiteSpace(_activeDeviceSerial) || CurrentPath is not { IsRoot: false } current)
        {
            return;
        }

        await LoadDirectoryInternalAsync(_activeDeviceSerial, current.Parent).ConfigureAwait(true);
    }

    [RelayCommand]
    public async Task LoadStorageRootsAsync()
    {
        var targetSerial = _activeDeviceSerial;
        if (!IsDeviceBrowsable || string.IsNullOrWhiteSpace(targetSerial))
        {
            return;
        }

        var (generation, token) = BeginNewLoad();
        _hasAttemptedLoadForDevice = true;
        IsLoadingRoots = true;
        HasError = false;
        ErrorMessage = string.Empty;
        StatusSummary = "Discovering Android storage roots...";

        try
        {
            var result = await _fileManagerService.DiscoverStorageRootsAsync(
                targetSerial,
                includeAdvancedRoots: _workspace.IsAdvancedMode,
                cancellationToken: token).ConfigureAwait(false);

            if (!IsCurrentLoadValid(generation, targetSerial, token))
            {
                return;
            }

            await DispatchAsync(() =>
            {
                if (!IsCurrentLoadValid(generation, targetSerial, token))
                {
                    return;
                }

                IsLoadingRoots = false;

                if (!result.IsSuccess)
                {
                    StorageRoots.Clear();
                    SelectedRoot = null;
                    HasError = true;
                    ErrorMessage = result.Error.Message;
                    StatusSummary = "Storage discovery failed.";
                    NotifyComputedStateChanged();
                    return;
                }

                StorageRoots.Clear();
                foreach (var root in result.Value)
                {
                    StorageRoots.Add(new StorageRootItemViewModel(root, SelectRootAsync));
                }

                OnPropertyChanged(nameof(HasStorageRoots));

                var preferredRoot = StorageRoots.FirstOrDefault(r => CurrentPath is { } cp && r.Path == cp)
                    ?? StorageRoots.FirstOrDefault(r => r.Entry.Kind == StorageRootKind.InternalShared)
                    ?? StorageRoots.FirstOrDefault();

                if (preferredRoot is null)
                {
                    Entries.Clear();
                    Breadcrumbs.Clear();
                    CurrentPath = null;
                    HasLoadedDirectory = false;
                    StatusSummary = "No storage roots discovered on device.";
                    NotifyComputedStateChanged();
                    return;
                }

                MarkSelectedRoot(preferredRoot);
            }).ConfigureAwait(false);

            var rootToLoad = SelectedRoot;
            if (rootToLoad is not null && IsCurrentLoadValid(generation, targetSerial, token))
            {
                await LoadDirectoryCoreAsync(targetSerial, rootToLoad.Path, generation, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            await DispatchAsync(() =>
            {
                if (generation == Interlocked.Read(ref _loadGeneration))
                {
                    IsLoadingRoots = false;
                    IsLoadingDirectory = false;
                }
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await DispatchAsync(() =>
            {
                if (!IsCurrentLoadValid(generation, targetSerial, token))
                {
                    return;
                }

                IsLoadingRoots = false;
                IsLoadingDirectory = false;
                HasError = true;
                ErrorMessage = $"Unexpected error while discovering storage roots: {ex.Message}";
                StatusSummary = "Storage discovery failed.";
            }).ConfigureAwait(false);
        }
    }

    public async Task SelectRootAsync(StorageRootItemViewModel root)
    {
        ArgumentNullException.ThrowIfNull(root);
        var targetSerial = _activeDeviceSerial;
        if (!IsDeviceBrowsable || string.IsNullOrWhiteSpace(targetSerial))
        {
            return;
        }

        MarkSelectedRoot(root);
        await LoadDirectoryInternalAsync(targetSerial, root.Path).ConfigureAwait(true);
    }

    public async Task OpenEntryAsync(RemoteFileItemViewModel? item)
    {
        if (item is null || !item.CanOpenInBrowser || !IsDeviceBrowsable || string.IsNullOrWhiteSpace(_activeDeviceSerial))
        {
            return;
        }

        if (!RemotePath.TryCreate(item.FullPath, out var targetPath))
        {
            HasError = true;
            ErrorMessage = $"Cannot open invalid remote path '{item.FullPath}'.";
            return;
        }

        await LoadDirectoryInternalAsync(_activeDeviceSerial, targetPath.Value).ConfigureAwait(true);
    }

    public async Task NavigateToPathAsync(RemotePath path)
    {
        var targetSerial = _activeDeviceSerial;
        if (!IsDeviceBrowsable || string.IsNullOrWhiteSpace(targetSerial))
        {
            return;
        }

        await LoadDirectoryInternalAsync(targetSerial, path).ConfigureAwait(true);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _deviceRegistry.StateChanged -= OnRegistryStateChanged;
        _workspace.ModeChanged -= OnWorkspaceModeChanged;
        _workspace.PrivacyChanged -= OnWorkspacePrivacyChanged;
        _workspace.SectionChanged -= OnWorkspaceSectionChanged;

        CancelAndDisposeActiveLoad();
    }

    private async Task LoadDirectoryInternalAsync(string targetSerial, RemotePath path)
    {
        var (generation, token) = BeginNewLoad();
        await LoadDirectoryCoreAsync(targetSerial, path, generation, token).ConfigureAwait(false);
    }

    private async Task LoadDirectoryCoreAsync(string targetSerial, RemotePath path, long generation, CancellationToken token)
    {
        await DispatchAsync(() =>
        {
            if (!IsCurrentLoadValid(generation, targetSerial, token))
            {
                return;
            }

            IsLoadingDirectory = true;
            HasError = false;
            ErrorMessage = string.Empty;
            StatusSummary = $"Loading {path.Value}...";
        }).ConfigureAwait(false);

        try
        {
            var result = await _fileManagerService.ListDirectoryAsync(targetSerial, path, token).ConfigureAwait(false);

            if (!IsCurrentLoadValid(generation, targetSerial, token))
            {
                return;
            }

            await DispatchAsync(() =>
            {
                if (!IsCurrentLoadValid(generation, targetSerial, token))
                {
                    return;
                }

                IsLoadingDirectory = false;

                if (!result.IsSuccess)
                {
                    HasError = true;
                    ErrorMessage = result.Error.Message;
                    StatusSummary = $"Failed to load {path.Value}.";
                    return;
                }

                var listing = result.Value;
                CurrentPath = listing.Path;
                HasLoadedDirectory = true;
                SelectedEntry = null;

                ApplyCapability(listing.Capability);
                RebuildBreadcrumbs(listing.Path);
                UpdateSelectedRootForPath(listing.Path);

                Entries.Clear();
                foreach (var entry in listing.Entries)
                {
                    Entries.Add(new RemoteFileItemViewModel(entry, OpenEntryAsync));
                }

                StatusSummary = listing.Capability.AccessState == PathAccessState.Restricted
                    ? $"Access restricted for {listing.Path.Value}"
                    : $"{Entries.Count} item(s) • {(listing.UsedProtocolV2 ? "ADB Sync v2" : "ADB Sync v1")}";

                NotifyComputedStateChanged();
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await DispatchAsync(() =>
            {
                if (generation == Interlocked.Read(ref _loadGeneration))
                {
                    IsLoadingDirectory = false;
                }
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await DispatchAsync(() =>
            {
                if (!IsCurrentLoadValid(generation, targetSerial, token))
                {
                    return;
                }

                IsLoadingDirectory = false;
                HasError = true;
                ErrorMessage = $"Unexpected error while listing '{path.Value}': {ex.Message}";
                StatusSummary = "Directory load failed.";
            }).ConfigureAwait(false);
        }
    }

    private void OnRegistryStateChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        _dispatcher.Post(() =>
        {
            if (!_disposed)
            {
                SynchronizeDeviceContext(triggerLoadIfActive: _workspace.CurrentSection == NavigationSectionId.FileManager);
            }
        });
    }

    private void OnWorkspaceModeChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        _dispatcher.Post(() =>
        {
            if (_disposed)
            {
                return;
            }

            IsAdvancedMode = _workspace.IsAdvancedMode;
            if (_lastAdvancedMode != IsAdvancedMode)
            {
                _lastAdvancedMode = IsAdvancedMode;
                if (IsDeviceBrowsable && _workspace.CurrentSection == NavigationSectionId.FileManager)
                {
                    _ = LoadStorageRootsAsync();
                }
                else
                {
                    _hasAttemptedLoadForDevice = false;
                }
            }
        });
    }

    private void OnWorkspacePrivacyChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        _dispatcher.Post(() =>
        {
            if (!_disposed)
            {
                UpdateSelectedDeviceHeader(_deviceRegistry.SelectedDevice);
            }
        });
    }

    private void OnWorkspaceSectionChanged(object? sender, NavigationSectionId section)
    {
        if (_disposed || section != NavigationSectionId.FileManager)
        {
            return;
        }

        _dispatcher.Post(() =>
        {
            if (!_disposed && IsDeviceBrowsable && !_hasAttemptedLoadForDevice && !IsBusy)
            {
                _ = LoadStorageRootsAsync();
            }
        });
    }

    private void SynchronizeDeviceContext(bool triggerLoadIfActive)
    {
        var selected = _deviceRegistry.SelectedDevice;
        var previousSerial = _activeDeviceSerial;
        var previousBrowsable = IsDeviceBrowsable;

        UpdateSelectedDeviceHeader(selected);

        var nextSerial = selected?.Serial;
        var nextBrowsable = selected is not null
            && selected.Engine == DeviceEngine.Adb
            && selected.Status == DeviceStatus.Online
            && selected.Mode == DeviceMode.System;

        var deviceChanged = !string.Equals(previousSerial, nextSerial, StringComparison.Ordinal);
        var stateChanged = _lastObservedStatus != selected?.Status
            || _lastObservedMode != selected?.Mode
            || _lastObservedEngine != selected?.Engine;

        _activeDeviceSerial = nextSerial;
        _lastObservedStatus = selected?.Status;
        _lastObservedMode = selected?.Mode;
        _lastObservedEngine = selected?.Engine;
        IsDeviceBrowsable = nextBrowsable;

        if (deviceChanged)
        {
            // Device switched or cleared: invalidate all in-flight operations and clear previous device's listing
            // so entries from Device A can never appear under Device B's header.
            InvalidateActiveLoads();
            ClearBrowserStateForDeviceChange();
            _hasAttemptedLoadForDevice = false;

            if (nextBrowsable && triggerLoadIfActive)
            {
                _ = LoadStorageRootsAsync();
            }

            return;
        }

        if (!nextBrowsable)
        {
            // Same device disconnected / went offline / rebooted into Fastboot or Recovery:
            // cancel any pending loads, disable remote actions, and preserve last visible context read-only.
            if (previousBrowsable || IsBusy)
            {
                InvalidateActiveLoads();
                IsLoadingRoots = false;
                IsLoadingDirectory = false;
                StatusSummary = DeviceUnavailableMessage;
            }

            return;
        }

        if ((stateChanged && !previousBrowsable) || (!_hasAttemptedLoadForDevice && triggerLoadIfActive))
        {
            if (triggerLoadIfActive)
            {
                _ = LoadStorageRootsAsync();
            }
        }
    }

    private void UpdateSelectedDeviceHeader(AndroidDevice? selected)
    {
        if (selected is null)
        {
            HasSelectedDevice = false;
            SelectedDeviceTitle = "No device selected";
            SelectedDeviceSubtitle = "Connect an authorized Android device over USB or Wireless Debugging.";
            DeviceConnectionBadge = "Disconnected";
            DeviceUnavailableMessage = "No Android device is connected or selected. Connect an authorized device in System mode to browse storage.";
            return;
        }

        HasSelectedDevice = true;
        var serialDisplay = _workspace.MaskSerialNumbers ? SerialMasker.Mask(selected.Serial) : selected.Serial;
        SelectedDeviceTitle = selected.DisplayName;
        SelectedDeviceSubtitle = $"{serialDisplay} • {selected.Engine} • {selected.Mode}";

        if (selected.Engine != DeviceEngine.Adb)
        {
            DeviceConnectionBadge = selected.Engine.ToString();
            DeviceUnavailableMessage = $"File browsing requires an online ADB System session (device is currently in {selected.Engine} / {selected.Mode} mode).";
        }
        else if (selected.Status is DeviceStatus.Unauthorized or DeviceStatus.Authorizing)
        {
            DeviceConnectionBadge = "Unauthorized";
            DeviceUnavailableMessage = "USB debugging is not authorized on this device. Accept the RSA debugging prompt on the phone screen, then refresh.";
        }
        else if (selected.Status != DeviceStatus.Online)
        {
            DeviceConnectionBadge = selected.Status.ToString();
            DeviceUnavailableMessage = $"Selected device '{selected.DisplayName}' is currently {selected.Status}. Reconnect the device to resume browsing.";
        }
        else if (selected.Mode != DeviceMode.System)
        {
            DeviceConnectionBadge = selected.Mode.ToString();
            DeviceUnavailableMessage = $"File browsing is unavailable while the device is in {selected.Mode} mode. Boot to normal Android System mode to browse storage.";
        }
        else
        {
            DeviceConnectionBadge = "Online • ADB";
            DeviceUnavailableMessage = string.Empty;
        }
    }

    private void ApplyCapability(DirectoryCapabilityInfo capability)
    {
        CurrentAccessState = capability.AccessState;
        IsScopedStoragePath = capability.IsScopedStoragePath;
        RestrictionNotice = capability.RestrictionNotice ?? string.Empty;
        CurrentMountSummary = capability.MountInfo is not null
            ? $"{capability.MountInfo.MountPoint} ({capability.MountInfo.FilesystemType}, {(capability.MountInfo.IsReadOnly ? "read-only" : "read-write")})"
            : string.Empty;
    }

    private void RebuildBreadcrumbs(RemotePath path)
    {
        Breadcrumbs.Clear();

        if (path.IsRoot)
        {
            Breadcrumbs.Add(new BreadcrumbSegmentViewModel("/", RemotePath.Root, isLast: true, NavigateToPathAsync));
            return;
        }

        var parts = path.Value.Split('/', StringSplitOptions.RemoveEmptyEntries);
        Breadcrumbs.Add(new BreadcrumbSegmentViewModel("/", RemotePath.Root, isLast: false, NavigateToPathAsync));

        var current = RemotePath.Root;
        for (var i = 0; i < parts.Length; i++)
        {
            current = current.Combine(parts[i]);
            Breadcrumbs.Add(new BreadcrumbSegmentViewModel(parts[i], current, isLast: i == parts.Length - 1, NavigateToPathAsync));
        }
    }

    private void MarkSelectedRoot(StorageRootItemViewModel selected)
    {
        SelectedRoot = selected;
        foreach (var root in StorageRoots)
        {
            root.IsSelected = ReferenceEquals(root, selected);
        }
    }

    private void UpdateSelectedRootForPath(RemotePath path)
    {
        StorageRootItemViewModel? best = null;
        var bestLen = -1;
        foreach (var root in StorageRoots)
        {
            var rootVal = root.Path.Value;
            var matches = rootVal == "/"
                || string.Equals(path.Value, rootVal, StringComparison.Ordinal)
                || (path.Value.Length > rootVal.Length
                    && path.Value.StartsWith(rootVal, StringComparison.Ordinal)
                    && path.Value[rootVal.Length] == '/');
            if (matches && rootVal.Length > bestLen)
            {
                best = root;
                bestLen = rootVal.Length;
            }
        }

        if (best is not null)
        {
            MarkSelectedRoot(best);
        }
    }

    private void ClearBrowserStateForDeviceChange()
    {
        IsLoadingRoots = false;
        IsLoadingDirectory = false;
        HasLoadedDirectory = false;
        HasError = false;
        ErrorMessage = string.Empty;
        RestrictionNotice = string.Empty;
        CurrentMountSummary = string.Empty;
        IsScopedStoragePath = false;
        CurrentAccessState = PathAccessState.Unverified;
        CurrentPath = null;
        SelectedEntry = null;
        SelectedRoot = null;
        StorageRoots.Clear();
        Breadcrumbs.Clear();
        Entries.Clear();
        StatusSummary = HasSelectedDevice ? DeviceUnavailableMessage : "No device selected";
        NotifyComputedStateChanged();
    }

    private (long Generation, CancellationToken Token) BeginNewLoad()
    {
        CancelAndDisposeActiveLoad();
        var generation = Interlocked.Increment(ref _loadGeneration);
        var cts = new CancellationTokenSource();
        _activeLoadCts = cts;
        return (generation, cts.Token);
    }

    private void InvalidateActiveLoads()
    {
        Interlocked.Increment(ref _loadGeneration);
        CancelAndDisposeActiveLoad();
    }

    private void CancelAndDisposeActiveLoad()
    {
        var previous = Interlocked.Exchange(ref _activeLoadCts, null);
        if (previous is not null)
        {
            try
            {
                previous.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                previous.Dispose();
            }
        }
    }

    private bool IsCurrentLoadValid(long generation, string targetSerial, CancellationToken token) =>
        !_disposed
        && !token.IsCancellationRequested
        && generation == Interlocked.Read(ref _loadGeneration)
        && string.Equals(_activeDeviceSerial, targetSerial, StringComparison.Ordinal);

    private Task DispatchAsync(Action action)
    {
        if (_dispatcher.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _dispatcher.Post(() =>
        {
            try
            {
                action();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        return tcs.Task;
    }

    private void NotifyComputedStateChanged()
    {
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(HasStorageRoots));
        OnPropertyChanged(nameof(HasEntries));
        OnPropertyChanged(nameof(IsEmptyDirectory));
        OnPropertyChanged(nameof(CanRefresh));
        OnPropertyChanged(nameof(CanNavigateUp));
        RefreshCommand.NotifyCanExecuteChanged();
        NavigateUpCommand.NotifyCanExecuteChanged();
    }
}
