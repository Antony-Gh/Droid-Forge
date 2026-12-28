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
    private readonly MirrorPointerSession _pointerSession = new();
    private WindowState _restoreWindowState = WindowState.Normal;

    public bool IsFullScreen { get; private set; }

    public MirrorPopoutWindow()
    {
        InitializeComponent();
        DataContextChanged += OnWindowDataContextChanged;
        Closed += OnWindowClosed;
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);

        if (PopoutMirrorFocusHost is not null)
        {
            PopoutMirrorFocusHost.AddHandler(DragDrop.DragOverEvent, OnMirrorDragOver);
            PopoutMirrorFocusHost.AddHandler(DragDrop.DragLeaveEvent, OnMirrorDragLeave);
            PopoutMirrorFocusHost.AddHandler(DragDrop.DropEvent, OnMirrorDrop);
        }
    }

    public void SetFullScreen(bool fullScreen)
    {
        if (IsFullScreen == fullScreen)
        {
            return;
        }

        IsFullScreen = fullScreen;
        // Keep full OS decorations & non-extended client area so the Windows title bar and taskbar remain visible,
        // and minimizing cleanly collapses to the taskbar without overlapping the PC screen.
        ExtendClientAreaToDecorationsHint = false;
        SystemDecorations = SystemDecorations.Full;

        if (fullScreen)
        {
            _restoreWindowState = WindowState is WindowState.FullScreen or WindowState.Maximized or WindowState.Minimized
                ? WindowState.Normal
                : WindowState;
            WindowState = WindowState.Maximized;
            if (RootLayoutGrid is not null)
            {
                RootLayoutGrid.Margin = new Thickness(6);
            }
        }
        else
        {
            WindowState = _restoreWindowState is WindowState.FullScreen or WindowState.Maximized or WindowState.Minimized
                ? WindowState.Normal
                : _restoreWindowState;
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

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != WindowStateProperty)
        {
            return;
        }

        var nextState = change.GetNewValue<WindowState>();
        if (nextState == WindowState.Minimized)
        {
            return;
        }

        var nowMaximized = nextState is WindowState.Maximized or WindowState.FullScreen;
        if (IsFullScreen == nowMaximized)
        {
            return;
        }

        IsFullScreen = nowMaximized;
        if (RootLayoutGrid is not null)
        {
            RootLayoutGrid.Margin = nowMaximized ? new Thickness(6) : new Thickness(10);
        }

        if (_hookedVm is not null)
        {
            _hookedVm.IsEmbeddedMirrorFullScreen = nowMaximized;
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

    private void OnMirrorPointerPressed(object? sender, PointerPressedEventArgs e) =>
        _pointerSession.HandlePointerPressed(PopoutMirrorImage, PopoutMirrorFocusHost, _hookedVm, e);

    private void OnMirrorPointerMoved(object? sender, PointerEventArgs e) =>
        _pointerSession.HandlePointerMoved(PopoutMirrorImage, _hookedVm, e);

    private void OnMirrorPointerReleased(object? sender, PointerReleasedEventArgs e) =>
        _pointerSession.HandlePointerReleased(PopoutMirrorImage, _hookedVm, e);

    private void OnMirrorPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) =>
        _pointerSession.HandlePointerCaptureLost(_hookedVm);

    private void OnMirrorPointerWheelChanged(object? sender, PointerWheelEventArgs e) =>
        MirrorInputHelper.ForwardWheel(PopoutMirrorImage, _hookedVm, e);

    private void OnMirrorKeyDown(object? sender, KeyEventArgs e) =>
        MirrorInputHelper.HandleKeyEvent(PopoutMirrorFocusHost, _hookedVm, MirrorKeyAction.Down, e);

    private void OnMirrorKeyUp(object? sender, KeyEventArgs e) =>
        MirrorInputHelper.HandleKeyEvent(PopoutMirrorFocusHost, _hookedVm, MirrorKeyAction.Up, e);

    private void OnMirrorTextInput(object? sender, TextInputEventArgs e) =>
        MirrorInputHelper.HandleTextInput(_hookedVm, e);

    private void OnMirrorDragOver(object? sender, DragEventArgs e) =>
        MirrorInputHelper.HandleViewportDragOver(PopoutMirrorFocusHost, _hookedVm, e);

    private void OnMirrorDragLeave(object? sender, RoutedEventArgs e) =>
        MirrorInputHelper.HandleViewportDragLeave(PopoutMirrorFocusHost);

    private void OnMirrorDrop(object? sender, DragEventArgs e) =>
        MirrorInputHelper.HandleViewportDrop(PopoutMirrorFocusHost, _hookedVm, e);
}
