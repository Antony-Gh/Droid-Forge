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
using DroidForge.Desktop.Converters;
using DroidForge.Desktop.Localization;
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
    private readonly IRemoteFilePreviewService? _previewService;
    private readonly IHostFileOpener? _hostFileOpener;
    private readonly IImageThumbnailDecoder? _thumbnailDecoder;
    private readonly IClipboardService? _clipboardService;
    private readonly IRootAccessService? _rootAccessService;

    private readonly ConcurrentDictionary<Guid, string> _trackedJobNames = new();
    private readonly ConcurrentDictionary<(string Serial, string SourcePath), string> _pendingDownloadNames = new();
    private readonly List<RemoteFileItemViewModel> _allDirectoryEntries = [];

    private CancellationTokenSource? _activeLoadCts;
    private CancellationTokenSource? _activeOperationCts;
    private CancellationTokenSource? _activeThumbnailCts;
    private long _loadGeneration;
    private string? _activeDeviceSerial;
    private DeviceStatus? _lastObservedStatus;
    private DeviceMode? _lastObservedMode;
    private DeviceEngine? _lastObservedEngine;
    private bool _lastAdvancedMode;
    private bool _hasAttemptedLoadForDevice;
    private bool _isSyncingSelection;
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
    private bool _isRootVerified;

    [ObservableProperty]
    private bool _isRootBrowserActive;

    [ObservableProperty]
    private bool _isRootWriteEnabled;

    public bool CanToggleRootBrowser => IsDeviceBrowsable && !IsBusy && _rootAccessService is not null && IsRootVerified && IsAdvancedMode;

    public bool CanToggleRootWrite => IsRootBrowserActive && CanToggleRootBrowser;

    public string RootBrowserButtonLabel => IsRootBrowserActive ? "Root Browser: ON" : "Root Browser";

    public string RootWriteButtonLabel => IsRootWriteEnabled ? "Root Writes: ON" : "Root Read-Only";

    partial void OnIsRootBrowserActiveChanged(bool value)
    {
        if (!value)
        {
            IsRootWriteEnabled = false;
        }
        OnPropertyChanged(nameof(RootBrowserButtonLabel));
        OnPropertyChanged(nameof(CanToggleRootWrite));
        NotifyComputedStateChanged();
    }

    partial void OnIsRootWriteEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(RootWriteButtonLabel));
        NotifyComputedStateChanged();
    }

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

    [ObservableProperty]
    private string _searchQuery = string.Empty;

    [ObservableProperty]
    private FileSortColumn _sortColumn = FileSortColumn.Name;

    [ObservableProperty]
    private bool _sortAscending = true;

    [ObservableProperty]
    private bool _isRootsPaneExpanded;

    [ObservableProperty]
    private bool _isSelectionMode;

    [ObservableProperty]
    private bool _isEnlarged;

    public double RootsPaneWidth => IsRootsPaneExpanded ? 248 : 62;

    public string RootsPaneToggleToolTip => IsRootsPaneExpanded
        ? "Minimize Storage Roots panel"
        : "Expand Storage Roots panel";

    public string EnlargeButtonLabel => IsEnlarged ? "Restore" : "Enlarge";

    public string EnlargeButtonToolTip => IsEnlarged
        ? "Restore normal window layout (F11 / Esc)"
        : "Enlarge File Manager to fill the window (F11)";

    public double ThumbnailTileSize => IsEnlarged ? 42 : 32;

    public double ThumbnailIconSize => IsEnlarged ? 20 : 16;

    public bool ShowSelectionActionBar => IsSelectionMode;

    public bool CanClearOrExitSelection => HasSelection || IsSelectionMode;

    public string SelectionBarHeadline => HasSelection
        ? SelectionSummaryText
        : "Selection mode — click folders or files to choose";

    partial void OnIsRootsPaneExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(RootsPaneWidth));
        OnPropertyChanged(nameof(RootsPaneToggleToolTip));
    }

    partial void OnIsSelectionModeChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowSelectionActionBar));
        OnPropertyChanged(nameof(CanClearOrExitSelection));
        OnPropertyChanged(nameof(SelectionBarHeadline));
        ClearSelectionCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsEnlargedChanged(bool value)
    {
        if (_workspace.IsFocusMode != value)
        {
            _workspace.IsFocusMode = value;
        }

        if (value && IsRootsPaneExpanded)
        {
            IsRootsPaneExpanded = false;
        }

        OnPropertyChanged(nameof(EnlargeButtonLabel));
        OnPropertyChanged(nameof(EnlargeButtonToolTip));
        OnPropertyChanged(nameof(ThumbnailTileSize));
        OnPropertyChanged(nameof(ThumbnailIconSize));
        NotifyExplorerStateChanged();
    }

    [RelayCommand]
    public void ToggleRootsPane() => IsRootsPaneExpanded = !IsRootsPaneExpanded;

    [RelayCommand]
    public void ToggleEnlarge() => IsEnlarged = !IsEnlarged;

    [RelayCommand]
    public void ToggleSelectionMode()
    {
        if (IsSelectionMode)
        {
            ClearSelection();
        }
        else if (CanSelectAll)
        {
            IsSelectionMode = true;
        }
    }

    /// <summary>Enters animated checkbox selection mode (e.g. via long-click on a file or folder).</summary>
    public void EnterSelectionMode(RemoteFileItemViewModel? initialItem = null)
    {
        if (!IsDeviceBrowsable || IsBusy)
        {
            return;
        }

        IsSelectionMode = true;
        if (initialItem is not null && Entries.Contains(initialItem))
        {
            if (!SelectedEntries.Contains(initialItem))
            {
                var next = SelectedEntries.ToList();
                next.Add(initialItem);
                SetSelection(next);
            }
        }
    }

    public FileManagerViewModel(
        IFileManagerService fileManagerService,
        ITransferQueueService transferQueueService,
        IDeviceRegistry deviceRegistry,
        IWorkspaceContext workspace,
        IHostFilePicker hostFilePicker,
        IUiDispatcher dispatcher,
        TransferQueueViewModel? transferQueueViewModel = null,
        IRemoteFilePreviewService? previewService = null,
        IHostFileOpener? hostFileOpener = null,
        IImageThumbnailDecoder? thumbnailDecoder = null,
        IClipboardService? clipboardService = null,
        IRootAccessService? rootAccessService = null)
    {
        _fileManagerService = fileManagerService ?? throw new ArgumentNullException(nameof(fileManagerService));
        _transferQueueService = transferQueueService ?? throw new ArgumentNullException(nameof(transferQueueService));
        _deviceRegistry = deviceRegistry ?? throw new ArgumentNullException(nameof(deviceRegistry));
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _hostFilePicker = hostFilePicker ?? throw new ArgumentNullException(nameof(hostFilePicker));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _previewService = previewService;
        _hostFileOpener = hostFileOpener;
        _thumbnailDecoder = thumbnailDecoder;
        _clipboardService = clipboardService;
        _rootAccessService = rootAccessService;

        TransferQueue = transferQueueViewModel
            ?? new TransferQueueViewModel(_transferQueueService, _deviceRegistry, _workspace, _dispatcher);

        ConflictPolicies = BuildConflictPolicies();
        _selectedConflictPolicyOption = ConflictPolicies[0];

        _isAdvancedMode = _workspace.IsAdvancedMode;
        _lastAdvancedMode = _isAdvancedMode;
        _isEnlarged = _workspace.IsFocusMode;

        _deviceRegistry.StateChanged += OnRegistryStateChanged;
        _workspace.ModeChanged += OnWorkspaceModeChanged;
        _workspace.PrivacyChanged += OnWorkspacePrivacyChanged;
        _workspace.SectionChanged += OnWorkspaceSectionChanged;
        _workspace.FocusModeChanged += OnWorkspaceFocusModeChanged;
        _transferQueueService.JobUpdated += OnTransferJobUpdated;
        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
        if (_rootAccessService is not null)
        {
            _rootAccessService.CapabilitiesChanged += OnRootCapabilitiesChanged;
        }

        SynchronizeDeviceContext(triggerLoadIfActive: _workspace.CurrentSection == NavigationSectionId.FileManager);
    }

    public ObservableCollection<StorageRootItemViewModel> StorageRoots { get; } = [];

    public ObservableCollection<BreadcrumbSegmentViewModel> Breadcrumbs { get; } = [];

    public ObservableCollection<RemoteFileItemViewModel> Entries { get; } = [];

    public ObservableCollection<RemoteFileItemViewModel> SelectedEntries { get; } = [];

    public TransferQueueViewModel TransferQueue { get; }

    public IReadOnlyList<ConflictPolicyOption> ConflictPolicies { get; private set; }

    public TransferConflictPolicy SelectedConflictPolicy => SelectedConflictPolicyOption.Policy;

    public bool IsBusy => IsLoadingRoots || IsLoadingDirectory;

    public bool HasStorageRoots => StorageRoots.Count > 0;

    public bool HasEntries => Entries.Count > 0;

    public int TotalDirectoryEntryCount => _allDirectoryEntries.Count;

    public bool HasSearchQuery => !string.IsNullOrWhiteSpace(SearchQuery);

    public bool IsFilteredEmpty =>
        IsDeviceBrowsable
        && HasLoadedDirectory
        && !IsBusy
        && !HasError
        && !IsAccessRestricted
        && HasSearchQuery
        && _allDirectoryEntries.Count > 0
        && Entries.Count == 0;

    public bool IsHiddenOnlyEmpty =>
        IsDeviceBrowsable
        && HasLoadedDirectory
        && !IsBusy
        && !HasError
        && !IsAccessRestricted
        && !ShowHiddenFiles
        && !HasSearchQuery
        && _allDirectoryEntries.Count > 0
        && Entries.Count == 0;

    public bool HasRestrictionNotice => !string.IsNullOrWhiteSpace(RestrictionNotice);

    public bool HasMountSummary => !string.IsNullOrWhiteSpace(CurrentMountSummary);

    public bool IsInlineEditorOpen => IsCreatingFolder || IsCreatingFile || IsRenamingItem;

    public bool HasOperationFeedback => !string.IsNullOrWhiteSpace(OperationFeedback);

    public bool IsOperationFeedbackInfo => HasOperationFeedback && !IsOperationFeedbackWarning && !IsOperationFeedbackError && !IsOperationFeedbackSuccess;

    public bool HasPartialUploadNotice => !string.IsNullOrWhiteSpace(PartialUploadNotice);

    public bool IsEmptyDirectory =>
        IsDeviceBrowsable
        && HasLoadedDirectory
        && !IsBusy
        && !HasError
        && !IsAccessRestricted
        && _allDirectoryEntries.Count == 0;

    public bool CanRefresh => IsDeviceBrowsable && !IsBusy;

    public bool CanNavigateUp => IsDeviceBrowsable && !IsBusy && CurrentPath is { IsRoot: false };

    public int SelectedCount => SelectedEntries.Count;

    public bool HasSelectedEntry => SelectedEntries.Count > 0;

    public bool HasSelection => SelectedEntries.Count > 0;

    public bool HasMultipleSelected => SelectedEntries.Count > 1;

    public bool HasSingleSelected => SelectedEntries.Count == 1;

    public int SelectedFileCount => SelectedEntries.Count(e => e.IsRegularFile);

    public int SelectedFolderCount => SelectedEntries.Count(e => e.IsDirectory);

    public int SelectedDownloadableCount => SelectedEntries.Count(e => e.IsRegularFile || e.IsDirectory || e.IsSymlink);

    public bool SelectedIsRegularFile => SelectedFileCount > 0;

    public bool HasDownloadableSelection => SelectedDownloadableCount > 0;

    public bool AllVisibleSelected => Entries.Count > 0 && Entries.All(e => e.IsSelected);

    public bool CanSelectAll => IsDeviceBrowsable && !IsBusy && Entries.Count > 0;

    public string SelectionSummaryText
    {
        get
        {
            if (SelectedEntries.Count == 0)
            {
                return string.Empty;
            }

            var files = 0;
            var folders = 0;
            var links = 0;
            long totalFileBytes = 0;
            foreach (var item in SelectedEntries)
            {
                if (item.IsRegularFile)
                {
                    files++;
                    totalFileBytes += item.SizeBytes;
                }
                else if (item.IsDirectory)
                {
                    folders++;
                }
                else
                {
                    links++;
                }
            }

            var parts = new List<string>(3);
            if (files > 0)
            {
                parts.Add(files == 1 ? "1 file" : $"{files} files");
            }

            if (folders > 0)
            {
                parts.Add(folders == 1 ? "1 folder" : $"{folders} folders");
            }

            if (links > 0)
            {
                parts.Add(links == 1 ? "1 link" : $"{links} links");
            }

            var detail = string.Join(", ", parts);
            if (files > 0)
            {
                detail = $"{detail} • {DisplayFormatters.FormatBytes(totalFileBytes)}";
            }

            return $"{SelectedEntries.Count} selected ({detail})";
        }
    }

    public string NameSortGlyph => SortColumn == FileSortColumn.Name ? (SortAscending ? "▲" : "▼") : string.Empty;

    public string TypeSortGlyph => SortColumn == FileSortColumn.Type ? (SortAscending ? "▲" : "▼") : string.Empty;

    public string SizeSortGlyph => SortColumn == FileSortColumn.Size ? (SortAscending ? "▲" : "▼") : string.Empty;

    public string ModifiedSortGlyph => SortColumn == FileSortColumn.Modified ? (SortAscending ? "▲" : "▼") : string.Empty;

    public bool CanOpenSelected => IsDeviceBrowsable
        && !IsBusy
        && !IsOperationRunning
        && SelectedEntries.Count == 1
        && SelectedEntry is { } entry
        && (entry.CanOpenInBrowser || (entry.IsRegularFile && _previewService is not null && _hostFileOpener is not null));

    public string OpenSelectedLabel => SelectedEntry is { IsRegularFile: true } ? "Open File" : "Open Folder";

    public bool CanUpload => IsDeviceBrowsable && !IsBusy && !IsOperationRunning && CurrentPath is not null && CurrentCanUpload;

    public bool CanDownload => IsDeviceBrowsable && !IsBusy && !IsOperationRunning && SelectedDownloadableCount > 0;

    public bool CanCreateDirectory => IsDeviceBrowsable && !IsBusy && !IsOperationRunning && CurrentPath is not null && CurrentCanCreateDirectory;

    public bool CanRename => IsDeviceBrowsable && !IsBusy && !IsOperationRunning && SelectedEntries.Count == 1 && SelectedEntry is not null && CurrentCanRename;

    public bool CanDelete => IsDeviceBrowsable && !IsBusy && !IsOperationRunning && SelectedEntries.Count > 0 && CurrentCanDelete;

    public string DownloadButtonLabel => SelectedDownloadableCount switch
    {
        > 1 => $"Download {SelectedDownloadableCount} Items...",
        1 when SelectedEntries.Count == 1 && SelectedEntry is { IsDirectory: true } => "Download Folder...",
        1 when SelectedEntries.Count > 1 => "Download 1 Item...",
        _ => "Download...",
    };

    public string DownloadToolTip
    {
        get
        {
            if (!IsDeviceBrowsable)
            {
                return "Connect an authorized Android device in System mode to download.";
            }

            if (IsBusy || IsOperationRunning)
            {
                return "Wait for the current file operation or directory load to finish.";
            }

            if (SelectedEntries.Count == 0)
            {
                return "Select one or more files or folders (including hidden folders like .AME) to download to your PC.";
            }

            if (SelectedDownloadableCount == 0)
            {
                return "Selected device entry type (special socket/FIFO/device node) cannot be downloaded.";
            }

            return SelectedDownloadableCount == 1 && SelectedEntry is { IsDirectory: true }
                ? $"Download folder '{SelectedEntry.Name}' and its contents to your PC."
                : "Download selected file(s) or folder(s) from the device to your PC.";
        }
    }

    public string DeleteButtonLabel => SelectedEntries.Count switch
    {
        > 1 => $"Delete {SelectedEntries.Count} Items...",
        1 => SelectedEntry switch
        {
            { IsDirectory: true } => "Delete Folder...",
            { IsRegularFile: true } => "Delete File...",
            { IsSymlink: true } => "Delete Link...",
            _ => "Delete...",
        },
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
        if (!_isSyncingSelection)
        {
            if (value is null)
            {
                if (SelectedEntries.Count <= 1)
                {
                    SetSelection([]);
                }
            }
            else if (SelectedEntries.Count != 1 || !ReferenceEquals(SelectedEntries[0], value))
            {
                SetSelection([value]);
            }
        }

        NotifySelectionStateChanged();
        NotifyComputedStateChanged();
    }

    partial void OnSearchQueryChanged(string value)
    {
        OnPropertyChanged(nameof(HasSearchQuery));
        ApplyFilterAndSort(preserveSelection: true);
    }

    partial void OnSortColumnChanged(FileSortColumn value)
    {
        NotifySortGlyphsChanged();
        ApplyFilterAndSort(preserveSelection: true);
    }

    partial void OnSortAscendingChanged(bool value)
    {
        NotifySortGlyphsChanged();
        ApplyFilterAndSort(preserveSelection: true);
    }

    /// <summary>Synchronizes the full multi-selection set (used by ListBox multi-select, checkboxes, and batch commands).</summary>
    public void SetSelection(IEnumerable<RemoteFileItemViewModel> items)
    {
        ArgumentNullException.ThrowIfNull(items);

        var distinct = new List<RemoteFileItemViewModel>();
        var seen = new HashSet<RemoteFileItemViewModel>();
        foreach (var item in items)
        {
            if (item is not null && Entries.Contains(item) && seen.Add(item))
            {
                distinct.Add(item);
            }
        }

        _isSyncingSelection = true;
        try
        {
            SelectedEntries.Clear();
            foreach (var item in distinct)
            {
                SelectedEntries.Add(item);
            }

            foreach (var entry in _allDirectoryEntries)
            {
                entry.IsSelected = seen.Contains(entry);
            }

            SelectedEntry = distinct.Count > 0 ? distinct[0] : null;
        }
        finally
        {
            _isSyncingSelection = false;
        }

        NotifySelectionStateChanged();
        NotifyComputedStateChanged();
    }

    /// <summary>Toggles selection for a single file/folder item without clearing other selected items.</summary>
    public void ToggleEntrySelection(RemoteFileItemViewModel? item)
    {
        if (item is null || !Entries.Contains(item))
        {
            return;
        }

        var next = SelectedEntries.ToList();
        if (!next.Remove(item))
        {
            IsSelectionMode = true;
            next.Add(item);
        }

        SetSelection(next);
        if (next.Count == 0)
        {
            IsSelectionMode = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanSelectAll))]
    public void SelectAll()
    {
        if (!CanSelectAll)
        {
            return;
        }

        IsSelectionMode = true;
        SetSelection(Entries);
    }

    [RelayCommand(CanExecute = nameof(CanClearOrExitSelection))]
    public void ClearSelection()
    {
        SetSelection([]);
        IsSelectionMode = false;
    }

    [RelayCommand(CanExecute = nameof(CanSelectAll))]
    public void ToggleSelectAll()
    {
        if (AllVisibleSelected)
        {
            ClearSelection();
        }
        else
        {
            SelectAll();
        }
    }

    [RelayCommand]
    public void ClearSearch() => SearchQuery = string.Empty;

    [RelayCommand]
    public void SortBy(string? columnName)
    {
        if (!Enum.TryParse<FileSortColumn>(columnName, ignoreCase: true, out var column))
        {
            return;
        }

        if (SortColumn == column)
        {
            SortAscending = !SortAscending;
        }
        else
        {
            SortColumn = column;
            SortAscending = column != FileSortColumn.Modified && column != FileSortColumn.Size;
        }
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
    public Task LoadStorageRootsAsync() => LoadStorageRootsCoreAsync(preserveCurrentPath: false);

    private async Task LoadStorageRootsCoreAsync(bool preserveCurrentPath)
    {
        var targetSerial = _activeDeviceSerial;
        if (!IsDeviceBrowsable || string.IsNullOrWhiteSpace(targetSerial))
        {
            return;
        }

        CloseInlineEditor();
        var (generation, token) = BeginNewLoad();
        var preservedPath = preserveCurrentPath ? CurrentPath : null;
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

            RemotePath? pathToLoad = null;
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

                StorageRootItemViewModel? preferredRoot = null;
                if (preservedPath is { } cp)
                {
                    preferredRoot = StorageRoots
                        .Where(r => cp.Value.Equals(r.Path.Value, StringComparison.Ordinal)
                                    || cp.Value.StartsWith(r.Path.Value.TrimEnd('/') + "/", StringComparison.Ordinal)
                                    || r.Path.Value == "/")
                        .OrderByDescending(r => r.Path.Value.Length)
                        .FirstOrDefault();

                    if (preferredRoot is not null)
                    {
                        pathToLoad = cp;
                    }
                }

                preferredRoot ??= StorageRoots.FirstOrDefault(r => CurrentPath is { } cur && r.Path == cur)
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
                pathToLoad ??= preferredRoot.Path;
            }).ConfigureAwait(false);

            if (pathToLoad is { } loadTarget && IsCurrentLoadValid(generation, targetSerial, token))
            {
                await LoadDirectoryCoreAsync(targetSerial, loadTarget, generation, token).ConfigureAwait(false);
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
        if (item is null || !IsDeviceBrowsable || string.IsNullOrWhiteSpace(_activeDeviceSerial))
        {
            return;
        }

        if (item.CanOpenInBrowser)
        {
            if (!RemotePath.TryCreate(item.FullPath, out var targetPath))
            {
                HasError = true;
                ErrorMessage = $"Cannot open invalid remote path '{item.FullPath}'.";
                return;
            }

            CloseInlineEditor();
            IsSelectionMode = false;
            await LoadDirectoryInternalAsync(_activeDeviceSerial, targetPath.Value).ConfigureAwait(true);
            return;
        }

        if (item.IsRegularFile)
        {
            await OpenRegularFileInternalAsync(item).ConfigureAwait(true);
        }
    }

    private async Task OpenRegularFileInternalAsync(RemoteFileItemViewModel item)
    {
        if (_previewService is null || _hostFileOpener is null)
        {
            SetOperationFeedback("Direct file opening is unavailable in this host environment.", isWarning: true, isError: false, isSuccess: false);
            return;
        }

        var capturedSerial = _activeDeviceSerial;
        var capturedDirectory = CurrentPath;
        if (string.IsNullOrWhiteSpace(capturedSerial) || capturedDirectory is null || IsOperationRunning)
        {
            return;
        }

        if (!RemotePath.TryCreate(item.FullPath, out var remotePath))
        {
            SetOperationFeedback($"Cannot open invalid remote path '{item.FullPath}'.", isWarning: false, isError: true, isSuccess: false);
            return;
        }

        CloseInlineEditor();
        var opToken = BeginOperation();
        try
        {
            SetOperationFeedback($"Opening '{item.Name}'...", isWarning: false, isError: false, isSuccess: false);
            var staged = await _previewService.StageFileForOpenAsync(capturedSerial, remotePath.Value, opToken).ConfigureAwait(true);
            if (!staged.IsSuccess)
            {
                var isCancelled = staged.Error.Code == ErrorCode.Cancelled;
                SetOperationFeedback(
                    isCancelled ? $"Opening '{item.Name}' cancelled." : $"Could not open '{item.Name}': {staged.Error.Message}",
                    isWarning: isCancelled,
                    isError: !isCancelled,
                    isSuccess: false);
                return;
            }

            if (!TryValidateCapturedTarget(capturedSerial, capturedDirectory, out var staleError))
            {
                SetOperationFeedback(staleError!, isWarning: true, isError: false, isSuccess: false);
                return;
            }

            var opened = await _hostFileOpener.OpenFileAsync(staged.Value, opToken).ConfigureAwait(true);
            if (!opened.IsSuccess)
            {
                SetOperationFeedback($"Could not launch viewer for '{item.Name}': {opened.Error.Message}", isWarning: false, isError: true, isSuccess: false);
                return;
            }

            SetOperationFeedback($"Opened '{item.Name}' from device cache.", isWarning: false, isError: false, isSuccess: true);
        }
        catch (OperationCanceledException)
        {
            SetOperationFeedback($"Opening '{item.Name}' cancelled.", isWarning: true, isError: false, isSuccess: false);
        }
        catch (Exception ex)
        {
            SetOperationFeedback($"Could not open '{item.Name}': {ex.Message}", isWarning: false, isError: true, isSuccess: false);
        }
        finally
        {
            EndOperation();
        }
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
            var pickedFiles = await _hostFilePicker.PickFilesForUploadAsync(
                $"Upload file(s) to {capturedDirectory.Value}",
                opToken).ConfigureAwait(true);

            var validFiles = pickedFiles
                .Where(f => !string.IsNullOrWhiteSpace(f))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (validFiles.Length == 0)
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

            var queuedJobs = new List<TransferJob>(validFiles.Length);
            var errors = new List<string>();

            foreach (var hostFile in validFiles)
            {
                opToken.ThrowIfCancellationRequested();
                var enqueueResult = await _transferQueueService.EnqueueUploadAsync(
                    capturedSerial,
                    hostFile,
                    capturedDirectory.Value,
                    conflictPolicy: capturedPolicy,
                    cancellationToken: opToken).ConfigureAwait(true);

                if (!enqueueResult.IsSuccess)
                {
                    errors.Add(enqueueResult.Error.Message);
                    continue;
                }

                var job = enqueueResult.Value;
                queuedJobs.Add(job);
                _trackedJobNames[job.Id] = Path.GetFileName(job.SourcePath);
            }

            if (queuedJobs.Count == 0)
            {
                var firstError = errors.FirstOrDefault() ?? "Upload could not be queued.";
                SetOperationFeedback($"Upload could not be queued: {firstError}", isWarning: false, isError: true, isSuccess: false);
                return;
            }

            PartialUploadNotice = string.Empty;

            // Never claim completion at enqueue time — report queued state honestly until TransferQueueService confirms Completed!
            if (queuedJobs.Count == 1 && errors.Count == 0)
            {
                var job = queuedJobs[0];
                var fileName = Path.GetFileName(job.SourcePath);
                SetOperationFeedback(
                    $"Upload queued: '{fileName}' → '{job.DestinationPath}' (Conflict policy: {capturedPolicy}).",
                    isWarning: false,
                    isError: false,
                    isSuccess: false);
            }
            else if (errors.Count == 0)
            {
                SetOperationFeedback(
                    $"Queued {queuedJobs.Count} files for upload → '{capturedDirectory.Value.Value}' (Conflict policy: {capturedPolicy}).",
                    isWarning: false,
                    isError: false,
                    isSuccess: false);
            }
            else
            {
                SetOperationFeedback(
                    $"Queued {queuedJobs.Count} of {validFiles.Length} files for upload ({errors.Count} rejected: {errors[0]}).",
                    isWarning: true,
                    isError: false,
                    isSuccess: false);
            }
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
        var capturedSelection = SelectedEntries.ToArray();
        var capturedPolicy = SelectedConflictPolicy;

        if (!CanDownload || string.IsNullOrWhiteSpace(capturedSerial) || capturedDirectory is null || capturedSelection.Length == 0)
        {
            return;
        }

        var downloadableEntries = capturedSelection.Where(e => e.IsRegularFile || e.IsDirectory || e.IsSymlink).ToArray();
        var skippedSpecial = capturedSelection.Length - downloadableEntries.Length;
        if (downloadableEntries.Length == 0)
        {
            SetOperationFeedback("Selected special device entry cannot be downloaded; select a regular file, folder, or symbolic link.", isWarning: true, isError: false, isSuccess: false);
            return;
        }

        var validatedSources = new List<RemotePath>(downloadableEntries.Length);
        foreach (var entry in downloadableEntries)
        {
            if (!RemotePath.TryCreate(entry.FullPath, out var remoteSource))
            {
                SetOperationFeedback($"Cannot download invalid remote path '{entry.FullPath}'.", isWarning: false, isError: true, isSuccess: false);
                return;
            }

            if (remoteSource.Value.IsRoot)
            {
                SetOperationFeedback("Cannot download the entire device root '/' directly.", isWarning: true, isError: false, isSuccess: false);
                return;
            }

            validatedSources.Add(remoteSource.Value);
        }

        CloseInlineEditor();
        var opToken = BeginOperation();
        try
        {
            var pickerTitle = downloadableEntries.Length == 1
                ? (downloadableEntries[0].IsDirectory
                    ? $"Download folder '{downloadableEntries[0].Name}' to PC folder"
                    : $"Download '{downloadableEntries[0].Name}' to folder")
                : $"Download {downloadableEntries.Length} selected items to folder";

            var destinationFolder = await _hostFilePicker.PickDestinationFolderAsync(
                pickerTitle,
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

            if (!LocalDestinationGuard.TryValidateRootDirectory(destinationFolder, out var validatedHostRoot, out var rootErr))
            {
                SetOperationFeedback($"Download could not be queued: {rootErr}", isWarning: false, isError: true, isSuccess: false);
                return;
            }

            var includesFolder = downloadableEntries.Any(e => e.IsDirectory || e.IsSymlink);
            if (includesFolder)
            {
                SetOperationFeedback("Scanning selected folder(s) for download...", isWarning: false, isError: false, isSuccess: false);
            }

            var planRes = await _fileManagerService.PlanDownloadAsync(capturedSerial, validatedSources, opToken).ConfigureAwait(true);
            if (!planRes.IsSuccess)
            {
                SetOperationFeedback($"Download preparation failed: {planRes.Error.Message}", isWarning: false, isError: true, isSuccess: false);
                return;
            }

            // Revalidate device/directory after async folder scan before mutating host directories or queuing jobs.
            if (!TryValidateCapturedTarget(capturedSerial, capturedDirectory, out staleError))
            {
                SetOperationFeedback(staleError!, isWarning: true, isError: false, isSuccess: false);
                return;
            }

            var plan = planRes.Value;
            if (plan.Directories.Count > 0)
            {
                var dirRes = await _transferQueueService.EnsureDownloadDirectoriesAsync(
                    validatedHostRoot,
                    plan.Directories.Select(d => d.RelativeSegments).ToArray(),
                    opToken).ConfigureAwait(true);
                if (!dirRes.IsSuccess)
                {
                    SetOperationFeedback($"Download could not create destination folder(s): {dirRes.Error.Message}", isWarning: false, isError: true, isSuccess: false);
                    return;
                }
            }

            if (plan.Files.Count == 0)
            {
                if (plan.Directories.Count > 0)
                {
                    var extraIssue = plan.Warnings.FirstOrDefault() ?? plan.SkippedReasons.FirstOrDefault();
                    if (extraIssue is not null)
                    {
                        SetOperationFeedback(
                            $"Created {plan.Directories.Count} folder(s) in '{validatedHostRoot}', with notices: {extraIssue}",
                            isWarning: true,
                            isError: false,
                            isSuccess: false);
                    }
                    else
                    {
                        var folderLabel = plan.Directories.Count == 1
                            ? $"'{plan.Directories[0].RelativeSegments[0]}'"
                            : $"{plan.Directories.Count} empty folder(s)";
                        SetOperationFeedback(
                            $"Downloaded {folderLabel} → '{validatedHostRoot}' (no files inside).",
                            isWarning: false,
                            isError: false,
                            isSuccess: true);
                    }
                }
                else
                {
                    var reason = plan.SkippedReasons.FirstOrDefault()
                        ?? plan.Warnings.FirstOrDefault()
                        ?? "No downloadable files or folders were found in the selection.";
                    SetOperationFeedback(reason, isWarning: true, isError: false, isSuccess: false);
                }

                return;
            }

            var queuedJobs = new List<(string Name, TransferJob Job)>(plan.Files.Count);
            var errors = new List<string>();

            foreach (var filePlan in plan.Files)
            {
                opToken.ThrowIfCancellationRequested();

                string targetDirForFile;
                string hostFileName;
                if (filePlan.RelativeSegments.Count <= 1)
                {
                    targetDirForFile = validatedHostRoot;
                    hostFileName = filePlan.RelativeSegments.Count == 1
                        ? filePlan.RelativeSegments[0]
                        : filePlan.RemoteSource.FileName;
                }
                else
                {
                    if (!LocalDestinationGuard.TryResolveContainedPath(validatedHostRoot, filePlan.RelativeSegments, out var resolvedFullFile, out var containErr))
                    {
                        errors.Add(containErr ?? $"Host destination path invalid for '{filePlan.RemoteSource.Value}'.");
                        continue;
                    }

                    targetDirForFile = Path.GetDirectoryName(resolvedFullFile)!;
                    hostFileName = Path.GetFileName(resolvedFullFile);
                }

                var displayName = string.Join('/', filePlan.RelativeSegments);
                _pendingDownloadNames[(capturedSerial, filePlan.RemoteSource.Value)] = displayName;

                var enqueueResult = await _transferQueueService.EnqueueDownloadAsync(
                    capturedSerial,
                    filePlan.RemoteSource,
                    targetDirForFile,
                    hostFileNameOverride: hostFileName,
                    conflictPolicy: capturedPolicy,
                    cancellationToken: opToken).ConfigureAwait(true);

                if (!enqueueResult.IsSuccess)
                {
                    _pendingDownloadNames.TryRemove((capturedSerial, filePlan.RemoteSource.Value), out _);
                    errors.Add(enqueueResult.Error.Message);
                    continue;
                }

                var job = enqueueResult.Value;
                queuedJobs.Add((displayName, job));
                _trackedJobNames[job.Id] = displayName;
            }

            if (queuedJobs.Count == 0)
            {
                var firstError = errors.FirstOrDefault() ?? "Download could not be queued.";
                SetOperationFeedback($"Download could not be queued: {firstError}", isWarning: false, isError: true, isSuccess: false);
                return;
            }

            var extraNotes = new List<string>();
            if (skippedSpecial > 0)
            {
                extraNotes.Add($"{skippedSpecial} unsupported special entry skipped");
            }

            if (plan.SkippedReasons.Count > 0)
            {
                extraNotes.Add($"{plan.SkippedReasons.Count} item(s) skipped ({plan.SkippedReasons[0]})");
            }

            if (plan.Warnings.Count > 0)
            {
                extraNotes.Add(plan.Warnings[0]);
            }

            var notesSuffix = extraNotes.Count > 0 ? $" ({string.Join("; ", extraNotes)})." : ".";
            var hasNotices = extraNotes.Count > 0;

            if (queuedJobs.Count == 1 && errors.Count == 0 && !hasNotices)
            {
                var (name, job) = queuedJobs[0];
                SetOperationFeedback(
                    $"Download queued: '{name}' → '{job.DestinationPath}' (Conflict policy: {capturedPolicy}).",
                    isWarning: false,
                    isError: false,
                    isSuccess: false);
            }
            else if (errors.Count == 0)
            {
                var folderPrefix = plan.Directories.Count > 0
                    ? $" across {plan.Directories.Count} folder(s)"
                    : string.Empty;
                SetOperationFeedback(
                    $"Queued {queuedJobs.Count} file(s){folderPrefix} for download → '{validatedHostRoot}' (Conflict policy: {capturedPolicy}){notesSuffix}",
                    isWarning: hasNotices,
                    isError: false,
                    isSuccess: false);
            }
            else
            {
                SetOperationFeedback(
                    $"Queued {queuedJobs.Count} of {plan.Files.Count} file(s) for download ({errors.Count} rejected: {errors[0]}){notesSuffix}",
                    isWarning: true,
                    isError: false,
                    isSuccess: false);
            }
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
        IsCreatingFile = false;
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
        IsCreatingFile = false;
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
        else if (IsCreatingFile)
        {
            await ExecuteCreateFileAsync().ConfigureAwait(true);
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
        var capturedEntries = SelectedEntries.ToArray();

        if (!CanDelete || string.IsNullOrWhiteSpace(capturedSerial) || capturedDirectory is null || capturedEntries.Length == 0)
        {
            return;
        }

        var targetPaths = new List<RemotePath>(capturedEntries.Length);
        foreach (var entry in capturedEntries)
        {
            if (!RemotePath.TryCreate(entry.FullPath, out var targetPath))
            {
                SetOperationFeedback($"Cannot delete invalid remote path '{entry.FullPath}'.", isWarning: false, isError: true, isSuccess: false);
                return;
            }

            targetPaths.Add(targetPath.Value);
        }

        var targetDescription = capturedEntries.Length == 1
            ? $"'{capturedEntries[0].Name}'"
            : $"{capturedEntries.Length} selected items";

        CloseInlineEditor();
        var opToken = BeginOperation();
        try
        {
            if (!TryValidateCapturedTarget(capturedSerial, capturedDirectory, out var staleError))
            {
                SetOperationFeedback(staleError!, isWarning: true, isError: false, isSuccess: false);
                return;
            }

            if (IsRootBrowserActive && IsRootWriteEnabled && _rootAccessService is not null)
            {
                var rootTargets = targetPaths
                    .Select(target =>
                    {
                        var isDir = capturedEntries.FirstOrDefault(e => string.Equals(e.FullPath, target.Value, StringComparison.Ordinal))?.IsDirectory == true;
                        return (target, isDir);
                    })
                    .ToArray();

                var rr = await _rootAccessService.RootDeleteBatchAsync(capturedSerial, rootTargets, _workspace.IsAdvancedMode, opToken).ConfigureAwait(true);
                if (!rr.IsSuccess)
                {
                    if (rr.Error.Code == ErrorCode.ConfirmationDeclined)
                    {
                        SetOperationFeedback($"Deletion cancelled — {targetDescription} {(capturedEntries.Length == 1 ? "was" : "were")} preserved.", isWarning: false, isError: false, isSuccess: false);
                        return;
                    }

                    SetOperationFeedback($"Root delete failed: {rr.Error.Message}", isWarning: false, isError: true, isSuccess: false);
                    return;
                }

                SetOperationFeedback($"Deleted {rr.Value} item(s) via Root Browser.", isWarning: false, isError: false, isSuccess: true);
                await RefreshIfStillViewingAsync(capturedSerial, capturedDirectory.Value).ConfigureAwait(true);
                return;
            }

            // Routed through FileManagerService -> OperationEngine + ModalConfirmationService (single confirmation covering all selected targets!).
            var (_, outcome) = await _fileManagerService.DeleteAsync(capturedSerial, targetPaths, opToken)
                .ConfigureAwait(true);

            if (!outcome.IsSuccess)
            {
                if (outcome.Error.Code == ErrorCode.ConfirmationDeclined)
                {
                    SetOperationFeedback($"Deletion cancelled — {targetDescription} {(capturedEntries.Length == 1 ? "was" : "were")} preserved.", isWarning: false, isError: false, isSuccess: false);
                    return;
                }

                if (outcome.Error.Code == ErrorCode.Cancelled)
                {
                    SetOperationFeedback($"Deletion of {targetDescription} was cancelled.", isWarning: true, isError: false, isSuccess: false);
                    return;
                }

                SetOperationFeedback($"Delete failed: {outcome.Error.Message}", isWarning: false, isError: true, isSuccess: false);
                return;
            }

            var successMessage = capturedEntries.Length == 1
                ? $"Deleted '{capturedEntries[0].Name}' from device."
                : $"Deleted {outcome.Value} item(s) from device.";
            SetOperationFeedback(successMessage, isWarning: false, isError: false, isSuccess: true);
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
        CancelFeedbackAutoDismiss();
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
        _workspace.FocusModeChanged -= OnWorkspaceFocusModeChanged;
        _transferQueueService.JobUpdated -= OnTransferJobUpdated;
        LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
        if (_rootAccessService is not null)
        {
            _rootAccessService.CapabilitiesChanged -= OnRootCapabilitiesChanged;
        }

        CancelFeedbackAutoDismiss();
        CancelAndDisposeActiveThumbnails();
        DisposeDirectoryThumbnails();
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
            if (IsRootBrowserActive && IsRootWriteEnabled && _rootAccessService is not null)
            {
                if (!RemotePath.TryCreate(
                        capturedDirectory!.Value.IsRoot ? $"/{folderName}" : $"{capturedDirectory.Value.Value}/{folderName}",
                        out var newRootDir)
                    || newRootDir is not { } validRootDir)
                {
                    SetOperationFeedback("Invalid folder name.", isWarning: false, isError: true, isSuccess: false);
                    return;
                }

                var rr = await _rootAccessService.RootCreateDirectoryAsync(capturedSerial!, validRootDir, _workspace.IsAdvancedMode, opToken).ConfigureAwait(true);
                if (!rr.IsSuccess)
                {
                    SetOperationFeedback(rr.Error.Message, isWarning: rr.Error.Code == ErrorCode.ConfirmationDeclined, isError: rr.Error.Code != ErrorCode.ConfirmationDeclined, isSuccess: false);
                    return;
                }

                CloseInlineEditor();
                SetOperationFeedback($"Created folder '{validRootDir.FileName}' via Root Browser.", isWarning: false, isError: false, isSuccess: true);
                await RefreshIfStillViewingAsync(capturedSerial!, capturedDirectory.Value).ConfigureAwait(true);
                return;
            }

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
            if (IsRootBrowserActive && IsRootWriteEnabled && _rootAccessService is not null)
            {
                var dstRaw = sourcePath.Value.Parent.IsRoot ? $"/{newName}" : $"{sourcePath.Value.Parent.Value}/{newName}";
                if (!RemotePath.TryCreate(dstRaw, out var dstPath) || dstPath is not { } validDst)
                {
                    SetOperationFeedback("Invalid destination name.", isWarning: false, isError: true, isSuccess: false);
                    return;
                }

                var rr = await _rootAccessService.RootRenameAsync(capturedSerial!, sourcePath.Value, validDst, _workspace.IsAdvancedMode, opToken).ConfigureAwait(true);
                if (!rr.IsSuccess)
                {
                    SetOperationFeedback(rr.Error.Message, isWarning: rr.Error.Code == ErrorCode.ConfirmationDeclined, isError: rr.Error.Code != ErrorCode.ConfirmationDeclined, isSuccess: false);
                    return;
                }

                CloseInlineEditor();
                SetOperationFeedback($"Renamed '{capturedEntry.Name}' to '{validDst.FileName}' via Root Browser.", isWarning: false, isError: false, isSuccess: true);
                await RefreshIfStillViewingAsync(capturedSerial!, capturedDirectory!.Value).ConfigureAwait(true);
                return;
            }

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
        if (_disposed)
        {
            return;
        }

        if (!_trackedJobNames.TryGetValue(job.Id, out var displayName))
        {
            if (job.Direction == TransferDirection.Download
                && _pendingDownloadNames.TryRemove((job.DeviceSerial, job.SourcePath), out var pendingName))
            {
                displayName = pendingName;
                _trackedJobNames[job.Id] = displayName;
            }
            else
            {
                return;
            }
        }
        else if (job.Direction == TransferDirection.Download)
        {
            _pendingDownloadNames.TryRemove((job.DeviceSerial, job.SourcePath), out _);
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
        IsCreatingFile = false;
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
        ScheduleFeedbackAutoDismiss(message);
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
            DroidForge.Core.Results.Result<DirectoryListingResult> result;
            if (IsRootBrowserActive && _rootAccessService is not null && IsRootVerified && _workspace.IsAdvancedMode)
            {
                var rootListRes = await _rootAccessService.ListRootDirectoryAsync(targetSerial, path, _workspace.IsAdvancedMode, token).ConfigureAwait(false);
                result = rootListRes.IsSuccess
                    ? DroidForge.Core.Results.Result<DirectoryListingResult>.Success(new DirectoryListingResult
                    {
                        Path = path,
                        Entries = rootListRes.Value,
                        Capability = new DirectoryCapabilityInfo
                        {
                            Path = path,
                            AccessState = IsRootWriteEnabled ? PathAccessState.Accessible : PathAccessState.ReadOnly,
                            CanBrowse = true,
                            CanCreateDirectory = IsRootWriteEnabled && !path.IsProtectedSystemRoot,
                            CanUpload = false,
                            CanRename = IsRootWriteEnabled && !path.IsProtectedSystemRoot,
                            CanDelete = IsRootWriteEnabled && !path.IsProtectedSystemRoot,
                            RestrictionNotice = IsRootWriteEnabled
                                ? "Root Write Mode active (confirmation required; protected system roots blocked)."
                                : "Root Read-Only browsing via su. Enable Root Writes for mkdir/rename/delete.",
                        },
                        UsedProtocolV2 = false,
                    })
                    : DroidForge.Core.Results.Result<DirectoryListingResult>.Failure(rootListRes.Error);
            }
            else
            {
                result = await _fileManagerService.ListDirectoryAsync(targetSerial, path, token).ConfigureAwait(false);
            }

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
                var previousPath = CurrentPath;
                var navigatedToDifferentDir = previousPath != listing.Path;
                CurrentPath = listing.Path;
                HasLoadedDirectory = true;
                RecordNavigationHistory(previousPath, listing.Path);

                ApplyCapability(listing.Capability);
                RebuildBreadcrumbs(listing.Path);
                UpdateSelectedRootForPath(listing.Path);

                CancelAndDisposeActiveThumbnails();
                DisposeDirectoryThumbnails();
                _allDirectoryEntries.Clear();
                foreach (var entry in listing.Entries)
                {
                    _allDirectoryEntries.Add(new RemoteFileItemViewModel(entry, OpenEntryAsync));
                }

                SyncCutVisualState();

                if (navigatedToDifferentDir)
                {
                    IsSelectionMode = false;
                }

                if (navigatedToDifferentDir && !string.IsNullOrEmpty(SearchQuery))
                {
                    SearchQuery = string.Empty;
                }
                else
                {
                    ApplyFilterAndSort(preserveSelection: false);
                }

                StatusSummary = listing.Capability.AccessState == PathAccessState.Restricted
                    ? $"Access restricted for {listing.Path.Value}"
                    : $"{_allDirectoryEntries.Count} item(s) • {(listing.UsedProtocolV2 ? "ADB Sync v2" : "ADB Sync v1")}";

                NotifyComputedStateChanged();
                StartThumbnailLoadingForCurrentEntries(targetSerial, generation);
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
            if (!IsAdvancedMode && (IsRootBrowserActive || IsRootWriteEnabled))
            {
                IsRootBrowserActive = false;
                IsRootWriteEnabled = false;
            }

            if (_lastAdvancedMode != IsAdvancedMode)
            {
                _lastAdvancedMode = IsAdvancedMode;
                if (IsDeviceBrowsable && _workspace.CurrentSection == NavigationSectionId.FileManager)
                {
                    _ = LoadStorageRootsCoreAsync(preserveCurrentPath: true);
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

    private static ConflictPolicyOption[] BuildConflictPolicies() =>
    [
        new(TransferConflictPolicy.Skip, Strings.FileMgrConflictSkipTitle, Strings.FileMgrConflictSkipDesc),
        new(TransferConflictPolicy.Rename, Strings.FileMgrConflictRenameTitle, Strings.FileMgrConflictRenameDesc),
        new(TransferConflictPolicy.OverwriteWithConfirmation, Strings.FileMgrConflictOverwriteTitle, Strings.FileMgrConflictOverwriteDesc),
    ];

    public bool IsRtl => _workspace.UiFlowDirection == Avalonia.Media.FlowDirection.RightToLeft;

    private void OnLanguageChanged(object? sender, EventArgs e)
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

            OnPropertyChanged(nameof(IsRtl));
            var currentPolicy = SelectedConflictPolicy;
            ConflictPolicies = BuildConflictPolicies();
            OnPropertyChanged(nameof(ConflictPolicies));
            SelectedConflictPolicyOption = ConflictPolicies.FirstOrDefault(p => p.Policy == currentPolicy)
                ?? ConflictPolicies[0];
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
        IsRootVerified = nextBrowsable
            && !string.IsNullOrWhiteSpace(nextSerial)
            && (_rootAccessService?.GetCachedCapabilities(nextSerial)?.IsRootGranted == true);

        if (deviceChanged)
        {
            IsRootBrowserActive = false;
            IsRootWriteEnabled = false;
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
                ClearBrowserStateForDeviceChange();
                _hasAttemptedLoadForDevice = false;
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
        SearchQuery = string.Empty;
        IsSelectionMode = false;
        ClearNavigationHistoryAndExplorerState();
        CancelAndDisposeActiveThumbnails();
        DisposeDirectoryThumbnails();
        _allDirectoryEntries.Clear();
        SelectedEntries.Clear();
        SelectedEntry = null;
        SelectedRoot = null;
        StorageRoots.Clear();
        Breadcrumbs.Clear();
        Entries.Clear();
        StatusSummary = HasSelectedDevice ? DeviceUnavailableMessage : "No device selected";
        NotifySelectionStateChanged();
        NotifyComputedStateChanged();
    }

    private void OnWorkspaceFocusModeChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        _dispatcher.Post(() =>
        {
            if (!_disposed && IsEnlarged != _workspace.IsFocusMode)
            {
                IsEnlarged = _workspace.IsFocusMode;
            }
        });
    }

    private void StartThumbnailLoadingForCurrentEntries(string targetSerial, long generation)
    {
        if (_previewService is null || _thumbnailDecoder is null || _disposed)
        {
            return;
        }

        var mediaItems = _allDirectoryEntries
            .Where(e => (e.IsImageFile && e.SizeBytes > 0 && e.SizeBytes <= RemoteFilePreviewService.MaxThumbnailSourceBytes)
                     || (e.IsVideoFile && e.SizeBytes > 0 && e.SizeBytes <= RemoteFilePreviewService.MaxVideoThumbnailSourceBytes))
            .Take(120)
            .ToArray();

        if (mediaItems.Length == 0)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _activeThumbnailCts, cts);
        if (prev is not null)
        {
            try { prev.Cancel(); } catch (ObjectDisposedException) { } finally { prev.Dispose(); }
        }

        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            foreach (var item in mediaItems)
            {
                if (_disposed || token.IsCancellationRequested || generation != Interlocked.Read(ref _loadGeneration))
                {
                    return;
                }

                if (!RemotePath.TryCreate(item.FullPath, out var remotePath))
                {
                    continue;
                }

                Avalonia.Media.IImage? decoded = null;
                if (item.IsImageFile)
                {
                    var bytesRes = await _previewService.GetImageThumbnailBytesAsync(
                        targetSerial,
                        remotePath.Value,
                        item.SizeBytes,
                        item.ModifiedAt,
                        token).ConfigureAwait(false);

                    if (!bytesRes.IsSuccess || token.IsCancellationRequested || generation != Interlocked.Read(ref _loadGeneration))
                    {
                        continue;
                    }

                    decoded = _thumbnailDecoder.DecodeThumbnail(bytesRes.Value, decodeWidth: 96);
                }
                else if (item.IsVideoFile)
                {
                    var videoRes = await _previewService.StageVideoForThumbnailAsync(
                        targetSerial,
                        remotePath.Value,
                        item.SizeBytes,
                        item.ModifiedAt,
                        token).ConfigureAwait(false);

                    if (!videoRes.IsSuccess || token.IsCancellationRequested || generation != Interlocked.Read(ref _loadGeneration))
                    {
                        continue;
                    }

                    decoded = _thumbnailDecoder.DecodeVideoThumbnail(videoRes.Value, decodeWidth: 120);
                }

                if (decoded is null)
                {
                    continue;
                }

                if (_disposed || token.IsCancellationRequested || generation != Interlocked.Read(ref _loadGeneration))
                {
                    if (decoded is IDisposable d)
                    {
                        d.Dispose();
                    }

                    return;
                }

                _dispatcher.Post(() =>
                {
                    if (_disposed || token.IsCancellationRequested || generation != Interlocked.Read(ref _loadGeneration))
                    {
                        if (decoded is IDisposable d)
                        {
                            d.Dispose();
                        }

                        return;
                    }

                    item.Thumbnail = decoded;
                });
            }
        }, token);
    }

    private void CancelAndDisposeActiveThumbnails()
    {
        var previous = Interlocked.Exchange(ref _activeThumbnailCts, null);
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

    private void DisposeDirectoryThumbnails()
    {
        foreach (var item in _allDirectoryEntries)
        {
            item.DisposeThumbnail();
        }
    }

    private void ApplyFilterAndSort(bool preserveSelection)
    {
        var previousSelectedPaths = preserveSelection
            ? SelectedEntries.Select(e => e.FullPath).ToHashSet(StringComparer.Ordinal)
            : null;

        var query = SearchQuery.Trim();
        IEnumerable<RemoteFileItemViewModel> filtered = ShowHiddenFiles
            ? _allDirectoryEntries
            : _allDirectoryEntries.Where(e => !e.IsHidden);
        if (!string.IsNullOrEmpty(query))
        {
            filtered = filtered.Where(e => e.Name.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        IOrderedEnumerable<RemoteFileItemViewModel> ordered = SortColumn switch
        {
            FileSortColumn.Type => SortAscending
                ? filtered.OrderBy(e => e.TypeLabel, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                : filtered.OrderByDescending(e => e.TypeLabel, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase),
            FileSortColumn.Size => SortAscending
                ? filtered.OrderByDescending(e => e.IsDirectory).ThenBy(e => e.SizeBytes).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                : filtered.OrderByDescending(e => e.IsDirectory).ThenByDescending(e => e.SizeBytes).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase),
            FileSortColumn.Modified => SortAscending
                ? filtered.OrderByDescending(e => e.IsDirectory).ThenBy(e => e.ModifiedAt ?? DateTimeOffset.MinValue).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                : filtered.OrderByDescending(e => e.IsDirectory).ThenByDescending(e => e.ModifiedAt ?? DateTimeOffset.MinValue).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase),
            _ => SortAscending
                ? filtered.OrderByDescending(e => e.IsDirectory).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                : filtered.OrderByDescending(e => e.IsDirectory).ThenByDescending(e => e.Name, StringComparer.OrdinalIgnoreCase),
        };

        var visible = ordered.ToArray();
        Entries.Clear();
        foreach (var item in visible)
        {
            Entries.Add(item);
        }

        if (previousSelectedPaths is { Count: > 0 })
        {
            SetSelection(visible.Where(i => previousSelectedPaths.Contains(i.FullPath)));
        }
        else
        {
            SetSelection([]);
        }
    }

    private void NotifySelectionStateChanged()
    {
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(HasSelectedEntry));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(HasMultipleSelected));
        OnPropertyChanged(nameof(HasSingleSelected));
        OnPropertyChanged(nameof(SelectedFileCount));
        OnPropertyChanged(nameof(SelectedFolderCount));
        OnPropertyChanged(nameof(SelectedDownloadableCount));
        OnPropertyChanged(nameof(SelectedIsRegularFile));
        OnPropertyChanged(nameof(HasDownloadableSelection));
        OnPropertyChanged(nameof(AllVisibleSelected));
        OnPropertyChanged(nameof(SelectionSummaryText));
        OnPropertyChanged(nameof(DownloadButtonLabel));
        OnPropertyChanged(nameof(DownloadToolTip));
        OnPropertyChanged(nameof(DeleteButtonLabel));
        OnPropertyChanged(nameof(OpenSelectedLabel));
        OnPropertyChanged(nameof(ShowSelectionActionBar));
        OnPropertyChanged(nameof(CanClearOrExitSelection));
        OnPropertyChanged(nameof(SelectionBarHeadline));
        NotifyExplorerStateChanged();
    }

    private void NotifySortGlyphsChanged()
    {
        OnPropertyChanged(nameof(NameSortGlyph));
        OnPropertyChanged(nameof(TypeSortGlyph));
        OnPropertyChanged(nameof(SizeSortGlyph));
        OnPropertyChanged(nameof(ModifiedSortGlyph));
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
        OnPropertyChanged(nameof(TotalDirectoryEntryCount));
        OnPropertyChanged(nameof(IsEmptyDirectory));
        OnPropertyChanged(nameof(IsFilteredEmpty));
        OnPropertyChanged(nameof(IsHiddenOnlyEmpty));
        OnPropertyChanged(nameof(CanRefresh));
        OnPropertyChanged(nameof(CanNavigateUp));
        OnPropertyChanged(nameof(CanSelectAll));
        OnPropertyChanged(nameof(AllVisibleSelected));
        OnPropertyChanged(nameof(HasSelectedEntry));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(HasMultipleSelected));
        OnPropertyChanged(nameof(HasSingleSelected));
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(SelectedFileCount));
        OnPropertyChanged(nameof(SelectedFolderCount));
        OnPropertyChanged(nameof(SelectedDownloadableCount));
        OnPropertyChanged(nameof(SelectedIsRegularFile));
        OnPropertyChanged(nameof(HasDownloadableSelection));
        OnPropertyChanged(nameof(SelectionSummaryText));
        OnPropertyChanged(nameof(DownloadButtonLabel));
        OnPropertyChanged(nameof(DownloadToolTip));
        OnPropertyChanged(nameof(DeleteButtonLabel));
        OnPropertyChanged(nameof(OpenSelectedLabel));
        OnPropertyChanged(nameof(ShowSelectionActionBar));
        OnPropertyChanged(nameof(CanClearOrExitSelection));
        OnPropertyChanged(nameof(SelectionBarHeadline));
        OnPropertyChanged(nameof(CanOpenSelected));
        OnPropertyChanged(nameof(CanUpload));
        OnPropertyChanged(nameof(CanDownload));
        OnPropertyChanged(nameof(CanCreateDirectory));
        OnPropertyChanged(nameof(CanRename));
        OnPropertyChanged(nameof(CanDelete));
        RefreshCommand.NotifyCanExecuteChanged();
        NavigateUpCommand.NotifyCanExecuteChanged();
        SelectAllCommand.NotifyCanExecuteChanged();
        ClearSelectionCommand.NotifyCanExecuteChanged();
        ToggleSelectAllCommand.NotifyCanExecuteChanged();
        OpenSelectedCommand.NotifyCanExecuteChanged();
        UploadFileCommand.NotifyCanExecuteChanged();
        DownloadSelectedCommand.NotifyCanExecuteChanged();
        BeginCreateFolderCommand.NotifyCanExecuteChanged();
        BeginRenameCommand.NotifyCanExecuteChanged();
        DeleteSelectedCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanToggleRootBrowser));
        OnPropertyChanged(nameof(CanToggleRootWrite));
        ToggleRootBrowserCommand.NotifyCanExecuteChanged();
        ToggleRootWriteCommand.NotifyCanExecuteChanged();
        NotifyExplorerStateChanged();
    }

    [RelayCommand(CanExecute = nameof(CanToggleRootBrowser))]
    public async Task ToggleRootBrowserAsync()
    {
        if (!CanToggleRootBrowser) return;
        IsRootBrowserActive = !IsRootBrowserActive;
        var targetPath = IsRootBrowserActive ? RemotePath.Root : (CurrentPath ?? RemotePath.Create("/storage/emulated/0"));
        if (!IsRootBrowserActive && targetPath.Value.StartsWith("/data", StringComparison.Ordinal))
        {
            targetPath = RemotePath.Create("/storage/emulated/0");
        }
        await NavigateToPathAsync(targetPath).ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(CanToggleRootWrite))]
    public async Task ToggleRootWriteAsync()
    {
        if (!CanToggleRootWrite) return;
        IsRootWriteEnabled = !IsRootWriteEnabled;
        if (CurrentPath is { } p)
        {
            await NavigateToPathAsync(p).ConfigureAwait(true);
        }
    }

    private void OnRootCapabilitiesChanged(object? sender, RootCapabilities caps)
    {
        if (string.Equals(caps.DeviceSerial, _activeDeviceSerial, StringComparison.Ordinal))
        {
            _dispatcher.Post(() =>
            {
                IsRootVerified = caps.IsRootGranted;
                if (!caps.IsRootGranted)
                {
                    IsRootBrowserActive = false;
                    IsRootWriteEnabled = false;
                }
                NotifyComputedStateChanged();
            });
        }
    }
}
