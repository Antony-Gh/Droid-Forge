using DroidForge.Core.Enums;

namespace DroidForge.Core.Models;

/// <summary>
/// Device identity and software information retrieved from an online device.
/// Every field is nullable: a null value means the device did not expose it, and the UI must show it as unavailable.
/// </summary>
public sealed record DeviceInfo
{
    public string? Model { get; init; }

    public string? Manufacturer { get; init; }

    public string? Brand { get; init; }

    /// <summary>Hardware codename (<c>ro.product.device</c>).</summary>
    public string? DeviceCodename { get; init; }

    /// <summary>Product name (<c>ro.product.name</c>).</summary>
    public string? ProductName { get; init; }

    /// <summary>Retail marketing name when a manufacturer exposes one.</summary>
    public string? MarketName { get; init; }

    /// <summary>The user-assigned device name (<c>settings get global device_name</c>).</summary>
    public string? UserDeviceName { get; init; }

    public string? AndroidVersion { get; init; }

    public int? SdkLevel { get; init; }

    public string? BuildFingerprint { get; init; }

    public string? BuildId { get; init; }

    public string? BuildDisplayId { get; init; }

    public string? SecurityPatch { get; init; }

    public string? CpuAbi { get; init; }

    public string? Hardware { get; init; }

    /// <summary>The serial reported by the device itself (<c>ro.serialno</c>/<c>ro.boot.serialno</c>), when readable.</summary>
    public string? ReportedSerial { get; init; }

    public BootloaderLockState LockState { get; init; } = BootloaderLockState.Unknown;

    public string? VerifiedBootState { get; init; }

    public bool? OemUnlockSupported { get; init; }

    public string? ActiveSlot { get; init; }

    public string? BasebandVersion { get; init; }

    public string? KernelVersion { get; init; }

    public BatteryInfo? Battery { get; init; }

    public StorageInfo? Storage { get; init; }

    public StorageInfo? SharedStorage { get; init; }

    public TimeSpan? Uptime { get; init; }

    /// <summary>All properties returned by <c>getprop</c>, for Advanced Mode.</summary>
    public IReadOnlyList<DeviceProperty> Properties { get; init; } = [];

    /// <summary>Non-fatal problems encountered while gathering information (for example battery not readable).</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    public DateTimeOffset RetrievedAt { get; init; }

    /// <summary>Best available human-readable name.</summary>
    public string? DisplayName => FirstNonEmpty(UserDeviceName, MarketName, Model);

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
}
