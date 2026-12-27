using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using DroidForge.Core.Protocols;
using DroidForge.Desktop.Services;
using DroidForge.Desktop.ViewModels;

namespace DroidForge.Desktop.Views;

public partial class MirrorPopoutWindow : Window
{
    private DeviceManagerViewModel? _hookedVm;
    private bool _isPointerDown;

    public MirrorPopoutWindow()
    {
        InitializeComponent();
        DataContextChanged += OnWindowDataContextChanged;
        Closed += OnWindowClosed;
    }

    private void OnWindowDataContextChanged(object? sender, EventArgs e)
    {
        Unhook();
        if (DataContext is DeviceManagerViewModel vm)
        {
            _hookedVm = vm;
            _hookedVm.EmbeddedMirrorFrameRendered += OnEmbeddedMirrorFrameRendered;
            _hookedVm.IsEmbeddedMirrorPoppedOut = true;
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        if (_hookedVm is not null)
        {
            _hookedVm.IsEmbeddedMirrorPoppedOut = false;
        }

        Unhook();
    }

    private void Unhook()
    {
        if (_hookedVm is not null)
        {
            _hookedVm.EmbeddedMirrorFrameRendered -= OnEmbeddedMirrorFrameRendered;
            _hookedVm = null;
        }
    }

    private void OnEmbeddedMirrorFrameRendered(object? sender, EventArgs e) =>
        PopoutMirrorImage?.InvalidateVisual();

    private void OnPopInClicked(object? sender, RoutedEventArgs e) => Close();

    private void OnMirrorPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        PopoutMirrorFocusHost?.Focus();
        if (e.GetCurrentPoint(PopoutMirrorImage).Properties.IsRightButtonPressed)
        {
            if (_hookedVm is not null)
            {
                _ = _hookedVm.SendEmbeddedHardwareKeyCommand.ExecuteAsync("4");
            }

            e.Handled = true;
            return;
        }

        _isPointerDown = true;
        MirrorInputHelper.ForwardPointer(PopoutMirrorImage, _hookedVm, MirrorTouchAction.Down, e);
    }

    private void OnMirrorPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_isPointerDown)
        {
            MirrorInputHelper.ForwardPointer(PopoutMirrorImage, _hookedVm, MirrorTouchAction.Move, e);
        }
    }

    private void OnMirrorPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isPointerDown)
        {
            return;
        }

        _isPointerDown = false;
        MirrorInputHelper.ForwardPointer(PopoutMirrorImage, _hookedVm, MirrorTouchAction.Up, e);
    }

    private void OnMirrorPointerWheelChanged(object? sender, PointerWheelEventArgs e) =>
        MirrorInputHelper.ForwardWheel(PopoutMirrorImage, _hookedVm, e);

    private void OnMirrorKeyDown(object? sender, KeyEventArgs e) =>
        MirrorInputHelper.HandleKeyEvent(PopoutMirrorFocusHost, _hookedVm, MirrorKeyAction.Down, e);

    private void OnMirrorKeyUp(object? sender, KeyEventArgs e) =>
        MirrorInputHelper.HandleKeyEvent(PopoutMirrorFocusHost, _hookedVm, MirrorKeyAction.Up, e);
}
