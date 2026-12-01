using Avalonia.Controls;
using Avalonia.Input;
using DroidForge.Desktop.ViewModels;

namespace DroidForge.Desktop.Views;

public partial class FileManagerView : UserControl
{
    public FileManagerView()
    {
        InitializeComponent();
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
