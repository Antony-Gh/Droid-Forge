using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DroidForge.Core.ValueObjects;
using DroidForge.Desktop.ViewModels;

namespace DroidForge.Desktop.Views;

public partial class FileManagerView : UserControl
{
    private const double DragStartThresholdPx = 8.0;
    private const string InternalDragMarker = "droidforge-internal-drag";
    private static readonly TimeSpan LongPressDuration = TimeSpan.FromMilliseconds(420);

    private readonly DispatcherTimer _longPressTimer;
    private FileManagerViewModel? _observedViewModel;
    private bool _isSyncingListSelection;
    private bool _isSelectionSyncQueued;

    // Pointer press state for long-click selection vs. drag-and-drop initiation
    private RemoteFileItemViewModel? _pressedItem;
    private ListBox? _pressedHostListBox;
    private PointerPressedEventArgs? _pressedEventArgs;
    private Point _pressOrigin;
    private bool _longPressTriggered;
    private bool _isDraggingInternal;
    private RemoteFileItemViewModel[]? _activeDraggedItems;
    private RemoteFileItemViewModel? _highlightedDropFolder;

    public FileManagerView()
    {
        InitializeComponent();

        _longPressTimer = new DispatcherTimer { Interval = LongPressDuration };
        _longPressTimer.Tick += OnLongPressTimerTick;

        AttachPointerHandlers(EntriesListBox);
        AttachPointerHandlers(GridEntriesListBox);

        AddHandler(DragDrop.DragOverEvent, OnViewDragOver, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(DragDrop.DragLeaveEvent, OnViewDragLeave, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(DragDrop.DropEvent, OnViewDrop, RoutingStrategies.Bubble, handledEventsToo: true);

        DataContextChanged += OnDataContextChanged;
        AttachedToVisualTree += OnAttachedToVisualTree;
        DetachedFromVisualTree += OnDetachedFromVisualTree;
    }

    private void AttachPointerHandlers(ListBox listBox)
    {
        listBox.AddHandler(PointerPressedEvent, OnEntriesPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        listBox.AddHandler(PointerMovedEvent, OnEntriesPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        listBox.AddHandler(PointerReleasedEvent, OnEntriesPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        listBox.AddHandler(PointerCaptureLostEvent, OnEntriesPointerCaptureLost, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        CancelPointerGesture();
        ClearDropHighlight();
        DetachObservedViewModel();
        AttachObservedViewModel();
    }

    private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e) =>
        AttachObservedViewModel();

    private void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        CancelPointerGesture();
        ClearDropHighlight();
        DetachObservedViewModel();
    }

    private void AttachObservedViewModel()
    {
        if (_observedViewModel is null && DataContext is FileManagerViewModel vm)
        {
            _observedViewModel = vm;
            _observedViewModel.PropertyChanged += OnViewModelPropertyChanged;
            _observedViewModel.SelectedEntries.CollectionChanged += OnViewModelSelectedEntriesChanged;
            SyncAllListBoxesFromViewModel(vm);
        }
    }

    private void DetachObservedViewModel()
    {
        if (_observedViewModel is not null)
        {
            _observedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _observedViewModel.SelectedEntries.CollectionChanged -= OnViewModelSelectedEntriesChanged;
            _observedViewModel = null;
        }
    }

    // -------------------------------------------------------------------------
    // Pointer Press: Long-Click Animated Selection vs. Drag-and-Drop Initiation
    // -------------------------------------------------------------------------

    private void OnEntriesPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        CancelPointerGesture();

        if (sender is not ListBox hostListBox || DataContext is not FileManagerViewModel vm || vm.IsBusy)
        {
            return;
        }

        var point = e.GetCurrentPoint(hostListBox);
        if (point.Properties.IsXButton1Pressed && vm.CanNavigateBack)
        {
            e.Handled = true;
            _ = vm.NavigateBackCommand.ExecuteAsync(null);
            return;
        }

        if (point.Properties.IsXButton2Pressed && vm.CanNavigateForward)
        {
            e.Handled = true;
            _ = vm.NavigateForwardCommand.ExecuteAsync(null);
            return;
        }

        var sourceVisual = e.Source as Visual;
        if (FindAncestor<CheckBox>(sourceVisual) is not null)
        {
            return;
        }

        var listBoxItem = FindAncestor<ListBoxItem>(sourceVisual);
        if (listBoxItem?.DataContext is not RemoteFileItemViewModel item)
        {
            return;
        }

        if (point.Properties.IsRightButtonPressed)
        {
            if (!vm.SelectedEntries.Contains(item))
            {
                vm.SetSelection([item]);
                SyncAllListBoxesFromViewModel(vm);
            }

            return;
        }

        if (!point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        _pressedItem = item;
        _pressedHostListBox = hostListBox;
        _pressedEventArgs = e;
        _pressOrigin = point.Position;
        _longPressTriggered = false;

        if (vm.IsSelectionMode)
        {
            // In selection mode, allow drag if pointer moves past threshold; otherwise toggle selection on release!
            e.Handled = true;
            hostListBox.Focus();
            return;
        }

        // Outside selection mode, hold pointer steadily to animate selection checkboxes in,
        // or drag beyond threshold to drag-and-drop into another folder.
        _longPressTimer.Start();
    }

    private async void OnEntriesPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_isDraggingInternal || _pressedItem is null || _pressedHostListBox is null || _pressedEventArgs is null)
        {
            return;
        }

        if (DataContext is not FileManagerViewModel vm || vm.IsBusy || vm.IsOperationRunning)
        {
            CancelPointerGesture();
            return;
        }

        var point = e.GetCurrentPoint(_pressedHostListBox);
        if (!point.Properties.IsLeftButtonPressed)
        {
            CancelPointerGesture();
            return;
        }

        var dx = point.Position.X - _pressOrigin.X;
        var dy = point.Position.Y - _pressOrigin.Y;
        if ((dx * dx) + (dy * dy) < DragStartThresholdPx * DragStartThresholdPx)
        {
            return;
        }

        // Moved beyond drag threshold: cancel long-press timer and start internal drag-and-drop!
        var draggedAnchor = _pressedItem;
        var triggerArgs = _pressedEventArgs;
        CancelPointerGesture();

        var itemsToDrag = vm.SelectedEntries.Contains(draggedAnchor)
            ? vm.SelectedEntries.ToArray()
            : new[] { draggedAnchor };

        if (itemsToDrag.Length == 0)
        {
            return;
        }

        _isDraggingInternal = true;
        _activeDraggedItems = itemsToDrag;
        try
        {
            using var transfer = new DataTransfer();
            transfer.Add(DataTransferItem.CreateText(InternalDragMarker));
            await DragDrop.DoDragDropAsync(triggerArgs, transfer, DragDropEffects.Move | DragDropEffects.Copy);
        }
        catch
        {
            // Ignore platform drag cancellations cleanly.
        }
        finally
        {
            _isDraggingInternal = false;
            _activeDraggedItems = null;
            ClearDropHighlight();
        }
    }

    private void OnEntriesPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        var wasLongPress = _longPressTriggered;
        var releasedItem = _pressedItem;
        CancelPointerGesture();

        if (wasLongPress)
        {
            e.Handled = true;
            return;
        }

        // In selection mode, a quick click (without dragging) toggles that row's checkbox cleanly.
        if (releasedItem is not null && DataContext is FileManagerViewModel vm && vm.IsSelectionMode)
        {
            e.Handled = true;
            vm.ToggleEntrySelection(releasedItem);
        }
    }

    private void OnEntriesPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) =>
        CancelPointerGesture();

