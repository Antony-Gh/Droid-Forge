using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Core.Interfaces;

/// <summary>
/// Allowlisted, strictly read-only and reboot-only Fastboot operations for Phase 1.5.
/// Partition writes, flashing, erasing, and bootloader unlocking are intentionally excluded.
/// </summary>
public interface IFastbootClient
{
    /// <summary>Runs <c>fastboot devices -l</c> and parses connected bootloader / fastbootd devices.</summary>
    Task<Result<IReadOnlyList<FastbootDeviceEntry>>> ListDevicesAsync(CancellationToken cancellationToken = default);

    /// <summary>Queries read-only bootloader variables via <c>fastboot -s SERIAL getvar</c>.</summary>
    Task<Result<FastbootDeviceInfo>> GetBootloaderInfoAsync(DeviceSerial serial, CancellationToken cancellationToken = default);

    /// <summary>Reboots a Fastboot device into normal System or Bootloader (<c>fastboot -s SERIAL reboot [bootloader]</c>).</summary>
    Task<Result> RebootAsync(DeviceSerial serial, RebootMode mode, CancellationToken cancellationToken = default);
}
