using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using DroidForge.Desktop.ViewModels;

namespace DroidForge.Desktop.Views;

public partial class MainWindow : Window
{
    private MainWindowViewModel? _boundViewModel;

    public MainWindow()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
        DataContextChanged += OnWindowDataContextChanged;
        Closed += OnWindowClosed;
    }

    private void OnWindowDataContextChanged(object? sender, EventArgs e)
    {
        if (_boundViewModel is not null)
        {
            _boundViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _boundViewModel = DataContext as MainWindowViewModel;
        if (_boundViewModel is not null)
        {
            _boundViewModel.PropertyChanged += OnViewModelPropertyChanged;
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        if (_boundViewModel is not null)
        {
            _boundViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _boundViewModel = null;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.HasActiveConfirmation)
            && _boundViewModel?.HasActiveConfirmation == true)
        {
            Dispatcher.UIThread.Post(() => ConfirmationCancelButton.Focus(), DispatcherPriority.Input);
        }
        else if (e.PropertyName == nameof(MainWindowViewModel.IsCommandPaletteOpen)
                 && _boundViewModel?.IsCommandPaletteOpen == true)
        {
            Dispatcher.UIThread.Post(() => CommandPaletteSearchBox.Focus(), DispatcherPriority.Input);
        }
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
        {
            return;
        }

        if (vm.HasActiveConfirmation)
        {
            if (e.Key == Key.Escape)
            {
                vm.ActiveConfirmation?.CancelCommand.Execute(null);
                e.Handled = true;
            }

            return;
        }

        if (vm.HasActiveBusyOperation)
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

    private void OnCommandPaletteBackdropPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ReferenceEquals(e.Source, CommandPaletteBackdrop) && DataContext is MainWindowViewModel vm)
        {
            vm.CloseCommandPaletteCommand.Execute(null);
            e.Handled = true;
        }
    }
}
