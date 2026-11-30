using DroidLab.Core.Enums;
using DroidLab.Core.Models;
using DroidLab.Core.Results;
using DroidLab.Core.ValueObjects;

namespace DroidLab.Core.Interfaces;

/// <summary>
/// Allowlisted ADB operations. There is intentionally no method that accepts arbitrary commands.
/// Every device-targeted method requires an explicit validated serial.
/// </summary>
public interface IAdbClient
{
    /// <summary>Runs <c>adb devices -l</c> and parses the result.</summary>
    Task<Result<IReadOnlyList<DeviceListEntry>>> ListDevicesAsync(CancellationToken cancellationToken = default);

    /// <summary>Runs <c>adb -s SERIAL shell getprop</c>.</summary>
    Task<Result<IReadOnlyList<DeviceProperty>>> GetPropertiesAsync(DeviceSerial serial, CancellationToken cancellationToken = default);

    /// <summary>Runs <c>adb -s SERIAL shell dumpsys battery</c>.</summary>
    Task<Result<BatteryInfo>> GetBatteryAsync(DeviceSerial serial, CancellationToken cancellationToken = default);

    /// <summary>Runs <c>adb -s SERIAL shell df -k /data</c> to inspect user storage.</summary>
    Task<Result<StorageInfo>> GetStorageAsync(DeviceSerial serial, CancellationToken cancellationToken = default);

    /// <summary>Runs <c>adb -s SERIAL shell settings get global device_name</c>. Returns null when unset.</summary>
    Task<Result<string?>> GetUserDeviceNameAsync(DeviceSerial serial, CancellationToken cancellationToken = default);

    /// <summary>Runs <c>adb -s SERIAL shell cat /proc/uptime</c>.</summary>
    Task<Result<TimeSpan>> GetUptimeAsync(DeviceSerial serial, CancellationToken cancellationToken = default);

    /// <summary>Runs <c>adb -s SERIAL reboot [mode]</c> for documented reboot targets.</summary>
    Task<Result> RebootAsync(DeviceSerial serial, RebootMode mode, CancellationToken cancellationToken = default);

    /// <summary>Runs <c>adb start-server</c>.</summary>
    Task<Result> StartServerAsync(CancellationToken cancellationToken = default);

    /// <summary>Runs <c>adb kill-server</c>.</summary>
    Task<Result> KillServerAsync(CancellationToken cancellationToken = default);
}
