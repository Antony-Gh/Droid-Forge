using Avalonia;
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
        AttachedToVisualTree += OnAttachedToVisualTree;
        DetachedFromVisualTree += OnDetachedFromVisualTree;
    }

    private void OnViewDataContextChanged(object? sender, EventArgs e) =>
        SyncHookedViewModel(isAttached: this.VisualRoot is not null);

    private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e) =>
        SyncHookedViewModel(isAttached: true);

    private void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e) =>
        SyncHookedViewModel(isAttached: false);

    private void SyncHookedViewModel(bool isAttached)
    {
        if (_hookedVm is not null)
        {
            _hookedVm.EmbeddedMirrorFrameRendered -= OnEmbeddedMirrorFrameRendered;
            _hookedVm = null;
        }

        if (isAttached && DataContext is DeviceManagerViewModel vm)
        {
            _hookedVm = vm;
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

        // Allow keyboard users to escape focus from the mirror viewport cleanly via Shift+Tab or Ctrl+Escape.
        if (e.Key == Key.Tab && e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            return;
        }

        if (e.Key == Key.Escape && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            TopLevel.GetTopLevel(this)?.FocusManager?.ClearFocus();
            e.Handled = true;
            return;
        }

        var androidKeyCode = MapAvaloniaKeyToAndroidKeyCode(e.Key);
        if (androidKeyCode < 0)
        {
            return;
        }

        var metaState = MapAvaloniaModifiersToAndroidMetaState(e.KeyModifiers);
        _ = _hookedVm.SendEmbeddedRawKeyAsync(action, androidKeyCode, metaState);
        e.Handled = true;
    }

    private static int MapAvaloniaModifiersToAndroidMetaState(KeyModifiers modifiers)
    {
        var meta = 0;
        if (modifiers.HasFlag(KeyModifiers.Shift))
        {
            meta |= 0x1; // KeyEvent.META_SHIFT_ON
        }

        if (modifiers.HasFlag(KeyModifiers.Alt))
        {
            meta |= 0x2; // KeyEvent.META_ALT_ON
        }

        if (modifiers.HasFlag(KeyModifiers.Control))
        {
            meta |= 0x1000; // KeyEvent.META_CTRL_ON
        }

        if (modifiers.HasFlag(KeyModifiers.Meta))
        {
            meta |= 0x10000; // KeyEvent.META_META_ON
        }

        return meta;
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
