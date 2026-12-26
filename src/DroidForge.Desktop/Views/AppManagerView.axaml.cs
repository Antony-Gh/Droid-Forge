using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using DroidForge.Desktop.ViewModels;

namespace DroidForge.Desktop.Views;

public partial class AppManagerView : UserControl
{
    public AppManagerView()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnViewKeyDown, RoutingStrategies.Tunnel);
    }

    private void OnViewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && DataContext is AppManagerViewModel { IsInstallInspectorOpen: true } vm)
        {
            e.Handled = true;
            vm.CancelPendingInstallCommand.Execute(null);
        }
    }

    private void OnInstallInspectorBackdropPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ReferenceEquals(e.Source, sender) && DataContext is AppManagerViewModel { IsInstallInspectorOpen: true } vm)
        {
            e.Handled = true;
            vm.CancelPendingInstallCommand.Execute(null);
        }
    }
}
