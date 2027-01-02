using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DroidForge.Application.Services;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Protocols;
using DroidForge.Desktop.Localization;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;

namespace DroidForge.Desktop.ViewModels;

public sealed partial class MirrorGridTileViewModel : ViewModelBase, IDisposable
{
    private bool _disposed;

    public MirrorGridTileViewModel(string serial, string displayName)
    {
        Serial = serial;
        DisplayName = displayName;
    }

    public string Serial { get; }

    [ObservableProperty]
    private string _displayName;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActionButtonLabel))]
    private bool _isActive;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private bool _isSelectedForBroadcast = true;

    [ObservableProperty]
    private string _statusText = "Idle";

    [ObservableProperty]
    private string _telemetryText = string.Empty;

    [ObservableProperty]
    private bool _hasError;

    [ObservableProperty]
    private string _errorText = string.Empty;

    [ObservableProperty]
    private WriteableBitmap? _bitmap;

    public string ActionButtonLabel => IsActive ? Strings.DevMgrGridStopTile : Strings.DevMgrGridStartTile;

    public event EventHandler? FrameRendered;

    internal bool HasFrameRenderedSubscribers => FrameRendered is not null;

    public void UpdateFrame(DecodedVideoFrame frame, long sequence)
    {
        if (_disposed || frame.Width <= 0 || frame.Height <= 0)
        {
            return;
        }

        var existing = Bitmap;
        var requiresNew = existing is null
            || existing.PixelSize.Width != frame.Width
            || existing.PixelSize.Height != frame.Height;

        var target = requiresNew
            ? new WriteableBitmap(
                new PixelSize(frame.Width, frame.Height),
                new Vector(96, 96),
                PixelFormat.Bgra8888,
                AlphaFormat.Premul)
            : existing!;

        using (var fb = target.Lock())
        {
            byte[] srcArray;
            int srcOffset;
            int srcCount;
            if (MemoryMarshal.TryGetArray(frame.BgraPixels, out var seg) && seg.Array is { } backingArray)
            {
                srcArray = backingArray;
                srcOffset = seg.Offset;
                srcCount = seg.Count;
            }
            else
            {
                srcArray = frame.BgraPixels.ToArray();
                srcOffset = 0;
                srcCount = srcArray.Length;
            }

            if (fb.RowBytes == frame.StrideBytes)
            {
                Marshal.Copy(srcArray, srcOffset, fb.Address, Math.Min(srcCount, fb.RowBytes * frame.Height));
            }
            else
            {
                var rowCopy = Math.Min(fb.RowBytes, frame.StrideBytes);
                for (var y = 0; y < frame.Height; y++)
                {
                    Marshal.Copy(
                        srcArray,
                        srcOffset + (y * frame.StrideBytes),
                        IntPtr.Add(fb.Address, y * fb.RowBytes),
                        rowCopy);
                }
            }
        }

        if (requiresNew)
        {
            Bitmap = target;
            existing?.Dispose();
        }

        TelemetryText = $"{frame.Width}×{frame.Height} • #{sequence}";
        StatusText = "Streaming";
        FrameRendered?.Invoke(this, EventArgs.Empty);
    }

    public void NotifyFrameRendered() => FrameRendered?.Invoke(this, EventArgs.Empty);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Bitmap?.Dispose();
        Bitmap = null;
    }
}

public sealed partial class DeviceManagerViewModel
{
    private readonly ConcurrentDictionary<string, CleanMirrorFrameEventArgs> _pendingGridFrames = new(StringComparer.Ordinal);
    private int _gridRenderScheduled;

    public ObservableCollection<MirrorGridTileViewModel> MirrorGridTiles { get; } = [];

    [ObservableProperty]
    private bool _isMultiMirrorGridExpanded;

    [ObservableProperty]
    private bool _isBroadcastInputEnabled = true;

    [ObservableProperty]
    private string _broadcastInputText = string.Empty;

    [ObservableProperty]
    private string _mirrorGridSummary = "0/0 online tile(s) active";

    [ObservableProperty]
    private int _activeMirrorGridCount;

    [ObservableProperty]
    private int _broadcastTargetCount;

    public bool HasMirrorGridTargets => MirrorGridTiles.Count > 0;

    public bool CanStartAllMirrorGrid => _multiDeviceMirrorService is not null && MirrorGridTiles.Any(t => !t.IsActive && !t.IsBusy);

    public bool CanStopAllMirrorGrid => _multiDeviceMirrorService is not null && MirrorGridTiles.Any(t => t.IsActive);

    public bool CanBroadcastToGrid => _multiDeviceMirrorService is not null && ActiveMirrorGridCount > 0;

