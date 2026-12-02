using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using DroidForge.Desktop.Converters;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;

namespace DroidForge.Desktop.ViewModels;

public sealed partial class DeviceManagerViewModel : ViewModelBase, IDisposable
{
    private readonly IDeviceRegistry _deviceRegistry;
    private readonly IDeviceMaintenanceService _maintenanceService;
    private readonly IWorkspaceContext _workspace;
    private readonly IUiDispatcher _dispatcher;
    private readonly IClipboardService? _clipboard;

    private IReadOnlyList<DeviceProperty> _allProperties = [];

    [ObservableProperty]
    private bool _hasDevices;

    [ObservableProperty]
    private bool _hasSelectedDevice;

    [ObservableProperty]
    private bool _isSelectedFastboot;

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
    private string _bootloaderLockDisplay = "Unknown";

    [ObservableProperty]
    private string _slotDisplay = "Unavailable";

    [ObservableProperty]
    private string _basebandDisplay = "Unavailable";

    [ObservableProperty]
    private string _kernelOrBootloaderDisplay = "Unavailable";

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
    private string _sharedStorageBreakdown = "Unavailable";

    [ObservableProperty]
    private bool _canReboot;

    [ObservableProperty]
    private bool _canRebootRecoveryOrSideload;

    [ObservableProperty]
    private string _rebootHint = string.Empty;

    [ObservableProperty]
    private bool _isAdvancedMode;

    [ObservableProperty]
    private string _propertyInspectorTitle = "Android System Properties (getprop)";

    [ObservableProperty]
    private string _propertySearchText = string.Empty;

    [ObservableProperty]
    private int _totalPropertyCount;

    public DeviceManagerViewModel(
        IDeviceRegistry deviceRegistry,
        IDeviceMaintenanceService maintenanceService,
        IWorkspaceContext workspace,
        IUiDispatcher dispatcher,
        IClipboardService? clipboard = null)
    {
        _deviceRegistry = deviceRegistry ?? throw new ArgumentNullException(nameof(deviceRegistry));
        _maintenanceService = maintenanceService ?? throw new ArgumentNullException(nameof(maintenanceService));
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _clipboard = clipboard;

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

    partial void OnHasSelectedDeviceChanged(bool value) => CopyDeviceInfoCommand.NotifyCanExecuteChanged();

    [RelayCommand(CanExecute = nameof(HasSelectedDevice))]
    private async Task CopyDeviceInfoAsync()
    {
        var summary = FormatSelectedDeviceSummary();
        if (string.IsNullOrWhiteSpace(summary))
        {
            return;
        }

        if (_clipboard is null)
        {
            _workspace.Notify("Clipboard service is unavailable.", NotificationTone.Warning);
            return;
        }

        var copied = await _clipboard.SetTextAsync(summary).ConfigureAwait(true);
        if (copied)
        {
            _workspace.Notify($"Copied device info for {SelectedCard?.DisplayName ?? "selected device"} to clipboard.", NotificationTone.Success);
        }
        else
        {
            _workspace.Notify("Could not copy device info to clipboard.", NotificationTone.Error);
        }
    }

    /// <summary>Formats a clean, copyable plain-text engineering summary of the currently selected device.</summary>
    public string FormatSelectedDeviceSummary()
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (selected is null)
        {
            return string.Empty;
        }

        var serialDisplay = _workspace.MaskSerialNumbers
            ? DroidForge.Core.ValueObjects.SerialMasker.Mask(selected.Serial)
            : selected.Serial;

        var lines = new List<string>
        {
            $"Device: {selected.DisplayName}",
            $"Serial: {serialDisplay}",
            $"Engine / Status / Mode: {selected.Engine} | {selected.Status} | {selected.Mode} ({selected.ConnectionType})",
            $"Market Name: {MarketName}",
            $"User Device Name: {UserDeviceName}",
            $"Codename: {Codename}",
            $"Variant / Product: {ProductName}",
            $"Android Version: {selected.Info?.AndroidVersion ?? "Unavailable"} (API {selected.Info?.SdkLevel?.ToString() ?? "Unavailable"})",
            $"Build ID: {BuildId} ({BuildDisplayId})",
            $"Security Patch: {SecurityPatch}",
            $"CPU ABI: {CpuAbi}",
            $"Hardware Platform: {Hardware}",
            $"Baseband / Radio: {BasebandDisplay}",
            $"Bootloader Lock: {BootloaderLockDisplay}",
            $"Active A/B Slot: {SlotDisplay}",
            $"Kernel / Bootloader: {KernelOrBootloaderDisplay}",
            $"Battery: {(selected.Info?.Battery?.Percent is { } pct ? $"{pct}%" : "Unavailable")} | Temp: {BatteryTemperature} | Voltage: {BatteryVoltage} | Chemistry: {BatteryTechnology}",
            $"Internal Storage: {(selected.Info?.Storage is { TotalBytes: > 0 } st ? $"{DisplayFormatters.FormatBytes(st.AvailableBytes)} free / {DisplayFormatters.FormatBytes(st.TotalBytes)}" : "Unavailable")}",
            $"Shared Storage: {(selected.Info?.SharedStorage is { TotalBytes: > 0 } sh ? $"{DisplayFormatters.FormatBytes(sh.AvailableBytes)} free / {DisplayFormatters.FormatBytes(sh.TotalBytes)}" : "Unavailable")}",
            $"Build Fingerprint: {BuildFingerprint}",
        };

        return string.Join(Environment.NewLine, lines);
    }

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

