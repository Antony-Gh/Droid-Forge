namespace DroidForge.Core.Enums;

/// <summary>Device-level concurrency requirement of an operation.</summary>
public enum DeviceLockMode
{
    /// <summary>The operation does not lock the device.</summary>
    None = 0,

    /// <summary>Read-only access; may run alongside other shared operations.</summary>
    Shared,

    /// <summary>Exclusive access; no other locking operation may run on the same device.</summary>
    Exclusive,
}