    private void InitializeMirrorGrid()
    {
        if (_multiDeviceMirrorService is null)
        {
            return;
        }

        _multiDeviceMirrorService.TileFrameReceived += OnMultiMirrorTileFrameReceived;
        _multiDeviceMirrorService.TileStateChanged += OnMultiMirrorTileStateChanged;
    }

    private void DisposeMirrorGrid()
    {
        if (_multiDeviceMirrorService is not null)
        {
            _multiDeviceMirrorService.TileFrameReceived -= OnMultiMirrorTileFrameReceived;
            _multiDeviceMirrorService.TileStateChanged -= OnMultiMirrorTileStateChanged;
        }

        _pendingGridFrames.Clear();
        foreach (var tile in MirrorGridTiles)
        {
            tile.Dispose();
        }

        MirrorGridTiles.Clear();
    }

    private void SynchronizeMirrorGrid(IReadOnlyList<AndroidDevice> devices)
    {
        var onlineAdb = devices
            .Where(d => d.Engine == DeviceEngine.Adb && d.Status == DeviceStatus.Online && d.Mode == DeviceMode.System)
            .ToList();

        var existingBySerial = MirrorGridTiles.ToDictionary(t => t.Serial, StringComparer.Ordinal);
        var desiredSerials = onlineAdb.Select(d => d.Serial).ToHashSet(StringComparer.Ordinal);

        for (var i = MirrorGridTiles.Count - 1; i >= 0; i--)
        {
            var tile = MirrorGridTiles[i];
            if (!desiredSerials.Contains(tile.Serial) && !tile.IsActive)
            {
                tile.Dispose();
                MirrorGridTiles.RemoveAt(i);
            }
        }

        foreach (var dev in onlineAdb)
        {
            if (existingBySerial.TryGetValue(dev.Serial, out var existing))
            {
                existing.DisplayName = dev.DisplayName;
                existing.IsActive = _multiDeviceMirrorService?.IsTileActive(dev.Serial) == true || existing.IsActive;
            }
            else
            {
                var tile = new MirrorGridTileViewModel(dev.Serial, dev.DisplayName)
                {
                    IsActive = _multiDeviceMirrorService?.IsTileActive(dev.Serial) == true,
                };
                MirrorGridTiles.Add(tile);
            }
        }

        UpdateMirrorGridCounters();
    }

    private void UpdateMirrorGridCounters()
    {
        var active = MirrorGridTiles.Count(t => t.IsActive);
        var syncTargets = MirrorGridTiles.Count(t => t.IsActive && t.IsSelectedForBroadcast);
        ActiveMirrorGridCount = active;
        BroadcastTargetCount = syncTargets;
        MirrorGridSummary = $"{active}/{MirrorGridTiles.Count} tile(s) active • {syncTargets} sync target(s)";
        OnPropertyChanged(nameof(HasMirrorGridTargets));
        NotifyMirrorGridCommandsChanged();
    }

