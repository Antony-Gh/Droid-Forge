using Avalonia.Controls;
using Avalonia.Input;
using DroidForge.Core.Protocols;
using DroidForge.Desktop.ViewModels;

namespace DroidForge.Desktop.Views;

public partial class DeviceManagerView : UserControl
{
    private DeviceManagerViewModel? _hookedVm;
    private bool _isPointerDown;

    public DeviceManagerView()
    {
        InitializeComponent();
        DataContextChanged += OnViewDataContextChanged;
    }

    private void OnViewDataContextChanged(object? sender, EventArgs e)
    {
        if (_hookedVm is not null)
        {
            _hookedVm.EmbeddedMirrorFrameRendered -= OnEmbeddedMirrorFrameRendered;
        }

        _hookedVm = DataContext as DeviceManagerViewModel;
        if (_hookedVm is not null)
        {
            _hookedVm.EmbeddedMirrorFrameRendered += OnEmbeddedMirrorFrameRendered;
        }
    }

    private void OnEmbeddedMirrorFrameRendered(object? sender, EventArgs e) =>
        EmbeddedMirrorImage?.InvalidateVisual();

    private void OnMirrorPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        EmbeddedMirrorViewportFocusHost?.Focus();
        if (e.GetCurrentPoint(EmbeddedMirrorImage).Properties.IsRightButtonPressed)
        {
            if (_hookedVm is not null)
            {
                _ = _hookedVm.SendEmbeddedHardwareKeyCommand.ExecuteAsync("4");
            }

            e.Handled = true;
            return;
        }

        _isPointerDown = true;
        ForwardPointer(MirrorTouchAction.Down, e);
    }

    private void OnMirrorPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_isPointerDown)
        {
            ForwardPointer(MirrorTouchAction.Move, e);
        }
    }

    private void OnMirrorPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isPointerDown)
        {
            return;
        }

        _isPointerDown = false;
        ForwardPointer(MirrorTouchAction.Up, e);
    }

    private void OnMirrorPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (_hookedVm is null || EmbeddedMirrorImage is null)
        {
            return;
        }

        var bounds = EmbeddedMirrorImage.Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            return;
        }

        var pos = e.GetPosition(EmbeddedMirrorImage);
        var nx = Math.Clamp(pos.X / bounds.Width, 0.0, 1.0);
        var ny = Math.Clamp(pos.Y / bounds.Height, 0.0, 1.0);
        _ = _hookedVm.SendEmbeddedScrollGestureAsync(nx, ny, e.Delta.Y);
        e.Handled = true;
    }

    private void OnMirrorKeyDown(object? sender, KeyEventArgs e) => ForwardKey(MirrorKeyAction.Down, e);

    private void OnMirrorKeyUp(object? sender, KeyEventArgs e) => ForwardKey(MirrorKeyAction.Up, e);

    private void ForwardKey(MirrorKeyAction action, KeyEventArgs e)
    {
        if (_hookedVm is null || !_hookedVm.IsEmbeddedMirrorActive)
        {
            return;
        }

        var androidKeyCode = MapAvaloniaKeyToAndroidKeyCode(e.Key);
        if (androidKeyCode < 0)
        {
            return;
        }

        _ = _hookedVm.SendEmbeddedRawKeyAsync(action, androidKeyCode);
        e.Handled = true;
    }

    private static int MapAvaloniaKeyToAndroidKeyCode(Key key) => key switch
    {
        Key.Enter or Key.Return => 66,
        Key.Back => 67,
        Key.Escape => 4,
        Key.Tab => 61,
        Key.Space => 62,
        Key.Delete => 112,
        Key.Up => 19,
        Key.Down => 20,
        Key.Left => 21,
        Key.Right => 22,
        Key.Home => 122,
        Key.End => 123,
        >= Key.A and <= Key.Z => 29 + (key - Key.A),
        >= Key.D0 and <= Key.D9 => 7 + (key - Key.D0),
        >= Key.NumPad0 and <= Key.NumPad9 => 144 + (key - Key.NumPad0),
        _ => -1,
    };

    private void ForwardPointer(MirrorTouchAction action, PointerEventArgs e)
    {
        if (_hookedVm is null || EmbeddedMirrorImage is null)
        {
            return;
        }

        var bounds = EmbeddedMirrorImage.Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            return;
        }

        var pos = e.GetPosition(EmbeddedMirrorImage);
        var nx = Math.Clamp(pos.X / bounds.Width, 0.0, 1.0);
        var ny = Math.Clamp(pos.Y / bounds.Height, 0.0, 1.0);
        var buttons = e.GetCurrentPoint(EmbeddedMirrorImage).Properties.IsLeftButtonPressed ? (ushort)1 : (ushort)0;

        _ = _hookedVm.SendEmbeddedPointerAsync(action, nx, ny, buttons);
    }
}
