using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DroidLab.Application.Services;
using DroidLab.Application.UseCases;
using DroidLab.Core.Enums;
using DroidLab.Core.Models;
using DroidLab.Desktop.Navigation;
using DroidLab.Desktop.Services;
using DroidLab.Platform.Abstractions;

namespace DroidLab.Desktop.ViewModels;

public sealed partial class ConnectionCenterViewModel : ViewModelBase, IDisposable
{
    private readonly IDeviceRegistry _deviceRegistry;
    private readonly IDeviceMaintenanceService _maintenanceService;
    private readonly IDiagnosticsService _diagnosticsService;
    private readonly IPlatformService _platformService;
    private readonly IWorkspaceContext _workspace;
    private readonly IUiDispatcher _dispatcher;

    [ObservableProperty]
    private string _hostOsSummary = string.Empty;

    [ObservableProperty]
    private string _adbStatus = string.Empty;

    [ObservableProperty]
    private string _adbVersion = string.Empty;

    [ObservableProperty]
    private string _adbPath = string.Empty;

    [ObservableProperty]
    private string _adbSource = string.Empty;

    [ObservableProperty]
    private bool _isAdbAvailable;

    [ObservableProperty]
    private string _fastbootStatus = string.Empty;

    [ObservableProperty]
    private string _fastbootVersion = string.Empty;

    [ObservableProperty]
    private string _fastbootPath = string.Empty;

    [ObservableProperty]
    private string _fastbootSource = string.Empty;

    [ObservableProperty]
    private bool _isFastbootAvailable;

    [ObservableProperty]
    private bool _isAdvancedMode;

    public ConnectionCenterViewModel(
        IDeviceRegistry deviceRegistry,
        IDeviceMaintenanceService maintenanceService,
        IDiagnosticsService diagnosticsService,
        IPlatformService platformService,
        IWorkspaceContext workspace,
        IUiDispatcher dispatcher)
    {
        _deviceRegistry = deviceRegistry ?? throw new ArgumentNullException(nameof(deviceRegistry));
        _maintenanceService = maintenanceService ?? throw new ArgumentNullException(nameof(maintenanceService));
        _diagnosticsService = diagnosticsService ?? throw new ArgumentNullException(nameof(diagnosticsService));
        _platformService = platformService ?? throw new ArgumentNullException(nameof(platformService));
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));

        HostOsSummary = $"{_platformService.OperatingSystem} — {_platformService.OperatingSystemDescription}";
        TroubleshootingHints = _platformService.GetConnectionTroubleshootingHints();
        PlatformLimitations = _platformService.GetKnownLimitations();

        _deviceRegistry.StateChanged += OnExternalChanged;
        _workspace.ModeChanged += OnExternalChanged;
        _workspace.PrivacyChanged += OnExternalChanged;

        Synchronize();
    }

    public IReadOnlyList<string> TroubleshootingHints { get; }

    public IReadOnlyList<string> PlatformLimitations { get; }

    public ObservableCollection<DeviceDiagnostic> Diagnostics { get; } = [];

    public ObservableCollection<string> SearchedLocations { get; } = [];

    [RelayCommand]
    private async Task RedetectToolsAsync()
    {
        var (_, outcome) = await _maintenanceService.RedetectToolsAsync().ConfigureAwait(true);
        if (outcome.IsSuccess)
        {
            _workspace.Notify("Platform tools re-evaluated.", NotificationTone.Success);
        }
        else
        {
            _workspace.Notify(outcome.Error.Message, NotificationTone.Error);
        }
    }

    [RelayCommand]
    private async Task StartAdbServerAsync()
    {
        var (_, outcome) = await _maintenanceService.StartAdbServerAsync().ConfigureAwait(true);
        if (outcome.IsSuccess)
        {
            _workspace.Notify("ADB server is running.", NotificationTone.Success);
        }
        else
        {
            _workspace.Notify(outcome.Error.Message, NotificationTone.Error);
        }
    }

    [RelayCommand]
    private async Task RestartAdbServerAsync()
    {
        var (_, outcome) = await _maintenanceService.RestartAdbServerAsync().ConfigureAwait(true);
        if (outcome.IsSuccess)
        {
            _workspace.Notify("ADB server restarted and devices refreshed.", NotificationTone.Success);
        }
        else if (outcome.Error.Code != ErrorCode.ConfirmationDeclined)
        {
            _workspace.Notify(outcome.Error.Message, NotificationTone.Error);
        }
    }

    [RelayCommand]
    private void OpenSettings() => _workspace.NavigateTo(Modules.NavigationSectionId.Settings);

    public void Dispose()
    {
        _deviceRegistry.StateChanged -= OnExternalChanged;
        _workspace.ModeChanged -= OnExternalChanged;
        _workspace.PrivacyChanged -= OnExternalChanged;
    }

    private void OnExternalChanged(object? sender, EventArgs e) => _dispatcher.Post(Synchronize);

    private void Synchronize()
    {
        var state = _deviceRegistry.ConnectionState;
        IsAdvancedMode = _workspace.IsAdvancedMode;

        IsAdbAvailable = state.AdbTool.IsAvailable;
        AdbStatus = state.AdbTool.Status.ToString();
        AdbVersion = state.AdbTool.Version is { } av
            ? state.AdbTool.ProtocolVersion is { } pv ? $"{av} (protocol {pv})" : av
            : "Unavailable";
        AdbPath = state.AdbTool.Path ?? "Not resolved";
        AdbSource = state.AdbTool.Source.ToString();

        IsFastbootAvailable = state.FastbootTool.IsAvailable;
        FastbootStatus = state.FastbootTool.Status.ToString();
        FastbootVersion = state.FastbootTool.Version ?? "Unavailable";
        FastbootPath = state.FastbootTool.Path ?? "Not resolved";
        FastbootSource = state.FastbootTool.Source.ToString();

        Diagnostics.Clear();
        foreach (var diag in _diagnosticsService.Evaluate(state, _deviceRegistry.Devices, _workspace.MaskSerialNumbers))
        {
            Diagnostics.Add(diag);
        }

        SearchedLocations.Clear();
        foreach (var loc in state.AdbTool.SearchedLocations)
        {
            SearchedLocations.Add(loc);
        }
    }
}