    private void NotifyMirrorGridCommandsChanged()
    {
        OnPropertyChanged(nameof(CanStartAllMirrorGrid));
        OnPropertyChanged(nameof(CanStopAllMirrorGrid));
        OnPropertyChanged(nameof(CanBroadcastToGrid));
        StartAllMirrorGridCommand.NotifyCanExecuteChanged();
        StopAllMirrorGridCommand.NotifyCanExecuteChanged();
        BroadcastGridHardwareKeyCommand.NotifyCanExecuteChanged();
        BroadcastGridTextCommand.NotifyCanExecuteChanged();
        BroadcastGridClipboardPasteCommand.NotifyCanExecuteChanged();
        BroadcastGridDisplayPowerCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    public void ToggleMultiMirrorGrid() => IsMultiMirrorGridExpanded = !IsMultiMirrorGridExpanded;

    [RelayCommand]
    public async Task ToggleMirrorGridTileAsync(MirrorGridTileViewModel? tile)
    {
        if (tile is null || _multiDeviceMirrorService is null || tile.IsBusy)
        {
            return;
        }

        tile.IsBusy = true;
        NotifyMirrorGridCommandsChanged();
        try
        {
            if (tile.IsActive)
            {
                await _multiDeviceMirrorService.StopTileAsync(tile.Serial).ConfigureAwait(true);
                tile.IsActive = false;
                tile.StatusText = "Stopped";
            }
            else
            {
                IsMultiMirrorGridExpanded = true;
                tile.HasError = false;
                tile.ErrorText = string.Empty;
                tile.StatusText = "Connecting...";
                var res = await _multiDeviceMirrorService.StartTileAsync(tile.Serial).ConfigureAwait(true);
                if (res.IsSuccess)
                {
                    tile.IsActive = true;
                    tile.StatusText = "Streaming (awaiting frame...)";
                }
                else
                {
                    tile.IsActive = false;
                    tile.HasError = true;
                    tile.ErrorText = res.Error.Message;
                    tile.StatusText = "Failed";
                    _workspace.Notify($"{tile.DisplayName}: {res.Error.Message}", NotificationTone.Error);
                }
            }
        }
        finally
        {
            tile.IsBusy = false;
            UpdateMirrorGridCounters();
        }
    }

    [RelayCommand(CanExecute = nameof(CanStartAllMirrorGrid))]
    public async Task StartAllMirrorGridAsync()
    {
        if (_multiDeviceMirrorService is null)
        {
            return;
        }

        IsMultiMirrorGridExpanded = true;
        var candidates = MirrorGridTiles
            .Where(t => !t.IsActive && !t.IsBusy)
            .Take(MultiDeviceMirrorService.MaxConcurrentTiles - ActiveMirrorGridCount)
            .ToList();

        if (candidates.Count == 0)
        {
            return;
        }

        using var busy = _workspace.BeginBusyOperation(
            Strings.BusyStartingMirrorGridTitle,
            string.Format(Strings.BusyStartingMirrorGridDetailFormat, candidates.Count),
            0);

        var started = 0;
        for (var i = 0; i < candidates.Count; i++)
        {
            var tile = candidates[i];
            busy.ReportProgress(
                string.Format(Strings.BusyConnectingMirrorDetailFormat, tile.DisplayName),
                ((i + 1) * 100.0) / candidates.Count);

            tile.IsBusy = true;
            tile.HasError = false;
            tile.ErrorText = string.Empty;
            tile.StatusText = "Connecting...";
            try
            {
                var res = await _multiDeviceMirrorService.StartTileAsync(tile.Serial).ConfigureAwait(true);
                if (res.IsSuccess)
                {
                    tile.IsActive = true;
                    tile.StatusText = "Streaming (awaiting frame...)";
                    started++;
                }
                else
                {
                    tile.IsActive = false;
                    tile.HasError = true;
                    tile.ErrorText = res.Error.Message;
                    tile.StatusText = "Error";
                }
            }
            finally
            {
                tile.IsBusy = false;
            }
        }

        UpdateMirrorGridCounters();
        _workspace.Notify(
            $"Multi-device mirror grid started {started}/{candidates.Count} tile(s).",
            started > 0 ? NotificationTone.Success : NotificationTone.Warning);
    }

    [RelayCommand(CanExecute = nameof(CanStopAllMirrorGrid))]
    public async Task StopAllMirrorGridAsync()
    {
        if (_multiDeviceMirrorService is null)
        {
            return;
        }

        await _multiDeviceMirrorService.StopAllAsync().ConfigureAwait(true);
        foreach (var tile in MirrorGridTiles)
        {
            tile.IsActive = false;
            tile.IsBusy = false;
            tile.StatusText = "Stopped";
            tile.TelemetryText = string.Empty;
        }

        UpdateMirrorGridCounters();
    }

    private string[] ResolveBroadcastSerials(string? originSerial = null)
    {
        if (IsBroadcastInputEnabled)
        {
            var selected = MirrorGridTiles
                .Where(t => t.IsActive && t.IsSelectedForBroadcast)
                .Select(t => t.Serial)
                .ToList();
            if (!string.IsNullOrWhiteSpace(originSerial) && !selected.Contains(originSerial, StringComparer.Ordinal))
            {
                selected.Add(originSerial);
            }

            if (selected.Count > 0)
            {
                return [.. selected];
            }
        }

        if (!string.IsNullOrWhiteSpace(originSerial))
        {
            return [originSerial];
        }

        return MirrorGridTiles.Where(t => t.IsActive).Select(t => t.Serial).ToArray();
    }

    [RelayCommand(CanExecute = nameof(CanBroadcastToGrid))]
    public async Task BroadcastGridHardwareKeyAsync(string? keyCodeText)
    {
        if (_multiDeviceMirrorService is null || !int.TryParse(keyCodeText, out var keyCode) || keyCode < 0)
        {
            return;
        }

        var targets = ResolveBroadcastSerials();
        await _multiDeviceMirrorService.BroadcastControlAsync(
            targets,
            new MirrorKeyControlMessage(MirrorKeyAction.Down, keyCode, 0, 0, 0)).ConfigureAwait(false);
        await _multiDeviceMirrorService.BroadcastControlAsync(
            targets,
            new MirrorKeyControlMessage(MirrorKeyAction.Up, keyCode, 0, 0, 0)).ConfigureAwait(false);
    }

    [RelayCommand(CanExecute = nameof(CanBroadcastToGrid))]
    public async Task BroadcastGridTextAsync()
    {
        if (_multiDeviceMirrorService is null || string.IsNullOrEmpty(BroadcastInputText))
        {
            return;
        }

        var targets = ResolveBroadcastSerials();
        var res = await _multiDeviceMirrorService.BroadcastControlAsync(
            targets,
            new MirrorTextControlMessage(BroadcastInputText)).ConfigureAwait(true);

        if (res.IsSuccess && res.Value.SucceededCount > 0)
        {
            BroadcastInputText = string.Empty;
        }
        else if (!res.IsSuccess)
        {
            _workspace.Notify(res.Error.Message, NotificationTone.Warning);
        }
    }

    [RelayCommand(CanExecute = nameof(CanBroadcastToGrid))]
    public async Task BroadcastGridClipboardPasteAsync()
    {
        if (_multiDeviceMirrorService is null || string.IsNullOrEmpty(BroadcastInputText))
        {
            return;
        }

        var targets = ResolveBroadcastSerials();
        var res = await _multiDeviceMirrorService.BroadcastControlAsync(
            targets,
            new MirrorSetClipboardControlMessage(PasteAfterSet: true, BroadcastInputText)).ConfigureAwait(true);

        if (res.IsSuccess && res.Value.SucceededCount > 0)
        {
            BroadcastInputText = string.Empty;
        }
        else if (!res.IsSuccess)
        {
            _workspace.Notify(res.Error.Message, NotificationTone.Warning);
        }
    }

    [RelayCommand(CanExecute = nameof(CanBroadcastToGrid))]
    public async Task BroadcastGridDisplayPowerAsync(string? stateText)
    {
        if (_multiDeviceMirrorService is null)
        {
            return;
        }

        var powerOn = string.Equals(stateText, "on", StringComparison.OrdinalIgnoreCase);
        var targets = ResolveBroadcastSerials();
        await _multiDeviceMirrorService.BroadcastControlAsync(
            targets,
            new MirrorDisplayPowerControlMessage(powerOn)).ConfigureAwait(false);
    }

    public Task SendGridTilePointerAsync(
        MirrorGridTileViewModel? tile,
        MirrorTouchAction action,
        double normalizedX,
        double normalizedY,
        ushort buttons)
    {
        if (_multiDeviceMirrorService is null || tile is null || !tile.IsActive)
        {
            return Task.CompletedTask;
        }

        var targets = ResolveBroadcastSerials(tile.Serial);
        return _multiDeviceMirrorService.BroadcastNormalizedTouchAsync(targets, action, normalizedX, normalizedY, buttons);
    }

    public Task SendGridTileScrollAsync(
        MirrorGridTileViewModel? tile,
        double normalizedX,
        double normalizedY,
        double wheelDeltaY)
    {
        if (_multiDeviceMirrorService is null || tile is null || !tile.IsActive)
        {
            return Task.CompletedTask;
        }

        var targets = ResolveBroadcastSerials(tile.Serial);
        return _multiDeviceMirrorService.BroadcastNormalizedScrollAsync(targets, normalizedX, normalizedY, wheelDeltaY);
    }

    private void OnMultiMirrorTileFrameReceived(object? sender, CleanMirrorFrameEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        _pendingGridFrames[e.DeviceSerial] = e;
        if (Interlocked.CompareExchange(ref _gridRenderScheduled, 1, 0) == 0)
        {
            _dispatcher.Post(RenderPendingGridFrames);
        }
    }

    private void RenderPendingGridFrames()
    {
        Interlocked.Exchange(ref _gridRenderScheduled, 0);
        if (_disposed)
        {
            _pendingGridFrames.Clear();
            return;
        }

        foreach (var key in _pendingGridFrames.Keys.ToList())
        {
            if (!_pendingGridFrames.TryRemove(key, out var e))
            {
                continue;
            }

            var tile = MirrorGridTiles.FirstOrDefault(t => string.Equals(t.Serial, e.DeviceSerial, StringComparison.Ordinal));
            tile?.UpdateFrame(e.Frame, e.FrameSequence);
        }
    }

    private void OnMultiMirrorTileStateChanged(object? sender, MultiDeviceTileStatusChangedEventArgs e)
    {
        if (!e.IsActive)
        {
            _pendingGridFrames.TryRemove(e.Serial, out _);
        }

        _dispatcher.Post(() =>
        {
            if (_disposed)
            {
                return;
            }

            var tile = MirrorGridTiles.FirstOrDefault(t => string.Equals(t.Serial, e.Serial, StringComparison.Ordinal));
            if (tile is not null)
            {
                tile.IsActive = e.IsActive;
                tile.StatusText = e.StatusText;
                tile.HasError = !string.IsNullOrWhiteSpace(e.ErrorMessage);
                tile.ErrorText = e.ErrorMessage ?? string.Empty;
            }

            UpdateMirrorGridCounters();
        });
    }
}
