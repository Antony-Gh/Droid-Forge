namespace DroidForge.Modules.ConnectionCenter;

public static class ConnectionCenterModule
{
    public static ModuleDescriptor Descriptor { get; } = new()
    {
        Id = NavigationSectionId.ConnectionCenter,
        Title = "Connection Center",
        ShortTitle = "Connections",
        Subtitle = "ADB & Fastboot engines, USB hot-plug monitor, Android 11+ Wireless Debugging pairing, and diagnostics.",
        Group = NavigationGroup.Overview,
        Availability = ModuleAvailability.Available,
        RoadmapPhase = "Phase 1.5 (Active)",
        IconKey = "Connection",
        ActiveCapabilities =
        [
            "ADB and Fastboot executable discovery, version verification, and server lifecycle controls",
            "Native USB hot-plug event monitoring (Windows WM_DEVICECHANGE, Linux /dev/bus/usb inotify) with debounced refresh",
            "Android 11+ Wireless Debugging pairing code workflow (adb pair), TCP/TLS connect & disconnect, and mDNS service discovery",
            "Comprehensive host and per-device connection diagnostics with OS-specific driver/udev guidance",
        ],
        SafetyAndPlatformNotes =
        [
            "Wireless Debugging pairing codes are strictly ephemeral and are never written to disk, SQLite, or log files.",
            "Wireless ADB requires the computer and Android device to share a trusted local network with client isolation disabled.",
        ],
    };
}
