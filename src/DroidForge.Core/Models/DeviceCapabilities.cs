using DroidForge.Core.Enums;

namespace DroidForge.Core.Models;

/// <summary>
/// What DroidForge can currently do with a device, derived from its status, mode, and transport engine.
/// </summary>
public sealed record DeviceCapabilities
{
    public bool CanQueryProperties { get; init; }

    public bool CanQueryBattery { get; init; }

    public bool CanQueryStorage { get; init; }

    public bool CanQueryBootloaderVars { get; init; }

    public bool CanReboot { get; init; }

    public bool CanRebootToRecoveryOrSideload { get; init; }

    public bool RequiresAuthorization { get; init; }

    public bool RequiresHostPermissions { get; init; }

    public static DeviceCapabilities For(
        DeviceStatus status,
        DeviceMode mode,
        DeviceEngine engine = DeviceEngine.Adb) => new()
    {
        CanQueryProperties = engine == DeviceEngine.Adb && status == DeviceStatus.Online && mode == DeviceMode.System,
        CanQueryBattery = engine == DeviceEngine.Adb && status == DeviceStatus.Online && mode == DeviceMode.System,
        CanQueryStorage = engine == DeviceEngine.Adb && status == DeviceStatus.Online && mode == DeviceMode.System,
        CanQueryBootloaderVars = engine == DeviceEngine.Fastboot && status == DeviceStatus.Online,
        CanReboot = status == DeviceStatus.Online
            && (engine == DeviceEngine.Fastboot
                || mode is DeviceMode.System or DeviceMode.Recovery or DeviceMode.Sideload or DeviceMode.Bootloader),
        CanRebootToRecoveryOrSideload = engine == DeviceEngine.Adb
            && status == DeviceStatus.Online
            && mode is DeviceMode.System or DeviceMode.Recovery,
        RequiresAuthorization = status is DeviceStatus.Unauthorized or DeviceStatus.Authorizing,
        RequiresHostPermissions = status == DeviceStatus.NoPermissions,
    };
}
