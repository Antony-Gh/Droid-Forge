using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using DroidForge.Core.Protocols;
using DroidForge.Desktop.Services;
using DroidForge.Desktop.ViewModels;

namespace DroidForge.Desktop.Views;

public partial class DeviceManagerView : UserControl
{
    private DeviceManagerViewModel? _hookedVm;
    private MirrorPopoutWindow? _popoutWindow;
    private readonly MirrorPointerSession _pointerSession = new();
    private readonly Dictionary<Image, (MirrorGridTileViewModel Tile, EventHandler Handler)> _gridTileFrameSubscriptions = [];
    private bool _gridTilePointerDown;
    private MirrorGridTileViewModel? _activeGridTile;
    private double _lastGridNormX;
    private double _lastGridNormY;

    public DeviceManagerView()
    {
        InitializeComponent();
        DataContextChanged += OnViewDataContextChanged;
        AttachedToVisualTree += OnAttachedToVisualTree;
        DetachedFromVisualTree += OnDetachedFromVisualTree;

        if (EmbeddedMirrorViewportFocusHost is not null)
        {
            EmbeddedMirrorViewportFocusHost.AddHandler(DragDrop.DragOverEvent, OnMirrorDragOver);
            EmbeddedMirrorViewportFocusHost.AddHandler(DragDrop.DragLeaveEvent, OnMirrorDragLeave);
            EmbeddedMirrorViewportFocusHost.AddHandler(DragDrop.DropEvent, OnMirrorDrop);
        }
    }

    private void OnViewDataContextChanged(object? sender, EventArgs e) =>
        SyncHookedViewModel(isAttached: this.VisualRoot is not null);

