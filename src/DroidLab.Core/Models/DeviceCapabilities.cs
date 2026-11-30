using DroidLab.Core.Enums;

namespace DroidLab.Core.Models;

/// <summary>
/// What DroidLab can currently do with a device, derived from its status and mode.
/// Phase 1 only exposes read-only capabilities.
/// </summary>
public sealed record DeviceCapabilities
{
    public bool CanQueryProperties { get; init; }

    public bool CanQueryBattery { get; init; }

    public bool CanQueryStorage { get; init; }

    public bool CanReboot { get; init; }

    public bool RequiresAuthorization { get; init; }

    public bool RequiresHostPermissions { get; init; }

    public static DeviceCapabilities For(DeviceStatus status, DeviceMode mode) => new()
    {
        CanQueryProperties = status == DeviceStatus.Online && mode == DeviceMode.System,
        CanQueryBattery = status == DeviceStatus.Online && mode == DeviceMode.System,
        CanQueryStorage = status == DeviceStatus.Online && mode == DeviceMode.System,
        CanReboot = status == DeviceStatus.Online && mode is DeviceMode.System or DeviceMode.Recovery,
        RequiresAuthorization = status is DeviceStatus.Unauthorized or DeviceStatus.Authorizing,
        RequiresHostPermissions = status == DeviceStatus.NoPermissions,
    };
}
