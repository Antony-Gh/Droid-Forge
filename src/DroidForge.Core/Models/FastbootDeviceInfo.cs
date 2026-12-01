using DroidForge.Core.Enums;

namespace DroidForge.Core.Models;

/// <summary>Read-only bootloader metadata queried via <c>fastboot -s &lt;serial&gt; getvar</c>.</summary>
public sealed record FastbootDeviceInfo
{
    public string? Product { get; init; }

    public string? Variant { get; init; }

    public string? BootloaderVersion { get; init; }

    public string? BasebandVersion { get; init; }

    public string? HardwareRevision { get; init; }

    public BootloaderLockState LockState { get; init; } = BootloaderLockState.Unknown;

    public bool? SecureBoot { get; init; }

    public string? CurrentSlot { get; init; }

    public int? SlotCount { get; init; }

    public bool? IsUserspaceFastbootd { get; init; }

    public string? ReportedSerial { get; init; }

    public IReadOnlyList<DeviceProperty> Variables { get; init; } = [];

    public DateTimeOffset RetrievedAt { get; init; }
}
