using DroidForge.Core.Enums;
using DroidForge.Core.Models;

namespace DroidForge.Application.Services;

public sealed record DeviceQuirkHint(
    string Id,
    string Vendor,
    string Title,
    string Severity,
    string Guidance);

public interface IDeviceQuirkAdvisor
{
    IReadOnlyList<DeviceQuirkHint> Analyze(AndroidDevice? device);
}

/// <summary>
/// Produces OEM- and transport-specific troubleshooting guidance for connected Android devices
/// without touching or weakening device security checks.
/// </summary>
public sealed class DeviceQuirkAdvisor : IDeviceQuirkAdvisor
{
    public IReadOnlyList<DeviceQuirkHint> Analyze(AndroidDevice? device)
    {
        if (device is null)
        {
            return [];
        }

        var hints = new List<DeviceQuirkHint>();
        var vendorText = $"{device.Info?.Manufacturer} {device.Info?.Brand} {device.Info?.Model} {device.ListingModel} {device.ListingProduct}";

        if (ContainsAny(vendorText, "Xiaomi", "Redmi", "POCO"))
        {
            hints.Add(new DeviceQuirkHint(
                "xiaomi-usb-security",
                "Xiaomi / MIUI / HyperOS",
                "MIUI 'Install via USB' & Security Settings",
                "Warning",
                "If APK installs fail with INSTALL_FAILED_USER_RESTRICTED or pm grant returns SecurityException, enable both 'Install via USB' and 'USB debugging (Security settings)' inside Developer options (requires active SIM/Mi account verification on stock ROMs)."));
        }

        if (ContainsAny(vendorText, "Samsung", "samsung"))
        {
            hints.Add(new DeviceQuirkHint(
                "samsung-auto-blocker",
                "Samsung One UI",
                "Auto Blocker & Deep Sleeping Apps",
                "Warning",
                "One UI 6+ Auto Blocker rejects ADB APK sideloading even when USB debugging is authorized. Toggle Settings > Security and privacy > Auto Blocker off temporarily during sideload workflows, and watch Deep Sleeping Apps if background transfers pause."));
        }

        if (ContainsAny(vendorText, "OnePlus", "OPPO", "Realme", "OPLUS"))
        {
            hints.Add(new DeviceQuirkHint(
                "oplus-permission-monitoring",
                "OnePlus / OPPO / Realme",
                "Disable Permission Monitoring",
                "Info",
                "If permission grants or app-ops toggles fail via ADB, scroll to the bottom of Developer options and enable 'Disable permission monitoring'."));
        }

        if (ContainsAny(vendorText, "Motorola", "motorola", "moto"))
        {
            hints.Add(new DeviceQuirkHint(
                "moto-usb-mode",
                "Motorola",
                "Default USB Configuration",
                "Info",
                "If the RSA authorization prompt stops appearing on reconnect, set Developer options > Default USB configuration to 'File Transfer (MTP)' and replug."));
        }

        if (device.Status is DeviceStatus.Unauthorized or DeviceStatus.Offline or DeviceStatus.NoPermissions)
        {
            hints.Add(new DeviceQuirkHint(
                "adb-transport-recovery",
                "ADB Transport",
                $"Connection Attention ({device.Status})",
                "Warning",
                device.Status switch
                {
                    DeviceStatus.Unauthorized => "Unlock the screen and accept the RSA key dialog. If absent, revoke USB debugging authorizations in Developer options, switch USB mode to File Transfer, or try a motherboard USB 2.0/Type-A port.",
                    DeviceStatus.Offline => "ADB sees the interface but cannot handshake. Replug with a verified data cable, toggle USB debugging off/on, or run Restart Server in Connection Center.",
                    DeviceStatus.NoPermissions => "Host OS denied USB interface access (missing udev rule on Linux or locked driver on Windows). Install or refresh udev rules for Android vendor IDs.",
                    _ => "Inspect USB cable and port stability.",
                }));
        }

        return hints;
    }

    private static bool ContainsAny(string source, params string[] terms) =>
        terms.Any(term => source.Contains(term, StringComparison.OrdinalIgnoreCase));
}
