using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DroidForge.Core.Enums;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Desktop.ViewModels;

/// <summary>
/// Windows File Explorer &amp; ADB Explorer capabilities for <see cref="FileManagerViewModel"/>:
/// Back/Forward navigation history, editable address bar, New File, Cut/Copy/Paste clipboard,
/// Copy Path, interactive Drag-and-Drop Copy/Move dialog, Host→Device drop upload,
/// Details vs. Large Icons Grid view, Show Hidden Files toggle, Properties Inspector pane,
/// and 4-second auto-dismissing feedback toasts.
/// </summary>
public sealed partial class FileManagerViewModel
{
    private readonly Stack<RemotePath> _backHistory = new();
    private readonly Stack<RemotePath> _forwardHistory = new();
    private bool _isNavigatingHistory;

    private CancellationTokenSource? _feedbackAutoDismissCts;

    // On-device Cut/Copy clipboard state
    private string? _clipboardDeviceSerial;
    private RemotePath[] _clipboardPaths = [];
    private bool _clipboardIsCut;

    // Pending Drag-and-Drop Copy/Move dialog state
    private string? _pendingDropSerial;
    private RemotePath[] _pendingDropSources = [];
    private RemotePath? _pendingDropTargetDirectory;

    /// <summary>Auto-dismiss timeout for File Manager operation feedback toasts (defaults to 4 seconds).</summary>
    public TimeSpan FeedbackAutoDismissDelay { get; set; } = TimeSpan.FromSeconds(4);

    [ObservableProperty]
    private bool _isCreatingFile;

    [ObservableProperty]
    private bool _isEditingAddressBar;

    [ObservableProperty]
    private string _addressBarInput = string.Empty;

    [ObservableProperty]
    private bool _isGridView;

    [ObservableProperty]
    private bool _showHiddenFiles = true;

    [ObservableProperty]
    private bool _isDetailsPaneOpen;

    [ObservableProperty]
    private bool _isDragDropChoiceOpen;

    [ObservableProperty]
    private string _dragDropChoiceTitle = "Copy or Move Items?";

    [ObservableProperty]
    private string _dragDropChoiceMessage = string.Empty;

    [ObservableProperty]
    private string _dragDropTargetPathDisplay = string.Empty;

    public ObservableCollection<string> DragDropSourcePreview { get; } = [];

    public bool CanNavigateBack => IsDeviceBrowsable && !IsBusy && _backHistory.Count > 0;

    public bool CanNavigateForward => IsDeviceBrowsable && !IsBusy && _forwardHistory.Count > 0;

    public bool HasClipboardItems =>
        _clipboardPaths.Length > 0
        && string.Equals(_clipboardDeviceSerial, _activeDeviceSerial, StringComparison.Ordinal);

    public bool CanCutOrCopy => IsDeviceBrowsable && !IsBusy && !IsOperationRunning && SelectedEntries.Count > 0;

    public bool CanPaste => IsDeviceBrowsable
        && !IsBusy
        && !IsOperationRunning
        && CurrentPath is not null
        && CurrentCanUpload
        && HasClipboardItems;

    public string ClipboardSummaryText => !HasClipboardItems
        ? string.Empty
        : $"{_clipboardPaths.Length} item{(_clipboardPaths.Length == 1 ? "" : "s")} ready to {(_clipboardIsCut ? "move" : "copy")}";

    public string ViewModeLabel => IsGridView ? "Details" : "Icons";

    public string ViewModeToolTip => IsGridView
        ? "Switch to tabular Details view"
        : "Switch to Large Icons / Thumbnail Grid view";

    public string HiddenFilesToolTip => ShowHiddenFiles
        ? "Hide dot-prefixed hidden files (Ctrl+H)"
        : "Show dot-prefixed hidden files (Ctrl+H)";

    public double GridCardWidth => IsEnlarged ? 162 : 138;

    public double GridCardHeight => IsEnlarged ? 156 : 134;

    public double GridThumbWidth => IsEnlarged ? 124 : 100;

    public double GridThumbHeight => IsEnlarged ? 94 : 76;

    public bool HasInspectorSingleItem => SelectedEntries.Count == 1 && SelectedEntry is not null;