    private void OnLongPressTimerTick(object? sender, EventArgs e)
    {
        _longPressTimer.Stop();
        var item = _pressedItem;
        _pressedItem = null;
        _pressedEventArgs = null;
        _pressedHostListBox = null;

        if (item is not null && DataContext is FileManagerViewModel vm && vm.Entries.Contains(item))
        {
            _longPressTriggered = true;
            vm.EnterSelectionMode(item);
        }
    }

    private void CancelPointerGesture()
    {
        _longPressTimer.Stop();
        _pressedItem = null;
        _pressedHostListBox = null;
        _pressedEventArgs = null;
        _longPressTriggered = false;
    }

    // -------------------------------------------------------------------------
    // Drag-and-Drop Targets (Folders, Breadcrumbs, Storage Roots, Host Files)
    // -------------------------------------------------------------------------

    private void OnViewDragOver(object? sender, DragEventArgs e)
    {
        if (DataContext is not FileManagerViewModel vm || !vm.IsDeviceBrowsable || vm.IsBusy || vm.IsOperationRunning)
        {
            e.DragEffects = DragDropEffects.None;
            ClearDropHighlight();
            return;
        }

        // 1. Internal remote item drag-and-drop -> target must be a folder row, breadcrumb, or storage root
        if (TryGetInternalDraggedItems(e, out var draggedItems))
        {
            var (targetDir, folderVm) = ResolveDropTargetDirectory(e.Source as Visual, fallbackToCurrent: false);
            if (targetDir is { } dest && IsValidInternalDrop(draggedItems, dest))
            {
                SetDropHighlight(folderVm);
                e.DragEffects = DragDropEffects.Move | DragDropEffects.Copy;
                e.Handled = true;
                return;
            }

            ClearDropHighlight();
            e.DragEffects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        // 2. Host OS files dropped from Windows Explorer -> upload to hovered folder or current directory
        if (e.DataTransfer.Contains(DataFormat.File))
        {
            var (targetDir, folderVm) = ResolveDropTargetDirectory(e.Source as Visual, fallbackToCurrent: true);
            if (targetDir is not null)
            {
                SetDropHighlight(folderVm);
                e.DragEffects = DragDropEffects.Copy;
                e.Handled = true;
                return;
            }
        }

        ClearDropHighlight();
        e.DragEffects = DragDropEffects.None;
    }

    private void OnViewDragLeave(object? sender, DragEventArgs e) =>
        ClearDropHighlight();

    private void OnViewDrop(object? sender, DragEventArgs e)
    {
        ClearDropHighlight();

        if (DataContext is not FileManagerViewModel vm || !vm.IsDeviceBrowsable || vm.IsBusy || vm.IsOperationRunning)
        {
            return;
        }

        // 1. Internal remote drag-and-drop -> open the interactive "Copy or Move?" dialog!
        if (TryGetInternalDraggedItems(e, out var draggedItems))
        {
            var (targetDir, _) = ResolveDropTargetDirectory(e.Source as Visual, fallbackToCurrent: false);
            if (targetDir is { } dest && IsValidInternalDrop(draggedItems, dest))
            {
                e.Handled = true;
                vm.RequestDragDropChoice(draggedItems, dest);
            }

            return;
        }

        // 2. External Windows Explorer file drop -> queue uploads via TransferQueueService!
        if (e.DataTransfer.Contains(DataFormat.File))
        {
            var files = e.DataTransfer.TryGetFiles();
            if (files is null)
            {
                return;
            }

            var localPaths = files
                .Select(f => f.TryGetLocalPath())
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Cast<string>()
                .ToArray();

            if (localPaths.Length > 0)
            {
                var (targetDir, _) = ResolveDropTargetDirectory(e.Source as Visual, fallbackToCurrent: true);
                e.Handled = true;
                _ = vm.HandleHostFileDropAsync(localPaths, targetDir);
            }
        }
    }

    private bool TryGetInternalDraggedItems(DragEventArgs e, out RemoteFileItemViewModel[] items)
    {
        if (_isDraggingInternal
            && _activeDraggedItems is { Length: > 0 } dragged
            && string.Equals(e.DataTransfer.TryGetText(), InternalDragMarker, StringComparison.Ordinal))
        {
            items = dragged;
            return true;
        }

        items = [];
        return false;
    }

    private (RemotePath? TargetDirectory, RemoteFileItemViewModel? HighlightedFolder) ResolveDropTargetDirectory(
        Visual? source,
        bool fallbackToCurrent)
    {
        var current = source;
        while (current is not null)
        {
            if (current is StyledElement { DataContext: RemoteFileItemViewModel item })
            {
                if (item.IsDirectory && RemotePath.TryCreate(item.FullPath, out var dirPath))
                {
                    return (dirPath.Value, item);
                }

                break;
            }

            if (current is StyledElement { DataContext: BreadcrumbSegmentViewModel crumb })
            {
                return (crumb.Path, null);
            }

            if (current is StyledElement { DataContext: StorageRootItemViewModel root })
            {
                return (root.Path, null);
            }

            current = current.GetVisualParent();
        }

        if (fallbackToCurrent && DataContext is FileManagerViewModel vm && vm.CurrentPath is { } cp)
        {
            return (cp, null);
        }

        return (null, null);
    }

    private static bool IsValidInternalDrop(RemoteFileItemViewModel[] draggedItems, RemotePath targetDirectory)
    {
        var anyValid = false;
        foreach (var item in draggedItems)
        {
            if (!RemotePath.TryCreate(item.FullPath, out var src))
            {
                continue;
            }

            var srcPath = src.Value;
            if (string.Equals(srcPath.Value, targetDirectory.Value, StringComparison.Ordinal))
            {
                return false;
            }

            var prefix = srcPath.Value.EndsWith('/') ? srcPath.Value : srcPath.Value + "/";
            if (targetDirectory.Value.StartsWith(prefix, StringComparison.Ordinal))
            {
                return false;
            }

            anyValid = true;
        }

        return anyValid;
    }

    private void SetDropHighlight(RemoteFileItemViewModel? folder)
    {
        if (ReferenceEquals(_highlightedDropFolder, folder))
        {
            return;
        }

        if (_highlightedDropFolder is not null)
        {
            _highlightedDropFolder.IsDropTarget = false;
        }

        _highlightedDropFolder = folder;
        if (_highlightedDropFolder is not null)
        {
            _highlightedDropFolder.IsDropTarget = true;
        }
    }

    private void ClearDropHighlight() => SetDropHighlight(null);

    // -------------------------------------------------------------------------
    // Selection Synchronization (Details ListBox & Grid ListBox)
    // -------------------------------------------------------------------------

    private void OnViewModelSelectedEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_observedViewModel is null || _isSyncingListSelection || _isSelectionSyncQueued)
        {
            return;
        }

