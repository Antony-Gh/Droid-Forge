using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Core.Interfaces;

/// <summary>
/// Strictly allowlisted Fastboot flashing client for Phase 5.
/// Only permits documented allowlisted partitions or verified Fastboot update zips.
/// Never bypasses Secure Boot, OEM signatures, or anti-rollback protections.
/// </summary>
public interface IFastbootFlashClient
{
    /// <summary>Runs <c>fastboot -s SERIAL flash &lt;partition&gt; &lt;localImagePath&gt;</c> for allowlisted partitions.</summary>
    Task<Result<string>> FlashPartitionAsync(
        DeviceSerial serial,
        string partitionName,
        string localImagePath,
        CancellationToken cancellationToken = default);

    /// <summary>Runs <c>fastboot -s SERIAL update &lt;localZipPath&gt;</c> for verified Fastboot update archives.</summary>
    Task<Result<string>> FlashUpdateZipAsync(
        DeviceSerial serial,
        string localZipPath,
        CancellationToken cancellationToken = default);
}
