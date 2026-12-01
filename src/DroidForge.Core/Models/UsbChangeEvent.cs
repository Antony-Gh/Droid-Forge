namespace DroidForge.Core.Models;

public enum UsbChangeKind
{
    TopologyChanged = 0,
    DeviceArrived,
    DeviceRemoved,
}

/// <summary>Host USB bus change notification emitted by <see cref="Interfaces.IUsbMonitor"/>.</summary>
public sealed record UsbChangeEvent(
    UsbChangeKind Kind,
    DateTimeOffset Timestamp,
    string? PlatformDetail = null);
