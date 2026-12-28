using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using DroidForge.Core.Protocols;
using DroidForge.Desktop.ViewModels;

namespace DroidForge.Desktop.Services;

/// <summary>
/// Shared pointer, scroll-wheel, and keyboard input translation helpers reused by
/// both the inline <c>DeviceManagerView</c> viewport and <c>MirrorPopoutWindow</c>.
/// </summary>
public static class MirrorInputHelper
{
    public static int MapAvaloniaModifiersToAndroidMetaState(KeyModifiers modifiers)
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

    public static int MapAvaloniaKeyToAndroidKeyCode(Key key) => key switch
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

    public static bool HandleKeyEvent(
        Control focusHost,
        DeviceManagerViewModel? vm,
        MirrorKeyAction action,
        KeyEventArgs e)
    {
        if (vm is null || !vm.IsEmbeddedMirrorActive)
        {
            return false;
        }

        // Allow keyboard users to escape focus from the mirror viewport cleanly via Shift+Tab or Ctrl+Escape.
        if (e.Key == Key.Tab && e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            return false;
        }

        if (e.Key == Key.Escape && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            TopLevel.GetTopLevel(focusHost)?.FocusManager?.ClearFocus();
            e.Handled = true;
            return true;
        }

        var androidKeyCode = MapAvaloniaKeyToAndroidKeyCode(e.Key);
        if (androidKeyCode < 0)
        {
            return false;
        }

        var metaState = MapAvaloniaModifiersToAndroidMetaState(e.KeyModifiers);
        _ = vm.SendEmbeddedRawKeyAsync(action, androidKeyCode, metaState);
        e.Handled = true;
        return true;
    }

    public static bool TryNormalizePointerPosition(
        Size controlBounds,
        PixelSize? bitmapPixelSize,
        Point position,
        bool clampOutside,
        out double normalizedX,
        out double normalizedY)
    {
        normalizedX = 0.0;
        normalizedY = 0.0;

        if (controlBounds.Width <= 0 || controlBounds.Height <= 0)
        {
            return false;
        }

        double renderWidth = controlBounds.Width;
        double renderHeight = controlBounds.Height;
        double offsetX = 0.0;
        double offsetY = 0.0;

        if (bitmapPixelSize is { Width: > 0, Height: > 0 } bmp)
        {
            var scale = Math.Min(controlBounds.Width / bmp.Width, controlBounds.Height / bmp.Height);
            renderWidth = bmp.Width * scale;
            renderHeight = bmp.Height * scale;
            offsetX = (controlBounds.Width - renderWidth) / 2.0;
            offsetY = (controlBounds.Height - renderHeight) / 2.0;
        }

        if (renderWidth <= 0 || renderHeight <= 0)
        {
            return false;
        }

        var localX = (position.X - offsetX) / renderWidth;
        var localY = (position.Y - offsetY) / renderHeight;

        if (!clampOutside && (localX < 0.0 || localX > 1.0 || localY < 0.0 || localY > 1.0))
        {
            return false;
        }

        normalizedX = Math.Clamp(localX, 0.0, 1.0);
        normalizedY = Math.Clamp(localY, 0.0, 1.0);
        return true;
    }

    public static bool ForwardPointer(
        Image? mirrorImage,
        DeviceManagerViewModel? vm,
        MirrorTouchAction action,
        PointerEventArgs e) =>
        ForwardPointer(mirrorImage, vm, action, e, out _, out _);

    public static bool ForwardPointer(
        Image? mirrorImage,
        DeviceManagerViewModel? vm,
        MirrorTouchAction action,
        PointerEventArgs e,
        out double normalizedX,
        out double normalizedY)
    {
        normalizedX = 0.0;
        normalizedY = 0.0;

        if (vm is null || mirrorImage is null)
        {
            return false;
        }

        var pos = e.GetPosition(mirrorImage);
        var clampOutside = action != MirrorTouchAction.Down;
        if (!TryNormalizePointerPosition(
                mirrorImage.Bounds.Size,
                vm.EmbeddedMirrorBitmap?.PixelSize,
                pos,
                clampOutside,
                out normalizedX,
                out normalizedY))
        {
            return false;
        }

        var buttons = e.GetCurrentPoint(mirrorImage).Properties.IsLeftButtonPressed ? (ushort)1 : (ushort)0;
        _ = vm.SendEmbeddedPointerAsync(action, normalizedX, normalizedY, buttons);
        return true;
    }

