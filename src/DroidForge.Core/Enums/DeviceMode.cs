namespace DroidForge.Core.Enums;

/// <summary>Operating mode of a device, derived only from states that ADB/Fastboot report explicitly.</summary>
public enum DeviceMode
{
    /// <summary>The mode cannot be reliably determined (for example unauthorized or offline devices).</summary>
    Unknown = 0,

    /// <summary>Normal Android system with ADB.</summary>
    System,

    /// <summary>Recovery environment with ADB (ADB state <c>recovery</c>).</summary>
    Recovery,

    /// <summary>ADB sideload mode (ADB state <c>sideload</c>).</summary>
    Sideload,

    /// <summary>Bootloader / Fastboot mode.</summary>
    Bootloader,

    /// <summary>Userspace fastbootd environment (Android 10+ dynamic partitions).</summary>
    Fastbootd,

    /// <summary>ADB rescue mode (ADB state <c>rescue</c>).</summary>
    Rescue,
}
