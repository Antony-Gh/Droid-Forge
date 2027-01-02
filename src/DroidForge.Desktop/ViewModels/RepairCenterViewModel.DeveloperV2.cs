using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;

namespace DroidForge.Desktop.ViewModels;

public sealed partial class RepairCenterViewModel
{
    private IReadOnlyList<UiHierarchyNode> _allUiHierarchyNodes = [];

    [ObservableProperty]
    private bool _isDeveloperToolsTab;

    [ObservableProperty]
    private string _profilePackageInput = string.Empty;

    [ObservableProperty]
    private string _appProfileSummary = "Enter a running package ID (e.g. com.android.settings) and click 'Profile App'.";

    [ObservableProperty]
    private string _appProfileDetail = string.Empty;

    [ObservableProperty]
    private string _frameJankSummary = "Enter a package ID and click 'Frame Jank' to sample UI frame percentiles (dumpsys gfxinfo).";

    [ObservableProperty]
    private string _frameJankDetail = string.Empty;

    private FrameJankReport? _lastFrameJank;

    public IReadOnlyList<PerfettoTracePreset> PerfettoPresets { get; } = Enum.GetValues<PerfettoTracePreset>();

    [ObservableProperty]
    private PerfettoTracePreset _selectedPerfettoPreset = PerfettoTracePreset.UiRendering;

    [ObservableProperty]
    private decimal? _perfettoDurationSeconds = 10;

    [ObservableProperty]
    private decimal? _perfettoBufferMb = 16;

    [ObservableProperty]
    private string _perfettoStatusText = "Record a bounded Android 10+ system trace (.perfetto-trace) without shell root.";

    [ObservableProperty]
    private string _deepLinkUriInput = string.Empty;

    [ObservableProperty]
    private string _deepLinkPackageInput = string.Empty;

    [ObservableProperty]
    private bool _filterClickableUiOnly;

    [ObservableProperty]
    private string _uiHierarchySummary = "Click 'Dump UI Hierarchy' to inspect live view bounds, IDs, and click targets.";

    public ObservableCollection<UiHierarchyNode> UiHierarchyNodes { get; } = [];

    public bool IsLogcatInspectorTab => !IsDeveloperToolsTab;

    public bool HasAppProfileDetail => !string.IsNullOrWhiteSpace(AppProfileDetail);

    public bool HasFrameJankDetail => !string.IsNullOrWhiteSpace(FrameJankDetail);

    public bool HasUiHierarchyNodes => UiHierarchyNodes.Count > 0;

    partial void OnIsDeveloperToolsTabChanged(bool value) => OnPropertyChanged(nameof(IsLogcatInspectorTab));
    partial void OnFilterClickableUiOnlyChanged(bool value) => RebuildFilteredUiNodes();
    partial void OnAppProfileDetailChanged(string value) => OnPropertyChanged(nameof(HasAppProfileDetail));
    partial void OnFrameJankDetailChanged(string value) => OnPropertyChanged(nameof(HasFrameJankDetail));

    [RelayCommand]
    public void SelectRightInspectorTab(string? tab) =>
        IsDeveloperToolsTab = string.Equals(tab, "dev", StringComparison.OrdinalIgnoreCase);

    [RelayCommand(CanExecute = nameof(CanRunDeviceChecks))]
    public async Task ProfileAppAsync()
    {
        if (string.IsNullOrWhiteSpace(_activeSerial) || IsBusy)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(ProfilePackageInput))
        {
            SetFeedback("Enter an Android package ID before profiling.", NotificationTone.Error);
            return;
        }