    private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e) =>
        SyncHookedViewModel(isAttached: true);

    private void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        DetachAllGridTileFrameSubscriptions();
        SyncHookedViewModel(isAttached: false);
    }

    private void SyncHookedViewModel(bool isAttached)
    {
        if (_hookedVm is not null)
        {
            _hookedVm.EmbeddedMirrorFrameRendered -= OnEmbeddedMirrorFrameRendered;
            _hookedVm.EmbeddedMirrorPopoutRequested -= OnEmbeddedMirrorPopoutRequested;
            _hookedVm.EmbeddedMirrorFullScreenRequested -= OnEmbeddedMirrorFullScreenRequested;
            _hookedVm.EmbeddedMirrorSessionEndedRequested -= OnEmbeddedMirrorSessionEndedRequested;
            _hookedVm = null;
        }

        if (isAttached && DataContext is DeviceManagerViewModel vm)
        {
            _hookedVm = vm;
            _hookedVm.EmbeddedMirrorFrameRendered += OnEmbeddedMirrorFrameRendered;
            _hookedVm.EmbeddedMirrorPopoutRequested += OnEmbeddedMirrorPopoutRequested;
            _hookedVm.EmbeddedMirrorFullScreenRequested += OnEmbeddedMirrorFullScreenRequested;
            _hookedVm.EmbeddedMirrorSessionEndedRequested += OnEmbeddedMirrorSessionEndedRequested;
        }
    }

    private void OnEmbeddedMirrorSessionEndedRequested(object? sender, EventArgs e)
    {
        if (_popoutWindow is { } win)
        {
            _popoutWindow = null;
            win.Close();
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
        _hookedVm.IsEmbeddedMirrorPoppedOut = true;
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
        _hookedVm.IsEmbeddedMirrorPoppedOut = true;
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

        var capturedOwner = TopLevel.GetTopLevel(this) as Window;
        EventHandler? ownerClosedHandler = null;
        if (capturedOwner is not null)
        {
            ownerClosedHandler = (_, _) => win.Close();
            capturedOwner.Closed += ownerClosedHandler;
        }

        win.Closed += (_, _) =>
        {
            if (ownerClosedHandler is not null && capturedOwner is not null)
            {
                capturedOwner.Closed -= ownerClosedHandler;
            }

            if (ReferenceEquals(_popoutWindow, win))
            {
                _popoutWindow = null;
            }
        };

        // Open as an independent unowned top-level window so Windows minimizes it cleanly to the taskbar
        // instead of shrinking it into a floating owned-window bar overlapping the PC screen.
        win.Show();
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

    private void OnMirrorTextInput(object? sender, TextInputEventArgs e) =>
        MirrorInputHelper.HandleTextInput(_hookedVm, e);

    private void OnMirrorDragOver(object? sender, DragEventArgs e) =>
        MirrorInputHelper.HandleViewportDragOver(EmbeddedMirrorViewportFocusHost, _hookedVm, e);

    private void OnMirrorDragLeave(object? sender, RoutedEventArgs e) =>
        MirrorInputHelper.HandleViewportDragLeave(EmbeddedMirrorViewportFocusHost);

    private void OnMirrorDrop(object? sender, DragEventArgs e) =>
        MirrorInputHelper.HandleViewportDrop(EmbeddedMirrorViewportFocusHost, _hookedVm, e);

    internal int GridTileFrameSubscriptionCount => _gridTileFrameSubscriptions.Count;

    private void OnGridTileImageAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is Image img)
        {
            BindGridTileImage(img, isAttached: true);
        }
    }

    private void OnGridTileImageDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is Image img)
        {
            BindGridTileImage(img, isAttached: false);
        }
    }

    private void OnGridTileImageDataContextChanged(object? sender, EventArgs e)
    {
        if (sender is Image img)
        {
            BindGridTileImage(img, isAttached: TopLevel.GetTopLevel(img) is not null);
        }
    }

    private void BindGridTileImage(Image img, bool isAttached)
    {
        if (_gridTileFrameSubscriptions.Remove(img, out var existing))
        {
            existing.Tile.FrameRendered -= existing.Handler;
        }

        if (!isAttached)
        {
            return;
        }

        if ((img.Tag as MirrorGridTileViewModel ?? img.DataContext as MirrorGridTileViewModel) is { } tile)
        {
            EventHandler handler = (_, _) => img.InvalidateVisual();
            tile.FrameRendered += handler;
            _gridTileFrameSubscriptions[img] = (tile, handler);
        }
    }

    private void DetachAllGridTileFrameSubscriptions()
    {
        foreach (var (tile, handler) in _gridTileFrameSubscriptions.Values)
        {
            tile.FrameRendered -= handler;
        }

        _gridTileFrameSubscriptions.Clear();
    }

    private void OnGridTilePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Image img || img.Tag is not MirrorGridTileViewModel tile || _hookedVm is null || !tile.IsActive)
        {
            return;
        }

        if (e.GetCurrentPoint(img).Properties.IsRightButtonPressed)
        {
            _ = _hookedVm.BroadcastGridHardwareKeyCommand.ExecuteAsync("4");
            e.Handled = true;
            return;
        }

        var pos = e.GetPosition(img);
        if (MirrorInputHelper.TryNormalizePointerPosition(img.Bounds.Size, tile.Bitmap?.PixelSize, pos, clampOutside: false, out var nx, out var ny))
        {
            _gridTilePointerDown = true;
            _activeGridTile = tile;
            _lastGridNormX = nx;
            _lastGridNormY = ny;
            var buttons = e.GetCurrentPoint(img).Properties.IsLeftButtonPressed ? (ushort)1 : (ushort)0;
            _ = _hookedVm.SendGridTilePointerAsync(tile, MirrorTouchAction.Down, nx, ny, buttons);
            e.Pointer.Capture(img);
            e.Handled = true;
        }
    }

    private void OnGridTilePointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_gridTilePointerDown || sender is not Image img || img.Tag is not MirrorGridTileViewModel tile || !ReferenceEquals(tile, _activeGridTile) || _hookedVm is null)
        {
            return;
        }

        var pos = e.GetPosition(img);
        if (MirrorInputHelper.TryNormalizePointerPosition(img.Bounds.Size, tile.Bitmap?.PixelSize, pos, clampOutside: true, out var nx, out var ny))
        {
            _lastGridNormX = nx;
            _lastGridNormY = ny;
            var buttons = e.GetCurrentPoint(img).Properties.IsLeftButtonPressed ? (ushort)1 : (ushort)0;
            _ = _hookedVm.SendGridTilePointerAsync(tile, MirrorTouchAction.Move, nx, ny, buttons);
            e.Handled = true;
        }
    }

    private void OnGridTilePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_gridTilePointerDown || sender is not Image img)
        {
            return;
        }

        var tile = _activeGridTile;
        _gridTilePointerDown = false;
        _activeGridTile = null;
        if (tile is not null && _hookedVm is not null)
        {
            var pos = e.GetPosition(img);
            if (MirrorInputHelper.TryNormalizePointerPosition(img.Bounds.Size, tile.Bitmap?.PixelSize, pos, clampOutside: true, out var nx, out var ny))
            {
                _lastGridNormX = nx;
                _lastGridNormY = ny;
            }

            _ = _hookedVm.SendGridTilePointerAsync(tile, MirrorTouchAction.Up, _lastGridNormX, _lastGridNormY, buttons: 0);
        }

        if (Equals(e.Pointer.Captured, img))
        {
            e.Pointer.Capture(null);
        }

        e.Handled = true;
    }

    private void OnGridTilePointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_gridTilePointerDown)
        {
            return;
        }

        var tile = _activeGridTile;
        _gridTilePointerDown = false;
        _activeGridTile = null;
        if (tile is not null && _hookedVm is not null)
        {
            _ = _hookedVm.SendGridTilePointerAsync(tile, MirrorTouchAction.Up, _lastGridNormX, _lastGridNormY, buttons: 0);
        }
    }

    private void OnGridTilePointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (sender is not Image img || img.Tag is not MirrorGridTileViewModel tile || _hookedVm is null || !tile.IsActive)
        {
            return;
        }

        var pos = e.GetPosition(img);
        if (MirrorInputHelper.TryNormalizePointerPosition(img.Bounds.Size, tile.Bitmap?.PixelSize, pos, clampOutside: false, out var nx, out var ny))
        {
            _ = _hookedVm.SendGridTileScrollAsync(tile, nx, ny, e.Delta.Y);
            e.Handled = true;
        }
    }
}
