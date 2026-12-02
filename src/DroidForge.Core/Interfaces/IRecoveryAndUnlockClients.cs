using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Core.Interfaces;

/// <summary>Allowlisted official ADB Recovery and ADB Sideload operations.</summary>
public interface IAdbRecoveryClient
{
    /// <summary>Runs <c>adb -s SERIAL sideload &lt;localZipPath&gt;</c> for verified OTA packages.</summary>
    Task<Result<string>> SideloadPackageAsync(
        DeviceSerial serial,
        string localZipPath,
        CancellationToken cancellationToken = default);

    /// <summary>Reads <c>/tmp/recovery.log</c> when exposed by an authorized Recovery environment.</summary>
    Task<Result<string>> ReadRecoveryLogAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default);
}

/// <summary>Allowlisted official Fastboot bootloader unlock inspection and audited flashing unlock operations.</summary>
public interface IFastbootUnlockClient
{
    /// <summary>Runs read-only <c>fastboot -s SERIAL flashing get_unlock_ability</c>. Returns true/false or null if unsupported.</summary>
    Task<Result<bool?>> QueryUnlockAbilityAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default);

    /// <summary>Runs official <c>fastboot -s SERIAL flashing unlock</c>. Device requires physical on-screen confirmation and erases user data.</summary>
    Task<Result<string>> ExecuteFlashingUnlockAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default);
}
