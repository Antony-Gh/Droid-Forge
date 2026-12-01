namespace DroidForge.Core.Enums;

/// <summary>Supported ADB reboot targets.</summary>
public enum RebootMode
{
    /// <summary>Normal Android OS (<c>adb -s SERIAL reboot</c>).</summary>
    System = 0,

    /// <summary>Bootloader / Fastboot mode (<c>adb -s SERIAL reboot bootloader</c>).</summary>
    Bootloader,

    /// <summary>Recovery environment (<c>adb -s SERIAL reboot recovery</c>).</summary>
    Recovery,

    /// <summary>ADB sideload mode (<c>adb -s SERIAL reboot sideload</c>).</summary>
    Sideload,
}
