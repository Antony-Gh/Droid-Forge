namespace DroidForge.Core.Enums;

/// <summary>Bootloader lock state reported by Android system properties or Fastboot variables.</summary>
public enum BootloaderLockState
{
    Unknown = 0,
    Locked,
    Unlocked,
}
