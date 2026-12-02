using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DroidForge.Desktop.ViewModels;

namespace DroidForge.Desktop.Views;

public partial class FileManagerView : UserControl
{
    private const double LongPressDragThresholdPx = 8.0;
    private static readonly TimeSpan LongPressDuration = TimeSpan.FromMilliseconds(420);

    private readonly DispatcherTimer _longPressTimer;
    private FileManagerViewModel? _observedViewModel;
    private bool _isSyncingListSelection;
    private RemoteFileItemViewModel? _longPressCandidateItem;
    private Point _longPressOrigin;
    private bool _longPressTriggered;

    public FileManagerView()
    {
        InitializeComponent();

        _longPressTimer = new DispatcherTimer { Interval = LongPressDuration };
        _longPressTimer.Tick += OnLongPressTimerTick;

        EntriesListBox.AddHandler(PointerPressedEvent, OnEntriesPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        EntriesListBox.AddHandler(PointerMovedEvent, OnEntriesPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        EntriesListBox.AddHandler(PointerReleasedEvent, OnEntriesPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        EntriesListBox.AddHandler(PointerCaptureLostEvent, OnEntriesPointerCaptureLost, RoutingStrategies.Tunnel, handledEventsToo: true);

        DataContextChanged += OnDataContextChanged;
        AttachedToVisualTree += OnAttachedToVisualTree;
        DetachedFromVisualTree += OnDetachedFromVisualTree;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        CancelLongPress();
        DetachObservedViewModel();
        AttachObservedViewModel();
    }

    private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e) =>
        AttachObservedViewModel();

    private void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        CancelLongPress();
        DetachObservedViewModel();
    }

    private void AttachObservedViewModel()
    {
        if (_observedViewModel is null && DataContext is FileManagerViewModel vm)
        {
            _observedViewModel = vm;
            _observedViewModel.PropertyChanged += OnViewModelPropertyChanged;
            _observedViewModel.SelectedEntries.CollectionChanged += OnViewModelSelectedEntriesChanged;
            SyncListBoxSelectionFromViewModel(vm);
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

    private void OnEntriesPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        CancelLongPress();

        if (DataContext is not FileManagerViewModel vm || vm.IsBusy)
        {
            return;
        }

        var point = e.GetCurrentPoint(EntriesListBox);
        if (!point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        var sourceControl = e.Source as Visual;
        if (FindAncestor<CheckBox>(sourceControl) is not null)
        {
            return;
        }

        var listBoxItem = FindAncestor<ListBoxItem>(sourceControl);
        if (listBoxItem?.DataContext is not RemoteFileItemViewModel item)
        {
            return;
        }

        // In animated selection mode, clicking any folder or file row toggles its selection directly
        // without clearing the rest of the multi-selection.
        if (vm.IsSelectionMode)
        {
            e.Handled = true;
            vm.ToggleEntrySelection(item);
            EntriesListBox.Focus();
            return;
        }

        // Outside selection mode, holding the pointer on a row reveals selection checkboxes with animation.
        _longPressCandidateItem = item;
        _longPressOrigin = point.Position;
        _longPressTriggered = false;
        _longPressTimer.Start();
    }

    private void OnEntriesPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_longPressTimer.IsEnabled)
        {
            return;
        }

        var current = e.GetPosition(EntriesListBox);
        var dx = current.X - _longPressOrigin.X;
        var dy = current.Y - _longPressOrigin.Y;
        if ((dx * dx) + (dy * dy) > LongPressDragThresholdPx * LongPressDragThresholdPx)
        {
            CancelLongPress();
        }
    }

    private void OnEntriesPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        var wasLongPress = _longPressTriggered;
        CancelLongPress();
        if (wasLongPress)
        {
            e.Handled = true;
        }
    }

    private void OnEntriesPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) =>
        CancelLongPress();

    private void OnLongPressTimerTick(object? sender, EventArgs e)
    {
        _longPressTimer.Stop();
        var item = _longPressCandidateItem;
        _longPressCandidateItem = null;

        if (item is not null && DataContext is FileManagerViewModel vm && vm.Entries.Contains(item))
        {
            _longPressTriggered = true;
            vm.EnterSelectionMode(item);
        }
    }

    private void CancelLongPress()
    {
        _longPressTimer.Stop();
        _longPressCandidateItem = null;
        _longPressTriggered = false;
    }

    private void OnViewModelSelectedEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_observedViewModel is not null)
        {
            SyncListBoxSelectionFromViewModel(_observedViewModel);
        }
    }

    private void SyncListBoxSelectionFromViewModel(FileManagerViewModel vm)
    {
        if (_isSyncingListSelection || EntriesListBox.SelectedItems is null)
        {
            return;
        }

        _isSyncingListSelection = true;
        try
        {
            var desired = new HashSet<RemoteFileItemViewModel>(vm.SelectedEntries);
            var current = EntriesListBox.SelectedItems.OfType<RemoteFileItemViewModel>().ToList();

            if (current.Count == desired.Count && current.All(desired.Contains))
            {
                return;
            }

            EntriesListBox.SelectedItems.Clear();
            foreach (var item in vm.SelectedEntries)
            {
                EntriesListBox.SelectedItems.Add(item);
            }
        }
        finally
        {
            _isSyncingListSelection = false;
        }
    }

    private void OnEntriesSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingListSelection || DataContext is not FileManagerViewModel vm || EntriesListBox.SelectedItems is null)
        {
            return;
        }

        _isSyncingListSelection = true;
        try
        {
            var selected = EntriesListBox.SelectedItems.OfType<RemoteFileItemViewModel>().ToArray();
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
            else if (vm.HasEntries && EntriesListBox.IsVisible)
            {
                Dispatcher.UIThread.Post(() => EntriesListBox.Focus());
            }
        }
        else if (e.PropertyName == nameof(FileManagerViewModel.IsLoadingDirectory)
                 && !vm.IsLoadingDirectory
                 && !vm.IsInlineEditorOpen
                 && vm.HasEntries
                 && EntriesListBox.IsVisible)
        {
            Dispatcher.UIThread.Post(() => EntriesListBox.Focus());
        }
    }

    private void OnEntriesDoubleTapped(object? sender, TappedEventArgs e)
    {
        CancelLongPress();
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

    private void OnEntriesKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not FileManagerViewModel vm)
        {
            return;
        }

        // Safe, discoverable, non-destructive shortcuts; destructive deletion always requires explicit button/menu + confirmation.
        if (e.Key == Key.A && (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta)) && vm.CanSelectAll)
        {
            e.Handled = true;
            vm.SelectAllCommand.Execute(null);
        }
        else if (e.Key == Key.Escape)
        {
            if (vm.IsSelectionMode || vm.HasSelection)
            {
                e.Handled = true;
                vm.ClearSelectionCommand.Execute(null);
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
        else if ((e.Key == Key.Back || (e.Key == Key.Up && e.KeyModifiers.HasFlag(KeyModifiers.Alt)))
                 && vm.CanNavigateUp)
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