        // Coalesce rapid Clear()+Add() bursts (e.g., Select All across hundreds of files)
        // into a single batch update so the ListBox never thrashes or jumps scroll position.
        _isSelectionSyncQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _isSelectionSyncQueued = false;
            if (_observedViewModel is not null)
            {
                SyncAllListBoxesFromViewModel(_observedViewModel);
            }
        }, DispatcherPriority.Send);
    }

    private void SyncAllListBoxesFromViewModel(FileManagerViewModel vm)
    {
        var activeList = vm.IsGridView ? GridEntriesListBox : EntriesListBox;
        SyncListBoxSelectionFromViewModel(activeList, vm);
    }

    private void SyncListBoxSelectionFromViewModel(ListBox listBox, FileManagerViewModel vm)
    {
        if (_isSyncingListSelection || listBox.SelectedItems is null)
        {
            return;
        }

        _isSyncingListSelection = true;
        var scrollViewer = listBox.Scroll as ScrollViewer;
        var savedOffset = scrollViewer?.Offset;
        try
        {
            var desired = new HashSet<RemoteFileItemViewModel>(vm.SelectedEntries);
            var current = listBox.SelectedItems.OfType<RemoteFileItemViewModel>().ToList();
            var currentSet = new HashSet<RemoteFileItemViewModel>(current);

            if (current.Count == desired.Count && current.All(desired.Contains))
            {
                return;
            }

            listBox.Selection.BeginBatchUpdate();
            try
            {
                foreach (var existing in current)
                {
                    if (!desired.Contains(existing))
                    {
                        listBox.SelectedItems.Remove(existing);
                    }
                }

                foreach (var item in vm.SelectedEntries)
                {
                    if (!currentSet.Contains(item))
                    {
                        listBox.SelectedItems.Add(item);
                    }
                }
            }
            finally
            {
                listBox.Selection.EndBatchUpdate();
            }

            if (scrollViewer is not null && savedOffset is { } offset && scrollViewer.Offset != offset)
            {
                scrollViewer.Offset = offset;
            }
        }
        finally
        {
            _isSyncingListSelection = false;
        }
    }

    private void OnEntriesSelectionChanged(object? sender, SelectionChangedEventArgs e) =>
        HandleListBoxSelectionChanged(EntriesListBox);

    private void OnGridEntriesSelectionChanged(object? sender, SelectionChangedEventArgs e) =>
        HandleListBoxSelectionChanged(GridEntriesListBox);

    private void HandleListBoxSelectionChanged(ListBox listBox)
    {
        if (_isSyncingListSelection || DataContext is not FileManagerViewModel vm || listBox.SelectedItems is null)
        {
            return;
        }

        _isSyncingListSelection = true;
        try
        {
            var selected = listBox.SelectedItems.OfType<RemoteFileItemViewModel>().ToArray();
            if (selected.Length > 1 && !vm.IsSelectionMode)
            {
                vm.IsSelectionMode = true;
            }

            vm.SetSelection(selected);
        }
        finally
        {
            _isSyncingListSelection = false;
        }

        SyncAllListBoxesFromViewModel(vm);
    }

    private void OnRowCheckBoxClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (DataContext is FileManagerViewModel vm && sender is CheckBox { DataContext: RemoteFileItemViewModel item })
        {
            vm.ToggleEntrySelection(item);
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not FileManagerViewModel vm)
        {
            return;
        }

        if (e.PropertyName == nameof(FileManagerViewModel.IsInlineEditorOpen))
        {
            if (vm.IsInlineEditorOpen)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (InlineEditorTextBox.IsVisible)
                    {
                        InlineEditorTextBox.Focus();
                        InlineEditorTextBox.SelectAll();
                    }
                });
            }
            else
            {
                FocusActiveListing(vm);
            }
        }
        else if (e.PropertyName == nameof(FileManagerViewModel.IsEditingAddressBar) && vm.IsEditingAddressBar)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (AddressBarTextBox.IsVisible)
                {
                    AddressBarTextBox.Focus();
                    AddressBarTextBox.SelectAll();
                }
            });
        }
        else if (e.PropertyName == nameof(FileManagerViewModel.IsGridView))
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_observedViewModel is not null)
                {
                    SyncAllListBoxesFromViewModel(_observedViewModel);
                }
            }, DispatcherPriority.Loaded);
        }
        else if (e.PropertyName == nameof(FileManagerViewModel.IsLoadingDirectory)
                 && !vm.IsLoadingDirectory
                 && !vm.IsInlineEditorOpen
                 && !vm.IsEditingAddressBar)
        {
            FocusActiveListing(vm);
        }
    }

    private void FocusActiveListing(FileManagerViewModel vm)
    {
        if (!vm.HasEntries)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            var target = vm.IsGridView ? GridEntriesListBox : EntriesListBox;
            if (target.IsVisible)
            {
                target.Focus();
            }
        });
    }

    private void OnEntriesDoubleTapped(object? sender, TappedEventArgs e)
    {
        CancelPointerGesture();
        if (e.Source is Visual source && FindAncestor<CheckBox>(source) is not null)
        {
            return;
        }

        if (DataContext is FileManagerViewModel vm
            && !vm.IsSelectionMode
            && vm.SelectedCount == 1
            && vm.SelectedEntry is { CanOpenAny: true } item)
        {
            _ = vm.OpenEntryAsync(item);
        }
    }

    private static T? FindAncestor<T>(Visual? visual) where T : Visual
    {
        var current = visual;
        while (current is not null)
        {
            if (current is T match)
            {
                return match;
            }

            current = current.GetVisualParent();
        }

        return null;
    }

    // -------------------------------------------------------------------------
    // Windows File Explorer & ADB Explorer Keyboard Shortcuts
    // -------------------------------------------------------------------------

    private void OnEntriesKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not FileManagerViewModel vm)
        {
            return;
        }

        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        var alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);

        if (ctrl && e.Key == Key.A && vm.CanSelectAll)
        {
            e.Handled = true;
            vm.SelectAllCommand.Execute(null);
        }
        else if (ctrl && e.Key == Key.X && vm.CanCutOrCopy)
        {
            e.Handled = true;
            vm.CutSelectedCommand.Execute(null);
        }
        else if (ctrl && shift && e.Key == Key.C)
        {
            e.Handled = true;
            _ = vm.CopyPathCommand.ExecuteAsync(null);
        }
        else if (ctrl && e.Key == Key.C && vm.CanCutOrCopy)
        {
            e.Handled = true;
            vm.CopySelectedCommand.Execute(null);
        }
        else if (ctrl && e.Key == Key.V && vm.CanPaste)
        {
            e.Handled = true;
            _ = vm.PasteCommand.ExecuteAsync(null);
        }
        else if (ctrl && e.Key == Key.L)
        {
            e.Handled = true;
            vm.BeginEditAddressBarCommand.Execute(null);
        }
        else if (ctrl && e.Key == Key.F)
        {
            e.Handled = true;
            SearchFilterTextBox.Focus();
            SearchFilterTextBox.SelectAll();
        }
        else if (ctrl && e.Key == Key.H)
        {
            e.Handled = true;
            vm.ToggleShowHiddenFilesCommand.Execute(null);
        }
        else if (alt && e.Key == Key.Left && vm.CanNavigateBack)
        {
            e.Handled = true;
            _ = vm.NavigateBackCommand.ExecuteAsync(null);
        }
        else if (alt && e.Key == Key.Right && vm.CanNavigateForward)
        {
            e.Handled = true;
            _ = vm.NavigateForwardCommand.ExecuteAsync(null);
        }
        else if (alt && e.Key == Key.Enter)
        {
            e.Handled = true;
            vm.ToggleDetailsPaneCommand.Execute(null);
        }
        else if (e.Key == Key.Escape)
        {
            if (vm.IsDragDropChoiceOpen)
            {
                e.Handled = true;
                vm.CancelDragDropChoiceCommand.Execute(null);
            }
            else if (vm.IsSelectionMode || vm.HasSelection)
            {
                e.Handled = true;
                vm.ClearSelectionCommand.Execute(null);
            }
            else if (vm.HasClipboardItems)
            {
                e.Handled = true;
                vm.ClearClipboardCommand.Execute(null);
            }
            else if (vm.IsEnlarged)
            {
                e.Handled = true;
                vm.ToggleEnlargeCommand.Execute(null);
            }
        }
        else if (e.Key == Key.F11)
        {
            e.Handled = true;
            vm.ToggleEnlargeCommand.Execute(null);
        }
        else if (e.Key == Key.Enter
                 && !vm.IsSelectionMode
                 && vm.SelectedCount == 1
                 && vm.SelectedEntry is { CanOpenAny: true } item)
        {
            e.Handled = true;
            _ = vm.OpenEntryAsync(item);
        }
        else if ((e.Key == Key.Back || (e.Key == Key.Up && alt)) && vm.CanNavigateUp)
        {
            e.Handled = true;
            _ = vm.NavigateUpCommand.ExecuteAsync(null);
        }
        else if (e.Key == Key.F5 && vm.CanRefresh)
        {
            e.Handled = true;
            _ = vm.RefreshCommand.ExecuteAsync(null);
        }
        else if (e.Key == Key.F2 && vm.CanRename)
        {
            e.Handled = true;
            vm.BeginRenameCommand.Execute(null);
        }
        else if (e.Key == Key.Delete && vm.CanDelete)
        {
            e.Handled = true;
            _ = vm.DeleteSelectedCommand.ExecuteAsync(null);
        }
    }

    private void OnAddressBarKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not FileManagerViewModel vm)
        {
            return;
        }

        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _ = vm.SubmitAddressBarCommand.ExecuteAsync(null);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            vm.CancelEditAddressBarCommand.Execute(null);
        }
    }

    private void OnAddressBarLostFocus(object? sender, RoutedEventArgs e)
    {
        if (DataContext is FileManagerViewModel { IsEditingAddressBar: true } vm)
        {
            // Keep Go/Cancel button clicks working smoothly; only cancel if focus left the bar entirely.
            Dispatcher.UIThread.Post(() =>
            {
                if (vm.IsEditingAddressBar && !AddressBarTextBox.IsFocused)
                {
                    vm.CancelEditAddressBar();
                }
            }, DispatcherPriority.Background);
        }
    }

    private void OnInlineEditorKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not FileManagerViewModel vm)
        {
            return;
        }

        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _ = vm.SubmitInlineEditorCommand.ExecuteAsync(null);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            vm.CancelInlineEditorCommand.Execute(null);
        }
    }
}
