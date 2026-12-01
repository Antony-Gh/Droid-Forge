using DroidForge.Core.Enums;
using DroidForge.Core.Results;

namespace DroidForge.Core.Models;

/// <summary>
/// The application's current knowledge about one device. Instances are immutable snapshots;
/// the device registry replaces them as new information arrives.
/// </summary>
public sealed record AndroidDevice
{
    public required string Serial { get; init; }

    public DeviceEngine Engine { get; init; } = DeviceEngine.Adb;

    public required DeviceStatus Status { get; init; }

    public required DeviceMode Mode { get; init; }

    public required ConnectionType ConnectionType { get; init; }

    /// <summary>
    /// True when <see cref="ConnectionType"/> was inferred (for example a USB serial on Windows where ADB omits the
    /// <c>usb:</c> attribute) rather than confirmed by an explicit ADB attribute.
    /// </summary>
    public bool ConnectionTypeInferred { get; init; }

    /// <summary>The raw ADB state text.</summary>
    public string RawState { get; init; } = string.Empty;

    public string? StateMessage { get; init; }

    /// <summary>Model name from the <c>adb devices -l</c> listing (underscores instead of spaces). Used when properties are unavailable.</summary>
    public string? ListingModel { get; init; }

    public string? ListingProduct { get; init; }

    public string? ListingDevice { get; init; }

    public string? TransportId { get; init; }

    public string? UsbPath { get; init; }

    /// <summary>Detailed information, available only after a successful property query on an online device.</summary>
    public DeviceInfo? Info { get; init; }

    /// <summary>Read-only bootloader metadata when enumerated via Fastboot.</summary>
    public FastbootDeviceInfo? FastbootInfo { get; init; }

    /// <summary>The last error encountered while reading device information, if any.</summary>
    public ErrorInfo? InfoError { get; init; }

    public DateTimeOffset FirstSeen { get; init; }

    public DateTimeOffset LastSeen { get; init; }

    public DeviceCapabilities Capabilities => DeviceCapabilities.For(Status, Mode, Engine);

    public bool IsConnected => Status is not DeviceStatus.Disconnected;

    /// <summary>Best available display name without inventing anything.</summary>
    public string DisplayName =>
        Info?.DisplayName
        ?? (!string.IsNullOrWhiteSpace(FastbootInfo?.Product) ? $"{FastbootInfo.Product} (Fastboot)" : null)
        ?? (string.IsNullOrWhiteSpace(ListingModel) ? null : ListingModel.Replace('_', ' '))
        ?? Serial;
}
