using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DroidLab.Application.Services;
using DroidLab.Application.UseCases;
using DroidLab.Core.Enums;
using DroidLab.Core.Models;
using DroidLab.Desktop.Converters;
using DroidLab.Desktop.Navigation;
using DroidLab.Desktop.Services;

namespace DroidLab.Desktop.ViewModels;

public sealed partial class DeviceManagerViewModel : ViewModelBase, IDisposable
{
    private readonly IDeviceRegistry _deviceRegistry;
    private readonly IDeviceMaintenanceService _maintenanceService;
    private readonly IWorkspaceContext _workspace;
    private readonly IUiDispatcher _dispatcher;

    private IReadOnlyList<DeviceProperty> _allProperties = [];

    [ObservableProperty]
    private bool _hasDevices;

    [ObservableProperty]
    private bool _hasSelectedDevice;

    [ObservableProperty]
    private DeviceCardViewModel? _selectedCard;

    [ObservableProperty]
    private string _codename = "Unavailable";

    [ObservableProperty]
    private string _productName = "Unavailable";

    [ObservableProperty]
    private string _marketName = "Unavailable";

    [ObservableProperty]
    private string _userDeviceName = "Unavailable";

    [ObservableProperty]
    private string _buildId = "Unavailable";

    [ObservableProperty]
    private string _buildDisplayId = "Unavailable";

    [ObservableProperty]
    private string _securityPatch = "Unavailable";

    [ObservableProperty]
    private string _cpuAbi = "Unavailable";

    [ObservableProperty]
    private string _hardware = "Unavailable";

    [ObservableProperty]
    private string _buildFingerprint = "Unavailable";

    [ObservableProperty]
    private string _batteryTemperature = "Unavailable";

    [ObservableProperty]
    private string _batteryVoltage = "Unavailable";

    [ObservableProperty]
    private string _batteryTechnology = "Unavailable";

    [ObservableProperty]
    private string _storageBreakdown = "Unavailable";

    [ObservableProperty]
    private bool _canReboot;

    [ObservableProperty]
    private string _rebootHint = string.Empty;

    [ObservableProperty]
    private bool _isAdvancedMode;

    [ObservableProperty]
    private string _propertySearchText = string.Empty;

    [ObservableProperty]
    private int _totalPropertyCount;

