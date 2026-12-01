using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using DroidForge.Desktop.ViewModels;

namespace DroidForge.Desktop.Views;

public partial class FileManagerView : UserControl
{
    private FileManagerViewModel? _observedViewModel;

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
        }
    }

    private void DetachObservedViewModel()
    {
        if (_observedViewModel is not null)
        {
            _observedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _observedViewModel = null;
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
        if (DataContext is FileManagerViewModel vm && vm.SelectedEntry is { CanOpenInBrowser: true } item)
        {
            _ = vm.OpenEntryAsync(item);
        }
    }

    private void OnEntriesKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not FileManagerViewModel vm)
        {
            return;
        }

        // Only safe, discoverable, non-destructive shortcuts; destructive deletion always requires explicit button/menu + confirmation.
        if (e.Key == Key.Enter && vm.SelectedEntry is { CanOpenInBrowser: true } item)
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
