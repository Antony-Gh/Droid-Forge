using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using DroidForge.Desktop.ViewModels;

namespace DroidForge.Desktop.Views;

public partial class FileManagerView : UserControl
{
    private FileManagerViewModel? _observedViewModel;
    private bool _isSyncingListSelection;

    public FileManagerView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        AttachedToVisualTree += OnAttachedToVisualTree;
        DetachedFromVisualTree += OnDetachedFromVisualTree;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        DetachObservedViewModel();
        AttachObservedViewModel();
    }

    private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e) =>
        AttachObservedViewModel();

    private void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e) =>
        DetachObservedViewModel();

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
        if (e.Source is Control source && FindAncestorCheckBox(source) is not null)
        {
            return;
        }

        if (DataContext is FileManagerViewModel vm
            && vm.SelectedCount == 1
            && vm.SelectedEntry is { CanOpenInBrowser: true } item)
        {
            _ = vm.OpenEntryAsync(item);
        }
    }

    private static CheckBox? FindAncestorCheckBox(Control? control)
    {
        var current = control;
        while (current is not null)
        {
            if (current is CheckBox cb)
            {
                return cb;
            }

            current = current.Parent as Control;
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
        else if (e.Key == Key.Escape && vm.HasSelection)
        {
            e.Handled = true;
            vm.ClearSelectionCommand.Execute(null);
        }
        else if (e.Key == Key.Enter && vm.SelectedCount == 1 && vm.SelectedEntry is { CanOpenInBrowser: true } item)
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