    public static void ForwardWheel(
        Image? mirrorImage,
        DeviceManagerViewModel? vm,
        PointerWheelEventArgs e)
    {
        if (vm is null || mirrorImage is null)
        {
            return;
        }

        var pos = e.GetPosition(mirrorImage);
        if (!TryNormalizePointerPosition(
                mirrorImage.Bounds.Size,
                vm.EmbeddedMirrorBitmap?.PixelSize,
                pos,
                clampOutside: false,
                out var nx,
                out var ny))
        {
            return;
        }

        _ = vm.SendEmbeddedScrollGestureAsync(nx, ny, e.Delta.Y);
        e.Handled = true;
    }
}

/// <summary>
/// Tracks an active pointer-down gesture for an embedded mirror viewport with pointer capture
/// so fast drags outside the centered frame still emit <see cref="MirrorTouchAction.Up"/> cleanly.
/// </summary>
internal sealed class MirrorPointerSession
{
    private bool _isPointerDown;
    private double _lastNormalizedX;
    private double _lastNormalizedY;

    public void HandlePointerPressed(
        Image? mirrorImage,
        Control? focusHost,
        DeviceManagerViewModel? vm,
        PointerPressedEventArgs e)
    {
        focusHost?.Focus();
        if (e.GetCurrentPoint(mirrorImage).Properties.IsRightButtonPressed)
        {
            if (vm is not null)
            {
                _ = vm.SendEmbeddedHardwareKeyCommand.ExecuteAsync("4");
            }

            e.Handled = true;
            return;
        }

        if (MirrorInputHelper.ForwardPointer(mirrorImage, vm, MirrorTouchAction.Down, e, out var nx, out var ny))
        {
            _isPointerDown = true;
            _lastNormalizedX = nx;
            _lastNormalizedY = ny;
            e.Pointer.Capture(mirrorImage);
            e.Handled = true;
        }
        else
        {
            _isPointerDown = false;
        }
    }

    public void HandlePointerMoved(
        Image? mirrorImage,
        DeviceManagerViewModel? vm,
        PointerEventArgs e)
    {
        if (!_isPointerDown)
        {
            return;
        }

        if (MirrorInputHelper.ForwardPointer(mirrorImage, vm, MirrorTouchAction.Move, e, out var nx, out var ny))
        {
            _lastNormalizedX = nx;
            _lastNormalizedY = ny;
            e.Handled = true;
        }
    }

    public void HandlePointerReleased(
        Image? mirrorImage,
        DeviceManagerViewModel? vm,
        PointerReleasedEventArgs e)
    {
        if (!_isPointerDown)
        {
            return;
        }

        _isPointerDown = false;
        if (MirrorInputHelper.ForwardPointer(mirrorImage, vm, MirrorTouchAction.Up, e, out var nx, out var ny))
        {
            _lastNormalizedX = nx;
            _lastNormalizedY = ny;
        }
        else if (vm is not null)
        {
            _ = vm.SendEmbeddedPointerAsync(MirrorTouchAction.Up, _lastNormalizedX, _lastNormalizedY, buttons: 0);
        }

        if (Equals(e.Pointer.Captured, mirrorImage))
        {
            e.Pointer.Capture(null);
        }

        e.Handled = true;
    }

    public void HandlePointerCaptureLost(DeviceManagerViewModel? vm)
    {
        if (!_isPointerDown)
        {
            return;
        }

        _isPointerDown = false;
        if (vm is not null)
        {
            _ = vm.SendEmbeddedPointerAsync(MirrorTouchAction.Up, _lastNormalizedX, _lastNormalizedY, buttons: 0);
        }
    }
}
