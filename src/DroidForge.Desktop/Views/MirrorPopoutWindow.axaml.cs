using Avalonia;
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
    private WindowState _restoreWindowState = WindowState.Normal;

    public bool IsFullScreen { get; private set; }

    public MirrorPopoutWindow()
    {
        InitializeComponent();
        DataContextChanged += OnWindowDataContextChanged;
        Closed += OnWindowClosed;
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
    }

    public void SetFullScreen(bool fullScreen)
    {
        if (IsFullScreen == fullScreen)
        {
            return;
        }

        IsFullScreen = fullScreen;
        if (fullScreen)
        {
            _restoreWindowState = WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState;
            ExtendClientAreaToDecorationsHint = true;
            SystemDecorations = SystemDecorations.None;
            WindowState = WindowState.FullScreen;
            if (RootLayoutGrid is not null)
            {
                RootLayoutGrid.Margin = new Thickness(4);
            }
        }
        else
        {
            ExtendClientAreaToDecorationsHint = false;
            SystemDecorations = SystemDecorations.Full;
            WindowState = _restoreWindowState == WindowState.FullScreen ? WindowState.Normal : _restoreWindowState;
            if (RootLayoutGrid is not null)
            {
                RootLayoutGrid.Margin = new Thickness(10);
            }
        }

        if (_hookedVm is not null)
        {
            _hookedVm.IsEmbeddedMirrorFullScreen = fullScreen;
        }
    }

    private void OnWindowDataContextChanged(object? sender, EventArgs e)
    {
        Unhook();
        if (DataContext is DeviceManagerViewModel vm)
        {
            _hookedVm = vm;
            _hookedVm.EmbeddedMirrorFrameRendered += OnEmbeddedMirrorFrameRendered;
            _hookedVm.IsEmbeddedMirrorPoppedOut = true;
            _hookedVm.IsEmbeddedMirrorFullScreen = IsFullScreen;
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        if (_hookedVm is not null)
        {
            _hookedVm.IsEmbeddedMirrorPoppedOut = false;
            _hookedVm.IsEmbeddedMirrorFullScreen = false;
        }

        IsFullScreen = false;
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

    private void OnToggleFullScreenClicked(object? sender, RoutedEventArgs e) => SetFullScreen(!IsFullScreen);

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11)
        {
            SetFullScreen(!IsFullScreen);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && IsFullScreen)
        {
            SetFullScreen(false);
            e.Handled = true;
        }
    }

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
