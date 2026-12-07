using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using DroidForge.Desktop.ViewModels;

namespace DroidForge.Desktop.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
        {
            return;
        }

        if (e.Key == Key.K && (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta)))
        {
            vm.ToggleCommandPaletteCommand.Execute(null);
            if (vm.IsCommandPaletteOpen)
            {
                Dispatcher.UIThread.Post(() => CommandPaletteSearchBox.Focus(), DispatcherPriority.Input);
            }

            e.Handled = true;
            return;
        }

        if (!vm.IsCommandPaletteOpen)
        {
            return;
        }

        if (e.Key == Key.Escape)
        {
            vm.CloseCommandPaletteCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            vm.ExecutePaletteItemCommand.Execute(vm.SelectedPaletteItem);
            e.Handled = true;
        }
        else if (e.Key == Key.Down)
        {
            vm.MovePaletteSelection(1);
            e.Handled = true;
        }
        else if (e.Key == Key.Up)
        {
            vm.MovePaletteSelection(-1);
            e.Handled = true;
        }
    }

    private void OnCommandPaletteListDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm && vm.SelectedPaletteItem is not null)
        {
            vm.ExecutePaletteItemCommand.Execute(vm.SelectedPaletteItem);
        }
    }
}
