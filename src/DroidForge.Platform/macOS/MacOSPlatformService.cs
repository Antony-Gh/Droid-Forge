using DroidForge.Core.Enums;
using DroidForge.Platform.Abstractions;

namespace DroidForge.Platform.MacOS;

/// <summary>macOS platform implementation.</summary>
public sealed class MacOSPlatformService(IPlatformEnvironment environment) : PlatformServiceBase(environment)
{
    public override OperatingSystemKind OperatingSystem => OperatingSystemKind.MacOS;

    protected override bool IsUsableAbsolutePath(string? path) =>
        !string.IsNullOrWhiteSpace(path)
        && !path.Contains('\0', StringComparison.Ordinal)
        && path.StartsWith('/');

    protected override string GetDefaultDataDirectory() =>
        CombinePlatformPath(Home, "Library", "Application Support", "DroidForge");

    protected override string GetLegacyDefaultDataDirectory() =>
        CombinePlatformPath(Home, "Library", "Application Support", "DroidLab");

    protected override IEnumerable<string> GetDefaultSdkPlatformToolsDirectories()
    {
        yield return CombinePlatformPath(Home, "Library", "Android", "sdk", "platform-tools");
    }

    protected override IEnumerable<string> GetWellKnownToolDirectories()
    {
        // GUI applications on macOS do not inherit the shell PATH, so Homebrew locations are searched explicitly.
        yield return "/opt/homebrew/bin";
        yield return "/usr/local/bin";
    }

    public override IReadOnlyList<string> GetConnectionTroubleshootingHints() =>
    [
        .. CommonHints,
        "macOS does not need a USB driver for ADB. On Apple silicon Macs, approve the \"Allow accessory to connect\" prompt when the device is plugged in.",
        "Avoid running Android File Transfer or other MTP tools at the same time, as they can hold the USB interface.",
    ];

    public override IReadOnlyList<string> GetKnownLimitations() =>
    [
        "Applications launched from Finder do not inherit the shell PATH; configure the ADB/Fastboot path in Settings if it is not detected.",
        "USB hot-plug detection uses macOS IOKit (IOUSBHostDevice notifications) when available, falling back cleanly to configurable periodic polling if IOKit initialization is unavailable.",
    ];
}