    public DeviceManagerViewModel(
        IDeviceRegistry deviceRegistry,
        IDeviceMaintenanceService maintenanceService,
        IWorkspaceContext workspace,
        IUiDispatcher dispatcher)
    {
        _deviceRegistry = deviceRegistry ?? throw new ArgumentNullException(nameof(deviceRegistry));
        _maintenanceService = maintenanceService ?? throw new ArgumentNullException(nameof(maintenanceService));
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));

        _deviceRegistry.StateChanged += OnExternalChanged;
        _workspace.ModeChanged += OnExternalChanged;
        _workspace.PrivacyChanged += OnExternalChanged;

        Synchronize();
    }

    public ObservableCollection<DeviceCardViewModel> Devices { get; } = [];

    public ObservableCollection<DeviceProperty> FilteredProperties { get; } = [];

    public ObservableCollection<string> TelemetryWarnings { get; } = [];

    public bool HasWarnings => TelemetryWarnings.Count > 0;

    partial void OnPropertySearchTextChanged(string value) => ApplyPropertyFilter();

    [RelayCommand]
    private async Task RefreshAsync()
    {
        var (_, outcome) = await _maintenanceService.ScanDevicesAsync().ConfigureAwait(true);
        if (!outcome.IsSuccess)
        {
            _workspace.Notify(outcome.Error.Message, NotificationTone.Error);
        }
    }

    [RelayCommand]
    private Task RebootSystemAsync() => ExecuteRebootAsync(RebootMode.System);

    [RelayCommand]
    private Task RebootRecoveryAsync() => ExecuteRebootAsync(RebootMode.Recovery);

    [RelayCommand]
    private Task RebootBootloaderAsync() => ExecuteRebootAsync(RebootMode.Bootloader);

    [RelayCommand]
    private Task RebootSideloadAsync() => ExecuteRebootAsync(RebootMode.Sideload);

    public void Dispose()
    {
        _deviceRegistry.StateChanged -= OnExternalChanged;
        _workspace.ModeChanged -= OnExternalChanged;
        _workspace.PrivacyChanged -= OnExternalChanged;
    }

    private async Task ExecuteRebootAsync(RebootMode mode)
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (selected is null)
        {
            return;
        }

        var (_, outcome) = await _maintenanceService.RebootDeviceAsync(selected.Serial, mode).ConfigureAwait(true);
        if (outcome.IsSuccess)
        {
            _workspace.Notify($"Reboot ({mode}) initiated for {selected.DisplayName}.", NotificationTone.Success);
        }
        else if (outcome.Error.Code != ErrorCode.ConfirmationDeclined)
        {
            _workspace.Notify(outcome.Error.Message, NotificationTone.Error);
        }
    }

    private void OnExternalChanged(object? sender, EventArgs e) => _dispatcher.Post(Synchronize);

    private void Synchronize()
    {
        var all = _deviceRegistry.Devices;
        var selected = _deviceRegistry.SelectedDevice;
        var mask = _workspace.MaskSerialNumbers;
        var adv = _workspace.IsAdvancedMode;

        IsAdvancedMode = adv;

        Devices.Clear();
        foreach (var d in all)
        {
            var isSel = selected is not null && string.Equals(selected.Serial, d.Serial, StringComparison.Ordinal);
            Devices.Add(new DeviceCardViewModel(d, isSel, mask, adv, _deviceRegistry.SelectDevice));
        }

        HasDevices = Devices.Count > 0;

        if (selected is null)
        {
            HasSelectedDevice = false;
            SelectedCard = null;
            _allProperties = [];
            TotalPropertyCount = 0;
            FilteredProperties.Clear();
            TelemetryWarnings.Clear();
            CanReboot = false;
            RebootHint = "Select an authorized device to inspect hardware details or execute maintenance reboots.";
            OnPropertyChanged(nameof(HasWarnings));
            return;
        }

        HasSelectedDevice = true;
        SelectedCard = new DeviceCardViewModel(selected, true, mask, adv, _deviceRegistry.SelectDevice);

        var info = selected.Info;
        Codename = DisplayFormatters.OrUnavailable(info?.DeviceCodename ?? selected.ListingDevice);
        ProductName = DisplayFormatters.OrUnavailable(info?.ProductName ?? selected.ListingProduct);
        MarketName = DisplayFormatters.OrUnavailable(info?.MarketName);
        UserDeviceName = DisplayFormatters.OrUnavailable(info?.UserDeviceName);
        BuildId = DisplayFormatters.OrUnavailable(info?.BuildId);
        BuildDisplayId = DisplayFormatters.OrUnavailable(info?.BuildDisplayId);
        SecurityPatch = DisplayFormatters.OrUnavailable(info?.SecurityPatch);
        CpuAbi = DisplayFormatters.OrUnavailable(info?.CpuAbi);
        Hardware = DisplayFormatters.OrUnavailable(info?.Hardware);
        BuildFingerprint = DisplayFormatters.OrUnavailable(info?.BuildFingerprint);

        BatteryTemperature = info?.Battery?.TemperatureCelsius is { } temp ? $"{temp:0.0} °C" : "Unavailable";
        BatteryVoltage = info?.Battery?.VoltageMillivolts is { } mv ? $"{mv} mV" : "Unavailable";
        BatteryTechnology = DisplayFormatters.OrUnavailable(info?.Battery?.Technology);

        StorageBreakdown = info?.Storage is { } st
            ? $"{st.MountPoint}: {DisplayFormatters.FormatBytes(st.UsedBytes)} used / {DisplayFormatters.FormatBytes(st.AvailableBytes)} free ({DisplayFormatters.FormatBytes(st.TotalBytes)} total)"
            : "Unavailable";

        CanReboot = selected.Capabilities.CanReboot;
        RebootHint = CanReboot
            ? "Reboot operations require explicit confirmation and target only the selected device via adb -s."
            : $"Maintenance reboot is unavailable while device status is '{selected.Status}'.";

        TelemetryWarnings.Clear();
        if (selected.InfoError is not null)
        {
            TelemetryWarnings.Add(selected.InfoError.Message);
        }

        if (info is not null)
        {
            foreach (var warning in info.Warnings)
            {
                TelemetryWarnings.Add(warning);
            }
        }

        OnPropertyChanged(nameof(HasWarnings));

        _allProperties = info?.Properties ?? [];
        TotalPropertyCount = _allProperties.Count;
        ApplyPropertyFilter();
    }

    private void ApplyPropertyFilter()
    {
        FilteredProperties.Clear();
        if (_allProperties.Count == 0)
        {
            return;
        }

        var query = PropertySearchText?.Trim();
        IEnumerable<DeviceProperty> source = _allProperties;
        if (!string.IsNullOrEmpty(query))
        {
            source = source.Where(p =>
                p.Key.Contains(query, StringComparison.OrdinalIgnoreCase)
                || p.Value.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var prop in source.Take(400))
        {
            FilteredProperties.Add(prop);
        }
    }
}
