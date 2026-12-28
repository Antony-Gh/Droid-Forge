using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using DroidForge.Core.Protocols;
using DroidForge.Desktop.Services;
using DroidForge.Desktop.ViewModels;

namespace DroidForge.Desktop.Views;

public partial class DeviceManagerView : UserControl
{
    private DeviceManagerViewModel? _hookedVm;
    private MirrorPopoutWindow? _popoutWindow;
    private readonly MirrorPointerSession _pointerSession = new();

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
            _hookedVm.EmbeddedMirrorPopoutRequested -= OnEmbeddedMirrorPopoutRequested;
            _hookedVm.EmbeddedMirrorFullScreenRequested -= OnEmbeddedMirrorFullScreenRequested;
            _hookedVm = null;
        }

        if (isAttached && DataContext is DeviceManagerViewModel vm)
        {
            _hookedVm = vm;
            _hookedVm.EmbeddedMirrorFrameRendered += OnEmbeddedMirrorFrameRendered;
            _hookedVm.EmbeddedMirrorPopoutRequested += OnEmbeddedMirrorPopoutRequested;
            _hookedVm.EmbeddedMirrorFullScreenRequested += OnEmbeddedMirrorFullScreenRequested;
        }
    }

    private void OnEmbeddedMirrorFrameRendered(object? sender, EventArgs e) =>
        EmbeddedMirrorImage?.InvalidateVisual();

    private void OnEmbeddedMirrorPopoutRequested(object? sender, EventArgs e)
    {
        if (_hookedVm is null || !_hookedVm.IsEmbeddedMirrorActive)
        {
            return;
        }

        var win = EnsurePopoutWindow();
        win.SetFullScreen(false);
        win.Activate();
    }

    private void OnEmbeddedMirrorFullScreenRequested(object? sender, EventArgs e)
    {
        if (_hookedVm is null || !_hookedVm.IsEmbeddedMirrorActive)
        {
            return;
        }

        var win = EnsurePopoutWindow();
        win.SetFullScreen(true);
        win.Activate();
    }

    private MirrorPopoutWindow EnsurePopoutWindow()
    {
        if (_popoutWindow is not null)
        {
            return _popoutWindow;
        }

        var win = new MirrorPopoutWindow
        {
            DataContext = _hookedVm,
        };
        _popoutWindow = win;
        win.Closed += (_, _) => _popoutWindow = null;

        if (TopLevel.GetTopLevel(this) is Window owner)
        {
            win.Show(owner);
        }
        else
        {
            win.Show();
        }

        return win;
    }

    private void OnMirrorPointerPressed(object? sender, PointerPressedEventArgs e) =>
        _pointerSession.HandlePointerPressed(EmbeddedMirrorImage, EmbeddedMirrorViewportFocusHost, _hookedVm, e);

    private void OnMirrorPointerMoved(object? sender, PointerEventArgs e) =>
        _pointerSession.HandlePointerMoved(EmbeddedMirrorImage, _hookedVm, e);

    private void OnMirrorPointerReleased(object? sender, PointerReleasedEventArgs e) =>
        _pointerSession.HandlePointerReleased(EmbeddedMirrorImage, _hookedVm, e);

    private void OnMirrorPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) =>
        _pointerSession.HandlePointerCaptureLost(_hookedVm);

    private void OnMirrorPointerWheelChanged(object? sender, PointerWheelEventArgs e) =>
        MirrorInputHelper.ForwardWheel(EmbeddedMirrorImage, _hookedVm, e);

    private void OnMirrorKeyDown(object? sender, KeyEventArgs e) =>
        MirrorInputHelper.HandleKeyEvent(EmbeddedMirrorViewportFocusHost, _hookedVm, MirrorKeyAction.Down, e);

    private void OnMirrorKeyUp(object? sender, KeyEventArgs e) =>
        MirrorInputHelper.HandleKeyEvent(EmbeddedMirrorViewportFocusHost, _hookedVm, MirrorKeyAction.Up, e);
}