    private string _lastDevicesSignature = string.Empty;

    private void Synchronize()
    {
        var all = _deviceRegistry.Devices;
        var selected = _deviceRegistry.SelectedDevice;
        var mask = _workspace.MaskSerialNumbers;
        var adv = _workspace.IsAdvancedMode;

        IsAdvancedMode = adv;

        var sig = string.Join(';', all.Select(d => $"{d.Serial}:{(int)d.Status}:{(int)d.Mode}:{(int)d.Engine}:{d.DisplayName}:{d.Info?.Battery?.Percent}:{d.Info?.Storage?.AvailableBytes}"))
            + $"|{selected?.Serial}|{mask}|{adv}";
        if (!string.Equals(sig, _lastDevicesSignature, StringComparison.Ordinal))
        {
            _lastDevicesSignature = sig;
            Devices.Clear();
            foreach (var d in all)
            {
                var isSel = selected is not null && string.Equals(selected.Serial, d.Serial, StringComparison.Ordinal);
                Devices.Add(new DeviceCardViewModel(d, isSel, mask, adv, _deviceRegistry.SelectDevice));
            }

            SelectedCard = selected is not null
                ? new DeviceCardViewModel(selected, true, mask, adv, _deviceRegistry.SelectDevice)
                : null;
        }

        HasDevices = Devices.Count > 0;

        if (selected is null)
        {
            HasSelectedDevice = false;
            IsSelectedFastboot = false;
            SelectedCard = null;
            _allProperties = [];
            TotalPropertyCount = 0;
            FilteredProperties.Clear();
            TelemetryWarnings.Clear();
            CanReboot = false;
            CanRebootRecoveryOrSideload = false;
            RebootHint = "Select an online ADB or Fastboot device to inspect hardware details or execute maintenance reboots.";
            OnPropertyChanged(nameof(HasWarnings));
            return;
        }

        HasSelectedDevice = true;
        IsSelectedFastboot = selected.Engine == DeviceEngine.Fastboot;

        if (selected.Engine == DeviceEngine.Fastboot)
        {
            var fb = selected.FastbootInfo;
            Codename = DisplayFormatters.OrUnavailable(fb?.Product);
            ProductName = DisplayFormatters.OrUnavailable(fb?.Variant ?? fb?.Product);
            MarketName = "Unavailable (Fastboot)";
            UserDeviceName = "Unavailable (Fastboot)";
            BuildId = "Unavailable (Fastboot)";
            BuildDisplayId = "Unavailable (Fastboot)";
            SecurityPatch = "Unavailable (Fastboot)";
            CpuAbi = "Unavailable (Fastboot)";
            Hardware = DisplayFormatters.OrUnavailable(fb?.HardwareRevision);
            BootloaderLockDisplay = fb is null
                ? "Unknown"
                : fb.SecureBoot is { } sb
                    ? $"{fb.LockState} (Secure Boot: {(sb ? "Yes" : "No")})"
                    : fb.LockState.ToString();
            SlotDisplay = fb?.CurrentSlot is { } slot
                ? fb.SlotCount is { } sc ? $"Slot {slot.ToUpperInvariant()} ({sc} slots)" : $"Slot {slot.ToUpperInvariant()}"
                : "Unavailable";
            BasebandDisplay = DisplayFormatters.OrUnavailable(fb?.BasebandVersion);
            KernelOrBootloaderDisplay = DisplayFormatters.OrUnavailable(fb?.BootloaderVersion);
            BuildFingerprint = "Unavailable in Bootloader mode";
            BatteryTemperature = "Unavailable";
            BatteryVoltage = "Unavailable";
            BatteryTechnology = "Unavailable";
            StorageBreakdown = "Unavailable in Bootloader mode";
            SharedStorageBreakdown = "Unavailable in Bootloader mode";
            PropertyInspectorTitle = "Bootloader Variables (fastboot getvar)";
            _allProperties = fb?.Variables ?? [];
        }
        else
        {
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
            BootloaderLockDisplay = info is null
                ? "Unknown"
                : info.VerifiedBootState is { } vbs
                    ? $"{info.LockState} (Verified Boot: {vbs})"
                    : info.LockState.ToString();
            SlotDisplay = info?.ActiveSlot is { } slot ? $"Slot {slot.ToUpperInvariant()}" : "Unavailable";
            BasebandDisplay = DisplayFormatters.OrUnavailable(info?.BasebandVersion);
            KernelOrBootloaderDisplay = DisplayFormatters.OrUnavailable(info?.KernelVersion);
            BuildFingerprint = DisplayFormatters.OrUnavailable(info?.BuildFingerprint);

            BatteryTemperature = info?.Battery?.TemperatureCelsius is { } temp ? $"{temp:0.0} °C" : "Unavailable";
            BatteryVoltage = info?.Battery?.VoltageMillivolts is { } mv ? $"{mv} mV" : "Unavailable";
            BatteryTechnology = DisplayFormatters.OrUnavailable(info?.Battery?.Technology);

            StorageBreakdown = info?.Storage is { } st
                ? $"{st.MountPoint}: {DisplayFormatters.FormatBytes(st.UsedBytes)} used / {DisplayFormatters.FormatBytes(st.AvailableBytes)} free ({DisplayFormatters.FormatBytes(st.TotalBytes)} total)"
                : "Unavailable";

            SharedStorageBreakdown = info?.SharedStorage is { } sst
                ? $"{sst.MountPoint}: {DisplayFormatters.FormatBytes(sst.UsedBytes)} used / {DisplayFormatters.FormatBytes(sst.AvailableBytes)} free ({DisplayFormatters.FormatBytes(sst.TotalBytes)} total)"
                : "Unavailable";

            PropertyInspectorTitle = "Android System Properties (getprop)";
            _allProperties = info?.Properties ?? [];
        }

        CanReboot = selected.Capabilities.CanReboot;
        CanRebootRecoveryOrSideload = selected.Capabilities.CanRebootToRecoveryOrSideload;
        RebootHint = CanReboot
            ? selected.Engine == DeviceEngine.Fastboot
                ? "Fastboot device selected: Reboot to System or Bootloader is available via fastboot -s."
                : "ADB device selected: Reboot operations require explicit confirmation and target only the selected serial via adb -s."
            : $"Maintenance reboot is unavailable while device status is '{selected.Status}'.";

        TelemetryWarnings.Clear();
        if (selected.InfoError is not null)
        {
            TelemetryWarnings.Add(selected.InfoError.Message);
        }

        if (selected.Info is not null)
        {
            foreach (var warning in selected.Info.Warnings)
            {
                TelemetryWarnings.Add(warning);
            }
        }

        OnPropertyChanged(nameof(HasWarnings));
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
