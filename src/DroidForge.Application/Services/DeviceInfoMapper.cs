using System.Globalization;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;

namespace DroidForge.Application.Services;

/// <summary>
/// Maps raw <c>getprop</c> pairs and telemetry into a strongly-typed <see cref="DeviceInfo"/>.
/// Empty values and Android's sentinel <c>"unknown"</c> string are represented as <c>null</c>.
/// </summary>
public static class DeviceInfoMapper
{
    public static DeviceInfo Map(
        IReadOnlyList<DeviceProperty> properties,
        BatteryInfo? battery,
        StorageInfo? storage,
        string? userDeviceName,
        TimeSpan? uptime,
        IReadOnlyList<string> warnings,
        DateTimeOffset retrievedAt,
        StorageInfo? sharedStorage = null,
        string? kernelVersion = null)
    {
        ArgumentNullException.ThrowIfNull(properties);

        var lookup = new Dictionary<string, string>(properties.Count, StringComparer.Ordinal);
        foreach (var prop in properties)
        {
            lookup[prop.Key] = prop.Value;
        }

        int? sdkLevel = null;
        var sdkRaw = Pick(lookup, "ro.build.version.sdk", "ro.system.build.version.sdk");
        if (int.TryParse(sdkRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedSdk) && parsedSdk > 0)
        {
            sdkLevel = parsedSdk;
        }

        var verifiedBoot = Pick(lookup, "ro.boot.verifiedbootstate");
        var lockState = ResolveLockState(Pick(lookup, "ro.boot.flash.locked"), verifiedBoot);
        var oemUnlockSupported = ParseZeroOneBool(Pick(lookup, "ro.oem_unlock_supported"));
        var rawSlot = Pick(lookup, "ro.boot.slot_suffix")?.TrimStart('_');

        return new DeviceInfo
        {
            Model = Pick(lookup, "ro.product.model", "ro.product.system.model", "ro.product.vendor.model"),
            Manufacturer = Pick(lookup, "ro.product.manufacturer", "ro.product.system.manufacturer", "ro.product.vendor.manufacturer"),
            Brand = Pick(lookup, "ro.product.brand", "ro.product.system.brand", "ro.product.vendor.brand"),
            DeviceCodename = Pick(lookup, "ro.product.device", "ro.product.system.device", "ro.product.vendor.device", "ro.build.product"),
            ProductName = Pick(lookup, "ro.product.name", "ro.product.system.name"),
            MarketName = Pick(lookup, "ro.product.marketname", "ro.config.marketing_name", "ro.oppo.market.name", "ro.vendor.oplus.market.name"),
            UserDeviceName = CleanValue(userDeviceName),
            AndroidVersion = Pick(lookup, "ro.build.version.release", "ro.system.build.version.release"),
            SdkLevel = sdkLevel,
            BuildFingerprint = Pick(lookup, "ro.build.fingerprint", "ro.system.build.fingerprint", "ro.vendor.build.fingerprint"),
            BuildId = Pick(lookup, "ro.build.id"),
            BuildDisplayId = Pick(lookup, "ro.build.display.id"),
            SecurityPatch = Pick(lookup, "ro.build.version.security_patch"),
            CpuAbi = Pick(lookup, "ro.product.cpu.abi", "ro.product.cpu.abilist"),
            Hardware = Pick(lookup, "ro.hardware", "ro.boot.hardware"),
            ReportedSerial = Pick(lookup, "ro.serialno", "ro.boot.serialno"),
            LockState = lockState,
            VerifiedBootState = verifiedBoot,
            OemUnlockSupported = oemUnlockSupported,
            ActiveSlot = string.IsNullOrWhiteSpace(rawSlot) ? null : rawSlot,
            BasebandVersion = Pick(lookup, "gsm.version.baseband", "ro.boot.baseband"),
            KernelVersion = CleanValue(kernelVersion) ?? Pick(lookup, "ro.kernel.version"),
            Battery = battery,
            Storage = storage,
            SharedStorage = sharedStorage,
            Uptime = uptime,
            Properties = properties,
            Warnings = warnings,
            RetrievedAt = retrievedAt,
        };
    }

    private static BootloaderLockState ResolveLockState(string? flashLocked, string? verifiedBootState)
    {
        if (flashLocked == "1")
        {
            return BootloaderLockState.Locked;
        }

        if (flashLocked == "0")
        {
            return BootloaderLockState.Unlocked;
        }

        return verifiedBootState?.ToLowerInvariant() switch
        {
            "green" or "yellow" => BootloaderLockState.Locked,
            "orange" => BootloaderLockState.Unlocked,
            _ => BootloaderLockState.Unknown,
        };
    }

    private static bool? ParseZeroOneBool(string? value) => value switch
    {
        "1" or "true" => true,
        "0" or "false" => false,
        _ => null,
    };

    private static string? Pick(Dictionary<string, string> lookup, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (lookup.TryGetValue(key, out var raw))
            {
                var cleaned = CleanValue(raw);
                if (cleaned is not null)
                {
                    return cleaned;
                }
            }
        }

        return null;
    }

    private static string? CleanValue(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        return string.Equals(trimmed, "unknown", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "null", StringComparison.OrdinalIgnoreCase)
            ? null
            : trimmed;
    }
}
