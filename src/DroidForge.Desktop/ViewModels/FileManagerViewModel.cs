using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using DroidForge.Core.ValueObjects;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;
using DroidForge.Modules;

namespace DroidForge.Desktop.ViewModels;

/// <summary>
/// Presentation-layer File Manager ViewModel consuming <see cref="IFileManagerService"/>,
/// <see cref="ITransferQueueService"/>, <see cref="IDeviceRegistry"/>, and <see cref="IHostFilePicker"/>.
/// Coordinates storage root discovery, directory navigation, breadcrumbs, access-state indicators,
/// safe host-picked transfers (via persistent queue), create/rename/confirmation-gated delete,
/// device-identity revalidation, cancellation, and stale-result suppression.
/// </summary>
public sealed partial class FileManagerViewModel : ViewModelBase, IDisposable
{
    private readonly IFileManagerService _fileManagerService;
    private readonly ITransferQueueService _transferQueueService;
    private readonly IDeviceRegistry _deviceRegistry;
    private readonly IWorkspaceContext _workspace;
    private readonly IHostFilePicker _hostFilePicker;
    private readonly IUiDispatcher _dispatcher;

    private readonly ConcurrentDictionary<Guid, string> _trackedJobNames = new();

    private CancellationTokenSource? _activeLoadCts;
    private CancellationTokenSource? _activeOperationCts;
    private long _loadGeneration;
    private string? _activeDeviceSerial;
    private DeviceStatus? _lastObservedStatus;
    private DeviceMode? _lastObservedMode;
    private DeviceEngine? _lastObservedEngine;
    private bool _lastAdvancedMode;
    private bool _hasAttemptedLoadForDevice;
    private bool _disposed;

    // Captured target snapshot for inline Create Folder / Rename so changing device/folder cannot redirect them.
    private string? _pendingInlineSerial;
    private RemotePath? _pendingInlineDirectory;
    private RemoteFileItemViewModel? _pendingRenameEntry;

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
    private bool _isOperationRunning;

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
    private bool _currentCanCreateDirectory;

    [ObservableProperty]
    private bool _currentCanUpload;

    [ObservableProperty]
    private bool _currentCanRename;

    [ObservableProperty]
    private bool _currentCanDelete;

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

    [ObservableProperty]
    private ConflictPolicyOption _selectedConflictPolicyOption;

    [ObservableProperty]
    private bool _isCreatingFolder;

    [ObservableProperty]
    private bool _isRenamingItem;

    [ObservableProperty]
    private string _inlineEditorPrompt = string.Empty;

    [ObservableProperty]
    private string _inlineNameInput = string.Empty;

    [ObservableProperty]
    private string _operationFeedback = string.Empty;

    [ObservableProperty]
    private bool _isOperationFeedbackWarning;

    [ObservableProperty]
    private bool _isOperationFeedbackError;

    [ObservableProperty]
    private bool _isOperationFeedbackSuccess;

    [ObservableProperty]
    private string _partialUploadNotice = string.Empty;

