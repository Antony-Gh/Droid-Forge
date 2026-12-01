namespace DroidForge.Core.Enums;

/// <summary>Risk classification of an operation. Anything above <see cref="None"/> may require confirmation.</summary>
public enum RiskLevel
{
    /// <summary>Read-only; cannot change device or host state.</summary>
    None = 0,

    /// <summary>Changes transient state (for example restarting the ADB server) without data loss.</summary>
    Low,

    /// <summary>Changes device state in a recoverable way (for example rebooting).</summary>
    Medium,

    /// <summary>May delete user data or files.</summary>
    High,

    /// <summary>May erase the device or render it unbootable (flashing, unlocking).</summary>
    Critical,
}
