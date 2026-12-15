using DroidForge.Core.Enums;
using DroidForge.Platform.Abstractions;

namespace DroidForge.Platform.Linux;

/// <summary>Linux platform implementation.</summary>
public sealed class LinuxPlatformService(IPlatformEnvironment environment) : PlatformServiceBase(environment)
{
    public override OperatingSystemKind OperatingSystem => OperatingSystemKind.Linux;

    protected override bool IsUsableAbsolutePath(string? path) =>
        !string.IsNullOrWhiteSpace(path)
        && !path.Contains('\0', StringComparison.Ordinal)
        && path.StartsWith('/');

    protected override string GetDefaultDataDirectory()
    {
        var xdgDataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        var root = IsUsableAbsolutePath(xdgDataHome) ? xdgDataHome! : CombinePlatformPath(Home, ".local", "share");
        return CombinePlatformPath(root, "droidforge");
    }

    protected override string GetLegacyDefaultDataDirectory()
    {
        var xdgDataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        var root = IsUsableAbsolutePath(xdgDataHome) ? xdgDataHome! : CombinePlatformPath(Home, ".local", "share");
        return CombinePlatformPath(root, "droidlab");
    }

    protected override IEnumerable<string> GetDefaultSdkPlatformToolsDirectories()
    {
        yield return CombinePlatformPath(Home, "Android", "Sdk", "platform-tools");
    }

    protected override IEnumerable<string> GetWellKnownToolDirectories()
    {
        // Debian/Ubuntu "android-sdk-platform-tools" package and common distribution locations.
        yield return "/usr/lib/android-sdk/platform-tools";
        yield return "/usr/bin";
        yield return "/usr/local/bin";
        yield return "/opt/android-sdk/platform-tools";
    }

    public override IReadOnlyList<string> GetConnectionTroubleshootingHints() =>
    [
        .. CommonHints,
        "A \"no permissions\" state means your user cannot open the USB device. Install udev rules for Android devices (for example the android-udev-rules package) and reconnect the device.",
        "Some distributions also require membership in the plugdev group; log out and back in after changing groups.",
    ];

    public override IReadOnlyList<string> GetKnownLimitations() =>
    [
        "USB access for both ADB and Fastboot depends on udev rules; DroidForge never changes system configuration automatically.",
        "USB hot-plug detection monitors /dev/bus/usb via kernel inotify when accessible, falling back to periodic polling in restricted containers.",
    ];
}
