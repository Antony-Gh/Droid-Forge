using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using DroidForge.Core.ValueObjects;
using DroidForge.Desktop.Converters;

namespace DroidForge.Desktop.ViewModels;

/// <summary>Strongly-typed presentation card for a detected <see cref="AndroidDevice"/> (ADB or Fastboot).</summary>
public sealed partial class DeviceCardViewModel : ViewModelBase
{
    private readonly Action<string> _selectDevice;
    private readonly Func<string, Task>? _disconnectWireless;

    public DeviceCardViewModel(
        AndroidDevice device,
        bool isSelected,
        bool maskSerial,
        bool isAdvancedMode,
        Action<string> selectDevice,
        Func<string, Task>? disconnectWireless = null)
    {
        Device = device ?? throw new ArgumentNullException(nameof(device));
        _isSelected = isSelected;
        _selectDevice = selectDevice ?? throw new ArgumentNullException(nameof(selectDevice));
        _disconnectWireless = disconnectWireless;

        EngineBadge = device.Engine == DeviceEngine.Fastboot ? "FASTBOOT" : "ADB";
        IsFastboot = device.Engine == DeviceEngine.Fastboot;
        IsWireless = device.ConnectionType is ConnectionType.WirelessTcp or ConnectionType.WirelessTls;

        DisplayName = device.DisplayName;
        Manufacturer = DisplayFormatters.OrUnavailable(device.Info?.Manufacturer ?? device.Info?.Brand);
        Model = DisplayFormatters.OrUnavailable(
            device.Info?.Model
            ?? device.FastbootInfo?.Product
            ?? device.ListingModel?.Replace('_', ' '));

        SerialDisplay = maskSerial ? SerialMasker.Mask(device.Serial) : device.Serial;

        AndroidVersionDisplay = device.Engine == DeviceEngine.Fastboot
            ? (device.FastbootInfo?.BootloaderVersion is { } blVer ? $"BL {blVer}" : "Bootloader Mode")
            : device.Info?.AndroidVersion is { } ver
                ? device.Info.SdkLevel is { } sdk
                    ? $"Android {ver} (API {sdk})"
                    : $"Android {ver}"
                : "Unavailable";

        ConnectionDisplay = device.ConnectionType switch
        {
            ConnectionType.Usb => isAdvancedMode && device.ConnectionTypeInferred ? "USB (inferred)" : "USB",
            ConnectionType.WirelessTcp => "Wireless TCP",
            ConnectionType.WirelessTls => "Wireless Debugging (TLS)",
            ConnectionType.Emulator => "Emulator",
            _ => "Unknown",
        };

        ModeDisplay = device.Mode switch
        {
            DeviceMode.System => "System (ADB)",
            DeviceMode.Recovery => "Recovery",
            DeviceMode.Sideload => "ADB Sideload",
            DeviceMode.Bootloader => "Bootloader",
            DeviceMode.Fastbootd => "Fastbootd (Userspace)",
            DeviceMode.Rescue => "Rescue",
            _ => "Unknown",
        };

        StatusDisplay = device.Status switch
        {
            DeviceStatus.Online => device.Engine == DeviceEngine.Fastboot ? "Online (Fastboot)" : "Authorized",
            DeviceStatus.Unauthorized => "Unauthorized",
            DeviceStatus.Authorizing => "Authorizing",
            DeviceStatus.Connecting => "Connecting",
            DeviceStatus.Offline => "Offline",
            DeviceStatus.NoPermissions => "No Permissions",
            DeviceStatus.Disconnected => "Disconnected",
            _ => "Unknown",
        };

        IsOnline = device.Status == DeviceStatus.Online;
        IsWarning = device.Status is DeviceStatus.Unauthorized or DeviceStatus.Authorizing or DeviceStatus.Offline or DeviceStatus.Connecting;
        IsError = device.Status is DeviceStatus.NoPermissions;

        BatteryDisplay = device.Info?.Battery?.Percent is { } pct
            ? device.Info.Battery.Status != BatteryChargingStatus.Unknown
                ? $"{pct}% ({device.Info.Battery.Status})"
                : $"{pct}%"
            : "Unavailable";

        StorageDisplay = device.Info?.Storage is { } st
            ? $"{DisplayFormatters.FormatBytes(st.UsedBytes)} / {DisplayFormatters.FormatBytes(st.TotalBytes)} ({st.UsedPercent:0.#}%)"
            : "Unavailable";

        UptimeDisplay = DisplayFormatters.FormatDuration(device.Info?.Uptime);
        LastSeenDisplay = DisplayFormatters.FormatTimestamp(device.LastSeen);
        FirstSeenDisplay = DisplayFormatters.FormatTimestamp(device.FirstSeen);

        TechnicalSummary = $"engine={device.Engine} | raw={device.RawState} | transport={device.TransportId ?? "n/a"} | usb={device.UsbPath ?? "n/a"} | product={device.ListingProduct ?? "n/a"}";
        ShowAdvanced = isAdvancedMode;
    }

    public AndroidDevice Device { get; }

    public string Serial => Device.Serial;

    public string EngineBadge { get; }

    public bool IsFastboot { get; }

    public bool IsWireless { get; }

    public string DisplayName { get; }

    public string Manufacturer { get; }

    public string Model { get; }

    public string SerialDisplay { get; }

    public string AndroidVersionDisplay { get; }

    public string ConnectionDisplay { get; }

    public string ModeDisplay { get; }

    public string StatusDisplay { get; }

    public bool IsOnline { get; }

    public bool IsWarning { get; }

    public bool IsError { get; }

    public string BatteryDisplay { get; }

    public string StorageDisplay { get; }

    public string UptimeDisplay { get; }

    public string LastSeenDisplay { get; }

    public string FirstSeenDisplay { get; }

    public string TechnicalSummary { get; }

    public bool ShowAdvanced { get; }

    [ObservableProperty]
    private bool _isSelected;

    [RelayCommand]
    private void Select() => _selectDevice(Device.Serial);

    [RelayCommand]
    private async Task DisconnectAsync()
    {
        if (_disconnectWireless is not null)
        {
            await _disconnectWireless(Device.Serial).ConfigureAwait(true);
        }
    }
}