    public RemoteFileItemViewModel? InspectorItem => SelectedEntries.Count == 1 ? SelectedEntry : null;

    public string InspectorHeaderTitle => SelectedEntries.Count switch
    {
        0 => CurrentPath?.FileName ?? "Directory",
        1 => SelectedEntry?.Name ?? "Item",
        _ => $"{SelectedEntries.Count} items selected",
    };

    public string InspectorSubtitle => SelectedEntries.Count switch
    {
        0 => CurrentPath?.Value ?? "No folder loaded",
        1 => SelectedEntry?.FullPath ?? string.Empty,
        _ => SelectionSummaryText,
    };

    partial void OnIsCreatingFileChanged(bool value) => OnPropertyChanged(nameof(IsInlineEditorOpen));

    partial void OnIsGridViewChanged(bool value)
    {
        OnPropertyChanged(nameof(ViewModeLabel));
        OnPropertyChanged(nameof(ViewModeToolTip));
    }

    partial void OnShowHiddenFilesChanged(bool value)
    {
        OnPropertyChanged(nameof(HiddenFilesToolTip));
        ApplyFilterAndSort(preserveSelection: true);
        NotifyComputedStateChanged();
    }

    // -------------------------------------------------------------------------
    // Navigation History (Back / Forward) & Editable Path Bar
    // -------------------------------------------------------------------------

    private void RecordNavigationHistory(RemotePath? previousPath, RemotePath newPath)
    {
        if (!_isNavigatingHistory && previousPath is { } prev && prev != newPath)
        {
            _backHistory.Push(prev);
            _forwardHistory.Clear();
        }

        NotifyExplorerStateChanged();
    }

    private void ClearNavigationHistoryAndExplorerState()
    {
        _backHistory.Clear();
        _forwardHistory.Clear();
        IsEditingAddressBar = false;
        AddressBarInput = string.Empty;
        CancelDragDropChoice();
        ClearClipboardInternal();
        NotifyExplorerStateChanged();
    }

    [RelayCommand(CanExecute = nameof(CanNavigateBack))]
    public async Task NavigateBackAsync()
    {
        if (!CanNavigateBack || string.IsNullOrWhiteSpace(_activeDeviceSerial) || _backHistory.Count == 0)
        {
            return;
        }

        var target = _backHistory.Pop();
        if (CurrentPath is { } current)
        {
            _forwardHistory.Push(current);
        }

        CloseInlineEditor();
        IsEditingAddressBar = false;
        _isNavigatingHistory = true;
        try
        {
            await LoadDirectoryInternalAsync(_activeDeviceSerial, target).ConfigureAwait(true);
        }
        finally
        {
            _isNavigatingHistory = false;
            NotifyExplorerStateChanged();
        }
    }

    [RelayCommand(CanExecute = nameof(CanNavigateForward))]
    public async Task NavigateForwardAsync()
    {
        if (!CanNavigateForward || string.IsNullOrWhiteSpace(_activeDeviceSerial) || _forwardHistory.Count == 0)
        {
            return;
        }

        var target = _forwardHistory.Pop();
        if (CurrentPath is { } current)
        {
            _backHistory.Push(current);
        }

        CloseInlineEditor();
        IsEditingAddressBar = false;
        _isNavigatingHistory = true;
        try
        {
            await LoadDirectoryInternalAsync(_activeDeviceSerial, target).ConfigureAwait(true);
        }
        finally
        {
            _isNavigatingHistory = false;
            NotifyExplorerStateChanged();
        }
    }

    [RelayCommand]
    public void BeginEditAddressBar()
    {
        if (!IsDeviceBrowsable || IsBusy)
        {
            return;
        }

        AddressBarInput = CurrentPath?.Value ?? "/storage/emulated/0";
        IsEditingAddressBar = true;
    }

    [RelayCommand]
    public void CancelEditAddressBar()
    {
        IsEditingAddressBar = false;
        AddressBarInput = CurrentPath?.Value ?? string.Empty;
    }

