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