    public FileManagerViewModel(
        IFileManagerService fileManagerService,
        ITransferQueueService transferQueueService,
        IDeviceRegistry deviceRegistry,
        IWorkspaceContext workspace,
        IHostFilePicker hostFilePicker,
        IUiDispatcher dispatcher,
        TransferQueueViewModel? transferQueueViewModel = null)
    {
        _fileManagerService = fileManagerService ?? throw new ArgumentNullException(nameof(fileManagerService));
        _transferQueueService = transferQueueService ?? throw new ArgumentNullException(nameof(transferQueueService));
        _deviceRegistry = deviceRegistry ?? throw new ArgumentNullException(nameof(deviceRegistry));
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _hostFilePicker = hostFilePicker ?? throw new ArgumentNullException(nameof(hostFilePicker));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));

        TransferQueue = transferQueueViewModel
            ?? new TransferQueueViewModel(_transferQueueService, _deviceRegistry, _workspace, _dispatcher);

        ConflictPolicies =
        [
            new(TransferConflictPolicy.Skip, "Skip existing", "Leave existing destination files untouched."),
            new(TransferConflictPolicy.Rename, "Keep both (rename)", "Automatically append ' (1)', ' (2)', etc. to avoid overwriting."),
            new(TransferConflictPolicy.OverwriteWithConfirmation, "Overwrite (confirm)", "Prompt for explicit confirmation before replacing an existing file."),
        ];
        _selectedConflictPolicyOption = ConflictPolicies[0];

        _isAdvancedMode = _workspace.IsAdvancedMode;
        _lastAdvancedMode = _isAdvancedMode;

        _deviceRegistry.StateChanged += OnRegistryStateChanged;
        _workspace.ModeChanged += OnWorkspaceModeChanged;
        _workspace.PrivacyChanged += OnWorkspacePrivacyChanged;
        _workspace.SectionChanged += OnWorkspaceSectionChanged;
        _transferQueueService.JobUpdated += OnTransferJobUpdated;

        SynchronizeDeviceContext(triggerLoadIfActive: _workspace.CurrentSection == NavigationSectionId.FileManager);
    }

    public ObservableCollection<StorageRootItemViewModel> StorageRoots { get; } = [];

    public ObservableCollection<BreadcrumbSegmentViewModel> Breadcrumbs { get; } = [];

    public ObservableCollection<RemoteFileItemViewModel> Entries { get; } = [];

    public TransferQueueViewModel TransferQueue { get; }

    public IReadOnlyList<ConflictPolicyOption> ConflictPolicies { get; }

    public TransferConflictPolicy SelectedConflictPolicy => SelectedConflictPolicyOption.Policy;

    public bool IsBusy => IsLoadingRoots || IsLoadingDirectory;

    public bool HasStorageRoots => StorageRoots.Count > 0;

    public bool HasEntries => Entries.Count > 0;

    public bool HasRestrictionNotice => !string.IsNullOrWhiteSpace(RestrictionNotice);

    public bool HasMountSummary => !string.IsNullOrWhiteSpace(CurrentMountSummary);

    public bool IsInlineEditorOpen => IsCreatingFolder || IsRenamingItem;

    public bool HasOperationFeedback => !string.IsNullOrWhiteSpace(OperationFeedback);

    public bool IsOperationFeedbackInfo => HasOperationFeedback && !IsOperationFeedbackWarning && !IsOperationFeedbackError && !IsOperationFeedbackSuccess;

    public bool HasPartialUploadNotice => !string.IsNullOrWhiteSpace(PartialUploadNotice);

    public bool IsEmptyDirectory =>
        IsDeviceBrowsable
        && HasLoadedDirectory
        && !IsBusy
        && !HasError
        && !IsAccessRestricted
        && Entries.Count == 0;

    public bool CanRefresh => IsDeviceBrowsable && !IsBusy;

    public bool CanNavigateUp => IsDeviceBrowsable && !IsBusy && CurrentPath is { IsRoot: false };

    public bool HasSelectedEntry => SelectedEntry is not null;

    public bool SelectedIsRegularFile => SelectedEntry is { IsRegularFile: true };

    public bool CanOpenSelected => IsDeviceBrowsable && !IsBusy && SelectedEntry is { CanOpenInBrowser: true };

    public bool CanUpload => IsDeviceBrowsable && !IsBusy && !IsOperationRunning && CurrentPath is not null && CurrentCanUpload;

    public bool CanDownload => IsDeviceBrowsable && !IsBusy && !IsOperationRunning && SelectedEntry is { IsRegularFile: true };

    public bool CanCreateDirectory => IsDeviceBrowsable && !IsBusy && !IsOperationRunning && CurrentPath is not null && CurrentCanCreateDirectory;

    public bool CanRename => IsDeviceBrowsable && !IsBusy && !IsOperationRunning && SelectedEntry is not null && CurrentCanRename;

    public bool CanDelete => IsDeviceBrowsable && !IsBusy && !IsOperationRunning && SelectedEntry is not null && CurrentCanDelete;

    public string DeleteButtonLabel => SelectedEntry switch
    {
        { IsDirectory: true } => "Delete Folder...",
        { IsRegularFile: true } => "Delete File...",
        { IsSymlink: true } => "Delete Link...",
        _ => "Delete...",
    };

    partial void OnIsLoadingRootsChanged(bool value) => NotifyComputedStateChanged();

    partial void OnIsLoadingDirectoryChanged(bool value) => NotifyComputedStateChanged();

    partial void OnIsOperationRunningChanged(bool value) => NotifyComputedStateChanged();

    partial void OnIsDeviceBrowsableChanged(bool value) => NotifyComputedStateChanged();

    partial void OnHasLoadedDirectoryChanged(bool value) => NotifyComputedStateChanged();

    partial void OnHasErrorChanged(bool value) => NotifyComputedStateChanged();

    partial void OnSelectedEntryChanged(RemoteFileItemViewModel? value)
    {
        OnPropertyChanged(nameof(DeleteButtonLabel));
        NotifyComputedStateChanged();
    }

    partial void OnIsCreatingFolderChanged(bool value) => OnPropertyChanged(nameof(IsInlineEditorOpen));

    partial void OnIsRenamingItemChanged(bool value) => OnPropertyChanged(nameof(IsInlineEditorOpen));

    partial void OnOperationFeedbackChanged(string value)
    {
        OnPropertyChanged(nameof(HasOperationFeedback));
        OnPropertyChanged(nameof(IsOperationFeedbackInfo));
    }

    partial void OnIsOperationFeedbackWarningChanged(bool value) => OnPropertyChanged(nameof(IsOperationFeedbackInfo));

    partial void OnIsOperationFeedbackErrorChanged(bool value) => OnPropertyChanged(nameof(IsOperationFeedbackInfo));

    partial void OnIsOperationFeedbackSuccessChanged(bool value) => OnPropertyChanged(nameof(IsOperationFeedbackInfo));

    partial void OnPartialUploadNoticeChanged(string value) => OnPropertyChanged(nameof(HasPartialUploadNotice));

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

        CloseInlineEditor();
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

        CloseInlineEditor();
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
                    ResetDirectoryCapabilities();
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

        CloseInlineEditor();
        MarkSelectedRoot(root);
        await LoadDirectoryInternalAsync(targetSerial, root.Path).ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(CanOpenSelected))]
    public Task OpenSelectedAsync() => OpenEntryAsync(SelectedEntry);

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

        CloseInlineEditor();
        await LoadDirectoryInternalAsync(_activeDeviceSerial, targetPath.Value).ConfigureAwait(true);
    }

    public async Task NavigateToPathAsync(RemotePath path)
    {
        var targetSerial = _activeDeviceSerial;
        if (!IsDeviceBrowsable || string.IsNullOrWhiteSpace(targetSerial))
        {
            return;
        }

        CloseInlineEditor();
        await LoadDirectoryInternalAsync(targetSerial, path).ConfigureAwait(true);
    }

    // -------------------------------------------------------------------------
    // Phase 4B — Safe File Operations (Persistent Queue + OperationEngine)
    // -------------------------------------------------------------------------

    [RelayCommand(CanExecute = nameof(CanUpload))]
    public async Task UploadFileAsync()
    {
        var capturedSerial = _activeDeviceSerial;
        var capturedDirectory = CurrentPath;
        var capturedPolicy = SelectedConflictPolicy;

        if (!CanUpload || string.IsNullOrWhiteSpace(capturedSerial) || capturedDirectory is null)
        {
            return;
        }

        CloseInlineEditor();
        var opToken = BeginOperation();
        try
        {
            var pickedFile = await _hostFilePicker.PickFileForUploadAsync(
                $"Upload file to {capturedDirectory.Value}",
                opToken).ConfigureAwait(true);

            if (string.IsNullOrWhiteSpace(pickedFile))
            {
                SetOperationFeedback("Upload cancelled (no local file selected).", isWarning: false, isError: false, isSuccess: false);
                return;
            }

            // Revalidate device & directory identity after picker closes — never silently redirect!
            if (!TryValidateCapturedTarget(capturedSerial, capturedDirectory, out var staleError))
            {
                SetOperationFeedback(staleError!, isWarning: true, isError: false, isSuccess: false);
                return;
            }

            var enqueueResult = await _transferQueueService.EnqueueUploadAsync(
                capturedSerial,
                pickedFile,
                capturedDirectory.Value,
                conflictPolicy: capturedPolicy,
                cancellationToken: opToken).ConfigureAwait(true);

            if (!enqueueResult.IsSuccess)
            {
                SetOperationFeedback($"Upload could not be queued: {enqueueResult.Error.Message}", isWarning: false, isError: true, isSuccess: false);
                return;
            }

            var job = enqueueResult.Value;
            var fileName = Path.GetFileName(job.SourcePath);
            _trackedJobNames[job.Id] = fileName;
            PartialUploadNotice = string.Empty;

            // Never claim completion at enqueue time — report queued state honestly until TransferQueueService confirms Completed!
            SetOperationFeedback(
                $"Upload queued: '{fileName}' → '{job.DestinationPath}' (Conflict policy: {capturedPolicy}).",
                isWarning: false,
                isError: false,
                isSuccess: false);
        }
        catch (OperationCanceledException)
        {
            SetOperationFeedback("Upload cancelled.", isWarning: true, isError: false, isSuccess: false);
        }
        catch (Exception ex)
        {
            SetOperationFeedback($"Upload failed unexpectedly: {ex.Message}", isWarning: false, isError: true, isSuccess: false);
        }
        finally
        {
            EndOperation();
        }
    }

    [RelayCommand(CanExecute = nameof(CanDownload))]
    public async Task DownloadSelectedAsync()
    {
        var capturedSerial = _activeDeviceSerial;
        var capturedDirectory = CurrentPath;
        var capturedEntry = SelectedEntry;
        var capturedPolicy = SelectedConflictPolicy;

        if (!CanDownload || string.IsNullOrWhiteSpace(capturedSerial) || capturedDirectory is null || capturedEntry is null)
        {
            return;
        }

        if (!RemotePath.TryCreate(capturedEntry.FullPath, out var remoteSource))
        {
            SetOperationFeedback($"Cannot download invalid remote path '{capturedEntry.FullPath}'.", isWarning: false, isError: true, isSuccess: false);
            return;
        }

        CloseInlineEditor();
        var opToken = BeginOperation();
        try
        {
            var destinationFolder = await _hostFilePicker.PickDestinationFolderAsync(
                $"Download '{capturedEntry.Name}' to folder",
                opToken).ConfigureAwait(true);

            if (string.IsNullOrWhiteSpace(destinationFolder))
            {
                SetOperationFeedback("Download cancelled (no destination folder selected).", isWarning: false, isError: false, isSuccess: false);
                return;
            }

            // Revalidate device & directory identity after picker closes — never silently redirect!
            if (!TryValidateCapturedTarget(capturedSerial, capturedDirectory, out var staleError))
            {
                SetOperationFeedback(staleError!, isWarning: true, isError: false, isSuccess: false);
                return;
            }

            var enqueueResult = await _transferQueueService.EnqueueDownloadAsync(
                capturedSerial,
                remoteSource.Value,
                destinationFolder,
                conflictPolicy: capturedPolicy,
                cancellationToken: opToken).ConfigureAwait(true);

            if (!enqueueResult.IsSuccess)
            {
                SetOperationFeedback($"Download could not be queued: {enqueueResult.Error.Message}", isWarning: false, isError: true, isSuccess: false);
                return;
            }

            var job = enqueueResult.Value;
            _trackedJobNames[job.Id] = capturedEntry.Name;

            SetOperationFeedback(
                $"Download queued: '{capturedEntry.Name}' → '{job.DestinationPath}' (Conflict policy: {capturedPolicy}).",
                isWarning: false,
                isError: false,
                isSuccess: false);
        }
        catch (OperationCanceledException)
        {
            SetOperationFeedback("Download cancelled.", isWarning: true, isError: false, isSuccess: false);
        }
        catch (Exception ex)
        {
            SetOperationFeedback($"Download failed unexpectedly: {ex.Message}", isWarning: false, isError: true, isSuccess: false);
        }
        finally
        {
            EndOperation();
        }
    }

    [RelayCommand(CanExecute = nameof(CanCreateDirectory))]
    public void BeginCreateFolder()
    {
        if (!CanCreateDirectory || CurrentPath is null || string.IsNullOrWhiteSpace(_activeDeviceSerial))
        {
            return;
        }

        _pendingInlineSerial = _activeDeviceSerial;
        _pendingInlineDirectory = CurrentPath;
        _pendingRenameEntry = null;
        IsRenamingItem = false;
        IsCreatingFolder = true;
        InlineEditorPrompt = $"New folder in {CurrentPath.Value.Value}:";
        InlineNameInput = string.Empty;
    }

    [RelayCommand(CanExecute = nameof(CanRename))]
    public void BeginRename()
    {
        if (!CanRename || CurrentPath is null || SelectedEntry is null || string.IsNullOrWhiteSpace(_activeDeviceSerial))
        {
            return;
        }

        _pendingInlineSerial = _activeDeviceSerial;
        _pendingInlineDirectory = CurrentPath;
        _pendingRenameEntry = SelectedEntry;
        IsCreatingFolder = false;
        IsRenamingItem = true;
        InlineEditorPrompt = $"Rename '{SelectedEntry.Name}':";
        InlineNameInput = SelectedEntry.Name;
    }

    [RelayCommand]
    public void CancelInlineEditor() => CloseInlineEditor();

    [RelayCommand]
    public async Task SubmitInlineEditorAsync()
    {
        if (IsCreatingFolder)
        {
            await ExecuteCreateDirectoryAsync().ConfigureAwait(true);
        }
        else if (IsRenamingItem)
        {
            await ExecuteRenameAsync().ConfigureAwait(true);
        }
    }

    [RelayCommand(CanExecute = nameof(CanDelete))]
    public async Task DeleteSelectedAsync()
    {
        var capturedSerial = _activeDeviceSerial;
        var capturedDirectory = CurrentPath;
        var capturedEntry = SelectedEntry;

        if (!CanDelete || string.IsNullOrWhiteSpace(capturedSerial) || capturedDirectory is null || capturedEntry is null)
        {
            return;
        }

        if (!RemotePath.TryCreate(capturedEntry.FullPath, out var targetPath))
        {
            SetOperationFeedback($"Cannot delete invalid remote path '{capturedEntry.FullPath}'.", isWarning: false, isError: true, isSuccess: false);
            return;
        }

        CloseInlineEditor();
        var opToken = BeginOperation();
        try
        {
            if (!TryValidateCapturedTarget(capturedSerial, capturedDirectory, out var staleError))
            {
                SetOperationFeedback(staleError!, isWarning: true, isError: false, isSuccess: false);
                return;
            }

            // Routed through FileManagerService -> OperationEngine + ModalConfirmationService (explicit confirmation required!).
            var (_, outcome) = await _fileManagerService.DeleteAsync(capturedSerial, [targetPath.Value], opToken)
                .ConfigureAwait(true);

            if (!outcome.IsSuccess)
            {
                if (outcome.Error.Code == ErrorCode.ConfirmationDeclined)
                {
                    SetOperationFeedback($"Deletion cancelled — '{capturedEntry.Name}' was preserved.", isWarning: false, isError: false, isSuccess: false);
                    return;
                }

                if (outcome.Error.Code == ErrorCode.Cancelled)
                {
                    SetOperationFeedback($"Deletion of '{capturedEntry.Name}' was cancelled.", isWarning: true, isError: false, isSuccess: false);
                    return;
                }

                SetOperationFeedback($"Delete failed: {outcome.Error.Message}", isWarning: false, isError: true, isSuccess: false);
                return;
            }

            SetOperationFeedback($"Deleted '{capturedEntry.Name}' from device.", isWarning: false, isError: false, isSuccess: true);
            await RefreshIfStillViewingAsync(capturedSerial, capturedDirectory.Value).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            SetOperationFeedback("Deletion cancelled.", isWarning: true, isError: false, isSuccess: false);
        }
        catch (Exception ex)
        {
            SetOperationFeedback($"Delete failed unexpectedly: {ex.Message}", isWarning: false, isError: true, isSuccess: false);
        }
        finally
        {
            EndOperation();
        }
    }

    [RelayCommand]
    public void DismissOperationFeedback()
    {
        OperationFeedback = string.Empty;
        PartialUploadNotice = string.Empty;
        IsOperationFeedbackWarning = false;
        IsOperationFeedbackError = false;
        IsOperationFeedbackSuccess = false;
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
        _transferQueueService.JobUpdated -= OnTransferJobUpdated;

        CancelAndDisposeActiveLoad();
        CancelAndDisposeActiveOperation();
        TransferQueue.Dispose();
    }

    private async Task ExecuteCreateDirectoryAsync()
    {
        var capturedSerial = _pendingInlineSerial;
        var capturedDirectory = _pendingInlineDirectory;
        var folderName = InlineNameInput.Trim();

        if (string.IsNullOrWhiteSpace(folderName))
        {
            SetOperationFeedback("Enter a folder name before creating.", isWarning: true, isError: false, isSuccess: false);
            return;
        }

        if (!TryValidateCapturedTarget(capturedSerial, capturedDirectory, out var staleError))
        {
            CloseInlineEditor();
            SetOperationFeedback(staleError!, isWarning: true, isError: false, isSuccess: false);
            return;
        }

        var opToken = BeginOperation();
        try
        {
            var (_, outcome) = await _fileManagerService.CreateDirectoryAsync(
                capturedSerial!,
                capturedDirectory!.Value,
                folderName,
                opToken).ConfigureAwait(true);

            if (!outcome.IsSuccess)
            {
                if (outcome.Error.Code == ErrorCode.Cancelled)
                {
                    SetOperationFeedback("Create folder cancelled.", isWarning: true, isError: false, isSuccess: false);
                    return;
                }

                SetOperationFeedback($"Create folder failed: {outcome.Error.Message}", isWarning: false, isError: true, isSuccess: false);
                return;
            }

            CloseInlineEditor();
            SetOperationFeedback($"Created folder '{outcome.Value.FileName}'.", isWarning: false, isError: false, isSuccess: true);
            await RefreshIfStillViewingAsync(capturedSerial!, capturedDirectory.Value).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            SetOperationFeedback("Create folder cancelled.", isWarning: true, isError: false, isSuccess: false);
        }
        catch (Exception ex)
        {
            SetOperationFeedback($"Create folder failed unexpectedly: {ex.Message}", isWarning: false, isError: true, isSuccess: false);
        }
        finally
        {
            EndOperation();
        }
    }

    private async Task ExecuteRenameAsync()
    {
        var capturedSerial = _pendingInlineSerial;
        var capturedDirectory = _pendingInlineDirectory;
        var capturedEntry = _pendingRenameEntry;
        var newName = InlineNameInput.Trim();

        if (capturedEntry is null || string.IsNullOrWhiteSpace(newName))
        {
            SetOperationFeedback("Enter a new name before renaming.", isWarning: true, isError: false, isSuccess: false);
            return;
        }

        if (!TryValidateCapturedTarget(capturedSerial, capturedDirectory, out var staleError))
        {
            CloseInlineEditor();
            SetOperationFeedback(staleError!, isWarning: true, isError: false, isSuccess: false);
            return;
        }

        if (!RemotePath.TryCreate(capturedEntry.FullPath, out var sourcePath))
        {
            CloseInlineEditor();
            SetOperationFeedback($"Cannot rename invalid remote path '{capturedEntry.FullPath}'.", isWarning: false, isError: true, isSuccess: false);
            return;
        }

        var opToken = BeginOperation();
        try
        {
            var (_, outcome) = await _fileManagerService.RenameAsync(
                capturedSerial!,
                sourcePath.Value,
                newName,
                opToken).ConfigureAwait(true);

            if (!outcome.IsSuccess)
            {
                if (outcome.Error.Code == ErrorCode.Cancelled)
                {
                    SetOperationFeedback("Rename cancelled.", isWarning: true, isError: false, isSuccess: false);
                    return;
                }

                SetOperationFeedback($"Rename failed: {outcome.Error.Message}", isWarning: false, isError: true, isSuccess: false);
                return;
            }

            CloseInlineEditor();
            SetOperationFeedback($"Renamed '{capturedEntry.Name}' to '{outcome.Value.FileName}'.", isWarning: false, isError: false, isSuccess: true);
            await RefreshIfStillViewingAsync(capturedSerial!, capturedDirectory!.Value).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            SetOperationFeedback("Rename cancelled.", isWarning: true, isError: false, isSuccess: false);
        }
        catch (Exception ex)
        {
            SetOperationFeedback($"Rename failed unexpectedly: {ex.Message}", isWarning: false, isError: true, isSuccess: false);
        }
        finally
        {
            EndOperation();
        }
    }

    private void OnTransferJobUpdated(object? sender, TransferJob job)
    {
        if (_disposed || !_trackedJobNames.TryGetValue(job.Id, out var displayName))
        {
            return;
        }

        _dispatcher.Post(() =>
        {
            if (_disposed)
            {
                return;
            }

            var verb = job.Direction == TransferDirection.Upload ? "Upload" : "Download";
            switch (job.State)
            {
                case TransferJobState.Running:
                    var pct = job.ProgressPercent is { } p ? $" ({p:0}%)" : string.Empty;
                    SetOperationFeedback($"{verb} in progress: '{displayName}'{pct}...", isWarning: false, isError: false, isSuccess: false);
                    break;

                case TransferJobState.Completed:
                    _trackedJobNames.TryRemove(job.Id, out _);
                    PartialUploadNotice = string.Empty;
                    var isSkipped = job.PartialFileState?.Contains("Skipped", StringComparison.OrdinalIgnoreCase) == true;
                    if (isSkipped)
                    {
                        SetOperationFeedback($"{verb} skipped for '{displayName}': {job.PartialFileState}", isWarning: true, isError: false, isSuccess: false);
                    }
                    else
                    {
                        SetOperationFeedback($"{verb} completed: '{displayName}' ({job.IntegrityStatus}).", isWarning: false, isError: false, isSuccess: true);
                        if (job.Direction == TransferDirection.Upload
                            && string.Equals(_activeDeviceSerial, job.DeviceSerial, StringComparison.Ordinal)
                            && RemotePath.TryCreate(job.DestinationPath, out var uploadedPath)
                            && CurrentPath == uploadedPath.Value.Parent
                            && IsDeviceBrowsable
                            && !IsBusy)
                        {
                            _ = LoadDirectoryInternalAsync(job.DeviceSerial, uploadedPath.Value.Parent);
                        }
                    }

                    break;

                case TransferJobState.Cancelled:
                    _trackedJobNames.TryRemove(job.Id, out _);
                    if (job.Direction == TransferDirection.Upload && !string.IsNullOrWhiteSpace(job.PartialFileState))
                    {
                        PartialUploadNotice = job.PartialFileState;
                    }

                    SetOperationFeedback(
                        $"{verb} cancelled for '{displayName}': {job.ErrorMessage ?? job.PartialFileState ?? "Cancelled."}",
                        isWarning: true,
                        isError: false,
                        isSuccess: false);
                    break;

                case TransferJobState.Failed:
                case TransferJobState.Interrupted:
                    _trackedJobNames.TryRemove(job.Id, out _);
                    if (job.Direction == TransferDirection.Upload && !string.IsNullOrWhiteSpace(job.PartialFileState))
                    {
                        PartialUploadNotice = job.PartialFileState;
                    }

                    SetOperationFeedback(
                        $"{verb} {job.State.ToString().ToLowerInvariant()} for '{displayName}': {job.ErrorMessage ?? "Transfer did not complete."}",
                        isWarning: false,
                        isError: true,
                        isSuccess: false);
                    break;
            }
        });
    }

    private bool TryValidateCapturedTarget(string? capturedSerial, RemotePath? capturedDirectory, out string? error)
    {
        error = null;
        if (_disposed)
        {
            error = "File Manager is closing; operation aborted.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(capturedSerial) || capturedDirectory is null)
        {
            error = "No valid target device or directory was selected.";
            return false;
        }

        var liveSelected = _deviceRegistry.SelectedDevice;
        if (liveSelected is null || !string.Equals(liveSelected.Serial, capturedSerial, StringComparison.Ordinal))
        {
            error = "Selected device changed before execution; operation was aborted to avoid redirecting to another device.";
            return false;
        }

        if (liveSelected.Engine != DeviceEngine.Adb || liveSelected.Status != DeviceStatus.Online || liveSelected.Mode != DeviceMode.System)
        {
            error = $"Target device '{liveSelected.DisplayName}' is no longer online in ADB System mode ({liveSelected.Status}); operation aborted.";
            return false;
        }

        if (!string.Equals(_activeDeviceSerial, capturedSerial, StringComparison.Ordinal) || CurrentPath != capturedDirectory)
        {
            error = "Current directory or selection changed before execution; operation aborted.";
            return false;
        }

        return true;
    }

    private async Task RefreshIfStillViewingAsync(string serial, RemotePath directory)
    {
        if (!_disposed
            && IsDeviceBrowsable
            && string.Equals(_activeDeviceSerial, serial, StringComparison.Ordinal)
            && CurrentPath == directory)
        {
            await LoadDirectoryInternalAsync(serial, directory).ConfigureAwait(true);
        }
    }

    private void CloseInlineEditor()
    {
        IsCreatingFolder = false;
        IsRenamingItem = false;
        InlineEditorPrompt = string.Empty;
        InlineNameInput = string.Empty;
        _pendingInlineSerial = null;
        _pendingInlineDirectory = null;
        _pendingRenameEntry = null;
    }

    private void SetOperationFeedback(string message, bool isWarning, bool isError, bool isSuccess)
    {
        IsOperationFeedbackWarning = isWarning;
        IsOperationFeedbackError = isError;
        IsOperationFeedbackSuccess = isSuccess;
        OperationFeedback = message;
    }

    private CancellationToken BeginOperation()
    {
        CancelAndDisposeActiveOperation();
        var cts = new CancellationTokenSource();
        _activeOperationCts = cts;
        IsOperationRunning = true;
        return cts.Token;
    }

    private void EndOperation()
    {
        IsOperationRunning = false;
        CancelAndDisposeActiveOperation();
    }

    private void CancelAndDisposeActiveOperation()
    {
        var prev = Interlocked.Exchange(ref _activeOperationCts, null);
        if (prev is not null)
        {
            try
            {
                prev.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                prev.Dispose();
            }
        }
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
            InvalidateActiveLoads();
            CancelAndDisposeActiveOperation();
            CloseInlineEditor();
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
            if (previousBrowsable || IsBusy || IsOperationRunning)
            {
                InvalidateActiveLoads();
                CancelAndDisposeActiveOperation();
                CloseInlineEditor();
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
        CurrentCanCreateDirectory = capability.CanCreateDirectory;
        CurrentCanUpload = capability.CanUpload;
        CurrentCanRename = capability.CanRename;
        CurrentCanDelete = capability.CanDelete;
        RestrictionNotice = capability.RestrictionNotice ?? string.Empty;
        CurrentMountSummary = capability.MountInfo is not null
            ? $"{capability.MountInfo.MountPoint} ({capability.MountInfo.FilesystemType}, {(capability.MountInfo.IsReadOnly ? "read-only" : "read-write")})"
            : string.Empty;
    }

    private void ResetDirectoryCapabilities()
    {
        CurrentCanCreateDirectory = false;
        CurrentCanUpload = false;
        CurrentCanRename = false;
        CurrentCanDelete = false;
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
        ResetDirectoryCapabilities();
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
        OnPropertyChanged(nameof(HasSelectedEntry));
        OnPropertyChanged(nameof(SelectedIsRegularFile));
        OnPropertyChanged(nameof(CanOpenSelected));
        OnPropertyChanged(nameof(CanUpload));
        OnPropertyChanged(nameof(CanDownload));
        OnPropertyChanged(nameof(CanCreateDirectory));
        OnPropertyChanged(nameof(CanRename));
        OnPropertyChanged(nameof(CanDelete));
        RefreshCommand.NotifyCanExecuteChanged();
        NavigateUpCommand.NotifyCanExecuteChanged();
        OpenSelectedCommand.NotifyCanExecuteChanged();
        UploadFileCommand.NotifyCanExecuteChanged();
        DownloadSelectedCommand.NotifyCanExecuteChanged();
        BeginCreateFolderCommand.NotifyCanExecuteChanged();
        BeginRenameCommand.NotifyCanExecuteChanged();
        DeleteSelectedCommand.NotifyCanExecuteChanged();
    }
}