    [RelayCommand]
    public async Task SubmitAddressBarAsync()
    {
        var raw = AddressBarInput.Trim();
        IsEditingAddressBar = false;

        if (!IsDeviceBrowsable || string.IsNullOrWhiteSpace(_activeDeviceSerial) || string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        if (!RemotePath.TryCreate(raw, out var targetPath))
        {
            SetOperationFeedback($"Invalid Android path '{raw}'. Paths must start with '/'.", isWarning: true, isError: false, isSuccess: false);
            return;
        }

        CloseInlineEditor();
        await LoadDirectoryInternalAsync(_activeDeviceSerial, targetPath.Value).ConfigureAwait(true);
    }

    // -------------------------------------------------------------------------
    // View Mode, Hidden Files, Properties Pane, New File
    // -------------------------------------------------------------------------

    [RelayCommand]
    public void ToggleViewMode() => IsGridView = !IsGridView;

    [RelayCommand]
    public void ToggleShowHiddenFiles() => ShowHiddenFiles = !ShowHiddenFiles;

    [RelayCommand]
    public void ToggleDetailsPane() => IsDetailsPaneOpen = !IsDetailsPaneOpen;

    [RelayCommand(CanExecute = nameof(CanCreateDirectory))]
    public void BeginCreateFile()
    {
        if (!CanCreateDirectory || CurrentPath is null || string.IsNullOrWhiteSpace(_activeDeviceSerial))
        {
            return;
        }

        _pendingInlineSerial = _activeDeviceSerial;
        _pendingInlineDirectory = CurrentPath;
        _pendingRenameEntry = null;
        IsRenamingItem = false;
        IsCreatingFolder = false;
        IsCreatingFile = true;
        InlineEditorPrompt = $"New file in {CurrentPath.Value.Value}:";
        InlineNameInput = string.Empty;
    }

    private async Task ExecuteCreateFileAsync()
    {
        var capturedSerial = _pendingInlineSerial;
        var capturedDirectory = _pendingInlineDirectory;
        var fileName = InlineNameInput.Trim();

        if (string.IsNullOrWhiteSpace(fileName))
        {
            SetOperationFeedback("Enter a valid file name before applying.", isWarning: true, isError: false, isSuccess: false);
            return;
        }

        if (string.IsNullOrWhiteSpace(capturedSerial) || capturedDirectory is null)
        {
            CloseInlineEditor();
            return;
        }

        var opToken = BeginOperation();
        try
        {
            if (!TryValidateCapturedTarget(capturedSerial, capturedDirectory, out var staleError))
            {
                CloseInlineEditor();
                SetOperationFeedback(staleError!, isWarning: true, isError: false, isSuccess: false);
                return;
            }

            var (_, outcome) = await _fileManagerService.CreateFileAsync(
                capturedSerial,
                capturedDirectory.Value,
                fileName,
                opToken).ConfigureAwait(true);

            if (!outcome.IsSuccess)
            {
                SetOperationFeedback($"Could not create file '{fileName}': {outcome.Error.Message}", isWarning: false, isError: true, isSuccess: false);
                return;
            }

            CloseInlineEditor();
            SetOperationFeedback($"Created file '{outcome.Value.FileName}'.", isWarning: false, isError: false, isSuccess: true);
            await RefreshIfStillViewingAsync(capturedSerial, capturedDirectory.Value).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            SetOperationFeedback($"Creating file '{fileName}' was cancelled.", isWarning: true, isError: false, isSuccess: false);
        }
        catch (Exception ex)
        {
            SetOperationFeedback($"Create file failed unexpectedly: {ex.Message}", isWarning: false, isError: true, isSuccess: false);
        }
        finally
        {
            EndOperation();
        }
    }

    // -------------------------------------------------------------------------
    // Windows Explorer Clipboard: Cut / Copy / Paste & Copy Path
    // -------------------------------------------------------------------------

    [RelayCommand(CanExecute = nameof(CanCutOrCopy))]
    public void CutSelected() => StageClipboard(isCut: true);

    [RelayCommand(CanExecute = nameof(CanCutOrCopy))]
    public void CopySelected() => StageClipboard(isCut: false);

    [RelayCommand]
    public void ClearClipboard()
    {
        ClearClipboardInternal();
        SyncCutVisualState();
        NotifyExplorerStateChanged();
    }

    [RelayCommand]
    public async Task CopyPathAsync()
    {
        if (_clipboardService is null)
        {
            SetOperationFeedback("Clipboard service is unavailable.", isWarning: true, isError: false, isSuccess: false);
            return;
        }

        string textToCopy;
        string label;
        if (SelectedEntries.Count > 0)
        {
            textToCopy = string.Join(Environment.NewLine, SelectedEntries.Select(e => e.FullPath));
            label = SelectedEntries.Count == 1 ? SelectedEntries[0].FullPath : $"{SelectedEntries.Count} paths";
        }
        else if (CurrentPath is { } current)
        {
            textToCopy = current.Value;
            label = current.Value;
        }
        else
        {
            return;
        }

        var ok = await _clipboardService.SetTextAsync(textToCopy).ConfigureAwait(true);
        if (ok)
        {
            SetOperationFeedback($"Copied path to clipboard: {label}", isWarning: false, isError: false, isSuccess: true);
        }
        else
        {
            SetOperationFeedback("Could not copy path to clipboard.", isWarning: false, isError: true, isSuccess: false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanPaste))]
    public async Task PasteAsync()
    {
        if (!CanPaste || string.IsNullOrWhiteSpace(_activeDeviceSerial) || CurrentPath is null || !HasClipboardItems)
        {
            return;
        }

        var sources = _clipboardPaths.ToArray();
        var isMove = _clipboardIsCut;
        var destination = CurrentPath.Value;

        var succeeded = await ExecuteCopyOrMoveInternalAsync(
            _activeDeviceSerial,
            sources,
            destination,
            isMove,
            conflictPolicy: isMove ? SelectedConflictPolicy : TransferConflictPolicy.Rename).ConfigureAwait(true);

        if (succeeded && isMove)
        {
            ClearClipboardInternal();
            SyncCutVisualState();
            NotifyExplorerStateChanged();
        }
    }

    private void StageClipboard(bool isCut)
    {
        if (!CanCutOrCopy || string.IsNullOrWhiteSpace(_activeDeviceSerial))
        {
            return;
        }

        var paths = new List<RemotePath>(SelectedEntries.Count);
        foreach (var entry in SelectedEntries)
        {
            if (RemotePath.TryCreate(entry.FullPath, out var rp))
            {
                paths.Add(rp.Value);
            }
        }

        if (paths.Count == 0)
        {
            return;
        }

        _clipboardDeviceSerial = _activeDeviceSerial;
        _clipboardPaths = paths.ToArray();
        _clipboardIsCut = isCut;
        SyncCutVisualState();
        NotifyExplorerStateChanged();

        var verb = isCut ? "Cut" : "Copied";
        SetOperationFeedback(
            $"{verb} {paths.Count} item{(paths.Count == 1 ? "" : "s")} — open a destination folder and press Ctrl+V to paste.",
            isWarning: false,
            isError: false,
            isSuccess: false);
    }

    private void ClearClipboardInternal()
    {
        _clipboardDeviceSerial = null;
        _clipboardPaths = [];
        _clipboardIsCut = false;
    }

    private void SyncCutVisualState()
    {
        var cutSet = HasClipboardItems && _clipboardIsCut
            ? new HashSet<string>(_clipboardPaths.Select(p => p.Value), StringComparer.Ordinal)
            : null;

        foreach (var item in _allDirectoryEntries)
        {
            item.IsCutPending = cutSet is not null && cutSet.Contains(item.FullPath);
        }
    }

    // -------------------------------------------------------------------------
    // Drag-and-Drop: In-Device Copy/Move Dialog + Host → Device Upload Drop
    // -------------------------------------------------------------------------

    /// <summary>
    /// Opens the interactive "Copy or Move?" dialog when one or more remote files/folders are
    /// dragged and dropped onto a target folder, breadcrumb, or storage root.
    /// </summary>
    public bool RequestDragDropChoice(IReadOnlyList<RemoteFileItemViewModel> draggedItems, RemotePath targetDirectory)
    {
        if (!IsDeviceBrowsable || IsBusy || IsOperationRunning || string.IsNullOrWhiteSpace(_activeDeviceSerial))
        {
            return false;
        }

        if (targetDirectory.IsProtectedSystemRoot
            || (CurrentPath is { } current && string.Equals(current.Value, targetDirectory.Value, StringComparison.Ordinal) && !CurrentCanUpload))
        {
            SetOperationFeedback("Destination folder is read-only or restricted; items cannot be copied or moved here.", isWarning: true, isError: false, isSuccess: false);
            return false;
        }

        var validPaths = new List<RemotePath>(draggedItems.Count);
        foreach (var item in draggedItems)
        {
            if (!RemotePath.TryCreate(item.FullPath, out var src))
            {
                continue;
            }

            var srcPath = src.Value;

            // Never allow dropping a folder into itself or one of its own descendants
            if (string.Equals(srcPath.Value, targetDirectory.Value, StringComparison.Ordinal))
            {
                continue;
            }

            var srcPrefix = srcPath.Value.EndsWith('/') ? srcPath.Value : srcPath.Value + "/";
            if (targetDirectory.Value.StartsWith(srcPrefix, StringComparison.Ordinal))
            {
                SetOperationFeedback($"Cannot drop '{item.Name}' into itself or its own subfolder.", isWarning: true, isError: false, isSuccess: false);
                return false;
            }

            validPaths.Add(srcPath);
        }

        if (validPaths.Count == 0)
        {
            return false;
        }

        _pendingDropSerial = _activeDeviceSerial;
        _pendingDropSources = validPaths.Distinct().ToArray();
        _pendingDropTargetDirectory = targetDirectory;

        DragDropSourcePreview.Clear();
        foreach (var path in _pendingDropSources.Take(5))
        {
            DragDropSourcePreview.Add(path.FileName);
        }

        if (_pendingDropSources.Length > 5)
        {
            DragDropSourcePreview.Add($"... and {_pendingDropSources.Length - 5} more item(s)");
        }

        DragDropChoiceTitle = _pendingDropSources.Length == 1
            ? $"Copy or Move '{_pendingDropSources[0].FileName}'?"
            : $"Copy or Move {_pendingDropSources.Length} Items?";
        DragDropChoiceMessage = _pendingDropSources.Length == 1
            ? $"Choose whether to move or copy '{_pendingDropSources[0].FileName}' into the target folder."
            : $"Choose whether to move or copy {_pendingDropSources.Length} dragged items into the target folder.";
        DragDropTargetPathDisplay = targetDirectory.Value;
        IsDragDropChoiceOpen = true;
        return true;
    }

    [RelayCommand]
    public async Task ConfirmDragDropMoveAsync()
    {
        var serial = _pendingDropSerial;
        var sources = _pendingDropSources;
        var target = _pendingDropTargetDirectory;
        CancelDragDropChoice();

        if (string.IsNullOrWhiteSpace(serial) || sources.Length == 0 || target is null)
        {
            return;
        }

        await ExecuteCopyOrMoveInternalAsync(serial, sources, target.Value, isMove: true, SelectedConflictPolicy).ConfigureAwait(true);
    }

    [RelayCommand]
    public async Task ConfirmDragDropCopyAsync()
    {
        var serial = _pendingDropSerial;
        var sources = _pendingDropSources;
        var target = _pendingDropTargetDirectory;
        CancelDragDropChoice();

        if (string.IsNullOrWhiteSpace(serial) || sources.Length == 0 || target is null)
        {
            return;
        }

        await ExecuteCopyOrMoveInternalAsync(serial, sources, target.Value, isMove: false, TransferConflictPolicy.Rename).ConfigureAwait(true);
    }

    [RelayCommand]
    public void CancelDragDropChoice()
    {
        IsDragDropChoiceOpen = false;
        _pendingDropSerial = null;
        _pendingDropSources = [];
        _pendingDropTargetDirectory = null;
        DragDropSourcePreview.Clear();
    }

    /// <summary>Queues local host files dropped from Windows File Explorer directly into the target remote folder.</summary>
    public async Task HandleHostFileDropAsync(IReadOnlyList<string> localPaths, RemotePath? targetDirectoryOverride = null)
    {
        var capturedSerial = _activeDeviceSerial;
        var targetDirectory = targetDirectoryOverride ?? CurrentPath;
        if (!IsDeviceBrowsable || string.IsNullOrWhiteSpace(capturedSerial) || targetDirectory is null || IsOperationRunning)
        {
            return;
        }

        if (targetDirectory.Value.IsProtectedSystemRoot
            || ((targetDirectoryOverride is null || string.Equals(targetDirectory.Value.Value, CurrentPath?.Value, StringComparison.Ordinal)) && !CurrentCanUpload))
        {
            SetOperationFeedback("Target folder is read-only or restricted; uploads are disabled here.", isWarning: true, isError: false, isSuccess: false);
            return;
        }

        var filesToUpload = new List<string>();
        var skippedFolders = 0;
        foreach (var path in localPaths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (File.Exists(path))
            {
                filesToUpload.Add(path);
            }
            else if (Directory.Exists(path))
            {
                // Expand dropped host folder's top-level files cleanly or note skipped subdirectories
                skippedFolders++;
            }
        }

        if (filesToUpload.Count == 0)
        {
            if (skippedFolders > 0)
            {
                SetOperationFeedback("Drop individual files to upload (host folder recursive drop is not yet supported).", isWarning: true, isError: false, isSuccess: false);
            }

            return;
        }

        var opToken = BeginOperation();
        try
        {
            var queued = 0;
            string? firstError = null;
            foreach (var hostFile in filesToUpload)
            {
                opToken.ThrowIfCancellationRequested();
                var res = await _transferQueueService.EnqueueUploadAsync(
                    capturedSerial,
                    hostFile,
                    targetDirectory.Value,
                    conflictPolicy: SelectedConflictPolicy,
                    cancellationToken: opToken).ConfigureAwait(true);

                if (res.IsSuccess)
                {
                    queued++;
                    _trackedJobNames[res.Value.Id] = Path.GetFileName(res.Value.SourcePath);
                }
                else
                {
                    firstError ??= res.Error.Message;
                }
            }

            if (queued > 0)
            {
                var extra = skippedFolders > 0 ? $" ({skippedFolders} host folder(s) skipped)" : string.Empty;
                SetOperationFeedback(
                    $"Queued {queued} dropped file{(queued == 1 ? "" : "s")} for upload → '{targetDirectory.Value.Value}'{extra}.",
                    isWarning: false,
                    isError: false,
                    isSuccess: false);
            }
            else if (firstError is not null)
            {
                SetOperationFeedback($"Could not queue dropped file(s): {firstError}", isWarning: false, isError: true, isSuccess: false);
            }
        }
        catch (OperationCanceledException)
        {
            SetOperationFeedback("File drop upload cancelled.", isWarning: true, isError: false, isSuccess: false);
        }
        catch (Exception ex)
        {
            SetOperationFeedback($"Could not queue dropped file(s): {ex.Message}", isWarning: false, isError: true, isSuccess: false);
        }
        finally
        {
            EndOperation();
        }
    }

    private async Task<bool> ExecuteCopyOrMoveInternalAsync(
        string capturedSerial,
        RemotePath[] sources,
        RemotePath destinationDirectory,
        bool isMove,
        TransferConflictPolicy conflictPolicy)
    {
        if (IsOperationRunning || !IsDeviceBrowsable || !string.Equals(_activeDeviceSerial, capturedSerial, StringComparison.Ordinal))
        {
            return false;
        }

        CloseInlineEditor();
        var opToken = BeginOperation();
        var verb = isMove ? "Move" : "Copy";
        var pastVerb = isMove ? "Moved" : "Copied";

        try
        {
            SetOperationFeedback(
                $"{(isMove ? "Moving" : "Copying")} {sources.Length} item{(sources.Length == 1 ? "" : "s")} → '{destinationDirectory.FileName}'...",
                isWarning: false,
                isError: false,
                isSuccess: false);

            var (_, outcome) = isMove
                ? await _fileManagerService.MoveAsync(capturedSerial, sources, destinationDirectory, conflictPolicy, opToken).ConfigureAwait(true)
                : await _fileManagerService.CopyAsync(capturedSerial, sources, destinationDirectory, conflictPolicy, opToken).ConfigureAwait(true);

            if (!outcome.IsSuccess)
            {
                var cancelled = outcome.Error.Code == ErrorCode.Cancelled;
                SetOperationFeedback(
                    cancelled ? $"{verb} cancelled." : $"{verb} failed: {outcome.Error.Message}",
                    isWarning: cancelled,
                    isError: !cancelled,
                    isSuccess: false);
                return false;
            }

            var processed = outcome.Value;
            if (processed == 0)
            {
                SetOperationFeedback(
                    $"Skipped {sources.Length} item(s) because matching name(s) already exist in '{destinationDirectory.FileName}'.",
                    isWarning: true,
                    isError: false,
                    isSuccess: false);
            }
            else
            {
                SetOperationFeedback(
                    $"{pastVerb} {processed} item{(processed == 1 ? "" : "s")} → '{destinationDirectory.Value}'.",
                    isWarning: false,
                    isError: false,
                    isSuccess: true);
            }

            if (CurrentPath is { } viewing)
            {
                await RefreshIfStillViewingAsync(capturedSerial, viewing).ConfigureAwait(true);
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            SetOperationFeedback($"{verb} cancelled.", isWarning: true, isError: false, isSuccess: false);
            return false;
        }
        catch (Exception ex)
        {
            SetOperationFeedback($"{verb} failed unexpectedly: {ex.Message}", isWarning: false, isError: true, isSuccess: false);
            return false;
        }
        finally
        {
            EndOperation();
        }
    }

    // -------------------------------------------------------------------------
    // 4-Second Auto-Dismiss Timer for File Manager Operation Feedback Toasts
    // -------------------------------------------------------------------------

    private void ScheduleFeedbackAutoDismiss(string expectedMessage)
    {
        CancelFeedbackAutoDismiss();
        var delay = FeedbackAutoDismissDelay;
        if (delay <= TimeSpan.Zero || string.IsNullOrWhiteSpace(expectedMessage) || _disposed)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _feedbackAutoDismissCts = cts;
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, token).ConfigureAwait(false);
                if (!token.IsCancellationRequested && !_disposed)
                {
                    _dispatcher.Post(() =>
                    {
                        if (!token.IsCancellationRequested
                            && !_disposed
                            && string.Equals(OperationFeedback, expectedMessage, StringComparison.Ordinal))
                        {
                            OperationFeedback = string.Empty;
                            IsOperationFeedbackWarning = false;
                            IsOperationFeedbackError = false;
                            IsOperationFeedbackSuccess = false;
                        }
                    });
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, CancellationToken.None);
    }

    private void CancelFeedbackAutoDismiss()
    {
        var prev = Interlocked.Exchange(ref _feedbackAutoDismissCts, null);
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

    private void NotifyExplorerStateChanged()
    {
        OnPropertyChanged(nameof(CanNavigateBack));
        OnPropertyChanged(nameof(CanNavigateForward));
        OnPropertyChanged(nameof(HasClipboardItems));
        OnPropertyChanged(nameof(CanCutOrCopy));
        OnPropertyChanged(nameof(CanPaste));
        OnPropertyChanged(nameof(ClipboardSummaryText));
        OnPropertyChanged(nameof(GridCardWidth));
        OnPropertyChanged(nameof(GridCardHeight));
        OnPropertyChanged(nameof(GridThumbWidth));
        OnPropertyChanged(nameof(GridThumbHeight));
        OnPropertyChanged(nameof(HasInspectorSingleItem));
        OnPropertyChanged(nameof(InspectorItem));
        OnPropertyChanged(nameof(InspectorHeaderTitle));
        OnPropertyChanged(nameof(InspectorSubtitle));
        NavigateBackCommand.NotifyCanExecuteChanged();
        NavigateForwardCommand.NotifyCanExecuteChanged();
        BeginCreateFileCommand.NotifyCanExecuteChanged();
        CutSelectedCommand.NotifyCanExecuteChanged();
        CopySelectedCommand.NotifyCanExecuteChanged();
        PasteCommand.NotifyCanExecuteChanged();
    }
}