        IsBusy = true;
        try
        {
            var res = await _repairService.ProfileAppAsync(_activeSerial, ProfilePackageInput.Trim()).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                if (res.IsSuccess)
                {
                    var p = res.Value;
                    AppProfileSummary = p.Summary;
                    var netPart = string.IsNullOrWhiteSpace(p.NetworkSummary) ? string.Empty : $"\nNet: {p.NetworkSummary}";
                    AppProfileDetail = $"{p.RawMeminfoExcerpt}{netPart}".Trim();
                    SetFeedback($"Profiled {p.PackageName}.", NotificationTone.Success);
                }
                else
                {
                    SetFeedback(res.Error.Message, NotificationTone.Error);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            _dispatcher.Post(() => IsBusy = false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunDeviceChecks))]
    public async Task LaunchDeepLinkAsync()
    {
        if (string.IsNullOrWhiteSpace(_activeSerial) || IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var pkg = string.IsNullOrWhiteSpace(DeepLinkPackageInput) ? null : DeepLinkPackageInput.Trim();
            var res = await _repairService.LaunchDeepLinkAsync(_activeSerial, DeepLinkUriInput, pkg).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                if (res.IsSuccess)
                {
                    SetFeedback($"Launched deep-link: {res.Value}", NotificationTone.Success);
                    _workspace.Notify("Deep-link launched on device.", NotificationTone.Success);
                }
                else if (res.Error.Code != ErrorCode.ConfirmationDeclined)
                {
                    SetFeedback(res.Error.Message, NotificationTone.Error);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            _dispatcher.Post(() => IsBusy = false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunDeviceChecks))]
    public async Task DumpUiHierarchyAsync()
    {
        if (string.IsNullOrWhiteSpace(_activeSerial) || IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var res = await _repairService.DumpUiHierarchyAsync(_activeSerial).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                if (res.IsSuccess)
                {
                    _allUiHierarchyNodes = res.Value.Nodes;
                    UiHierarchySummary = res.Value.Summary;
                    RebuildFilteredUiNodes();
                    SetFeedback(res.Value.Summary, NotificationTone.Success);
                }
                else
                {
                    SetFeedback(res.Error.Message, NotificationTone.Error);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            _dispatcher.Post(() => IsBusy = false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunDeviceChecks))]
    public async Task TapUiNodeAsync(UiHierarchyNode? node)
    {
        if (node is null || string.IsNullOrWhiteSpace(_activeSerial) || IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var res = await _repairService.TapUiNodeAsync(_activeSerial, node).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                if (res.IsSuccess)
                {
                    SetFeedback($"{res.Value} ({node.DisplaySummary})", NotificationTone.Success);
                    _workspace.Notify(res.Value, NotificationTone.Success);
                }
                else
                {
                    SetFeedback(res.Error.Message, NotificationTone.Error);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            _dispatcher.Post(() => IsBusy = false);
        }
    }

    private void RebuildFilteredUiNodes()
    {
        UiHierarchyNodes.Clear();
        foreach (var node in _allUiHierarchyNodes)
        {
            if (FilterClickableUiOnly && !node.Clickable)
            {
                continue;
            }

            UiHierarchyNodes.Add(node);
        }

        OnPropertyChanged(nameof(HasUiHierarchyNodes));
    }

    [RelayCommand(CanExecute = nameof(CanRunDeviceChecks))]
    public async Task CaptureFrameJankAsync()
    {
        if (string.IsNullOrWhiteSpace(_activeSerial) || IsBusy)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(ProfilePackageInput))
        {
            SetFeedback("Enter an Android package ID before capturing frame jank.", NotificationTone.Error);
            return;
        }

        IsBusy = true;
        try
        {
            var res = await _repairService.CaptureFrameJankAsync(_activeSerial, ProfilePackageInput.Trim()).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                if (res.IsSuccess)
                {
                    _lastFrameJank = res.Value;
                    FrameJankSummary = res.Value.Summary;
                    FrameJankDetail = res.Value.RawExcerpt;
                    SetFeedback(res.Value.Summary, res.Value.JankyPercent >= 15.0 ? NotificationTone.Warning : NotificationTone.Success);
                    NotifyCommandStates();
                }
                else
                {
                    SetFeedback(res.Error.Message, NotificationTone.Error);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            _dispatcher.Post(() => IsBusy = false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunDeviceChecks))]
    public async Task CapturePerfettoTraceAsync()
    {
        if (string.IsNullOrWhiteSpace(_activeSerial) || IsBusy)
        {
            return;
        }

        var suggested = $"droidforge_trace_{SelectedPerfettoPreset}_{DateTime.Now:yyyyMMdd_HHmmss}.perfetto-trace";
        var path = await _filePicker.PickSaveFileAsync("Save Perfetto System Trace", suggested, "perfetto-trace", "Perfetto Trace (*.perfetto-trace)").ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var durationSec = (int)Math.Clamp(PerfettoDurationSeconds ?? 10m, 5m, 30m);
        var bufferMb = (int)Math.Clamp(PerfettoBufferMb ?? 16m, 4m, 64m);
        using var cts = new CancellationTokenSource();

        IsBusy = true;
        try
        {
            using var busy = _workspace.BeginBusyOperation(
                Localization.Strings.BusyPerfettoTitle,
                string.Format(Localization.Strings.BusyPerfettoDetailFormat, SelectedPerfettoPreset, durationSec, bufferMb),
                progressPercent: null,
                onCancel: cts.Cancel);

            var res = await _repairService.CapturePerfettoTraceAsync(
                _activeSerial,
                SelectedPerfettoPreset,
                durationSec,
                bufferMb,
                path,
                cts.Token).ConfigureAwait(false);

            await DispatchAsync(() =>
            {
                if (res.IsSuccess)
                {
                    PerfettoStatusText = res.Value.Summary;
                    SetFeedback(res.Value.Summary, NotificationTone.Success);
                    _workspace.Notify("Perfetto trace captured and pulled cleanly.", NotificationTone.Success);
                }
                else if (res.Error.Code == ErrorCode.Cancelled || cts.IsCancellationRequested)
                {
                    PerfettoStatusText = "Perfetto capture cancelled (remote temp trace cleaned up).";
                    SetFeedback(PerfettoStatusText, NotificationTone.Info);
                }
                else
                {
                    PerfettoStatusText = res.Error.Message;
                    SetFeedback(res.Error.Message, NotificationTone.Error);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            _dispatcher.Post(() => IsBusy = false);
        }
    }

    private void NotifyDeveloperV2CommandsChanged()
    {
        ProfileAppCommand.NotifyCanExecuteChanged();
        CaptureFrameJankCommand.NotifyCanExecuteChanged();
        CapturePerfettoTraceCommand.NotifyCanExecuteChanged();
        LaunchDeepLinkCommand.NotifyCanExecuteChanged();
        DumpUiHierarchyCommand.NotifyCanExecuteChanged();
    }
}
