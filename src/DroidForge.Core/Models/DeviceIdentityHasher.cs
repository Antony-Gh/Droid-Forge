using System.Security.Cryptography;
using System.Text;

namespace DroidForge.Core.Models;

/// <summary>
/// Computes a deterministic device hardware/build identity digest keyed to build fingerprint and serial metadata.
/// </summary>
public static class DeviceIdentityHasher
{
    public static string Compute(AndroidDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        return Compute(
            device.Info?.BuildFingerprint,
            device.Serial,
            device.Info?.Model ?? device.ListingModel,
            device.Info?.Manufacturer);
    }

    public static string Compute(string? buildFingerprint, string serial, string? model = null, string? manufacturer = null)
    {
        var canonical = string.Join('|',
            (buildFingerprint ?? string.Empty).Trim(),
            serial.Trim(),
            (manufacturer ?? string.Empty).Trim(),
            (model ?? string.Empty).Trim());
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(hash)[..24].ToLowerInvariant();
    }
}
