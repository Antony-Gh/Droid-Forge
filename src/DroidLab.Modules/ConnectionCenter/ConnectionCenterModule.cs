namespace DroidLab.Modules.ConnectionCenter;

public static class ConnectionCenterModule
{
    public static ModuleDescriptor Descriptor { get; } = new()
    {
        Id = NavigationSectionId.ConnectionCenter,
        Title = "Connection Center",
        ShortTitle = "Connections",
        Subtitle = "Platform tool diagnostics, ADB server lifecycle controls, and OS-specific USB troubleshooting.",
        Group = NavigationGroup.Overview,
        Availability = ModuleAvailability.Foundation,
        RoadmapPhase = "Phase 1 / Phase 1.5",
        IconKey = "Connection",
        ActiveCapabilities =
        [
            "ADB and Fastboot executable discovery, path verification, and version inspection",
            "Audited ADB server start and restart controls",
            "Structured host and device connection diagnostics",
            "Platform-specific USB driver and udev permission troubleshooting guidance",
        ],
        PlannedCapabilities =
        [
            "Native OS USB hot-plug event monitoring (Phase 1.5)",
            "Android 11+ Wireless Debugging pairing code and mDNS discovery workflow (Phase 1.5 / Phase 6)",
            "Fastboot bootloader transport enumeration (Phase 1.5)",
        ],
        SafetyAndPlatformNotes =
        [
            "Restarting the ADB server briefly interrupts active ADB sessions across all connected devices.",
        ],
    };
}
