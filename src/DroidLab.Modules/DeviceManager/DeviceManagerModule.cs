namespace DroidLab.Modules.DeviceManager;

public static class DeviceManagerModule
{
    public static ModuleDescriptor Descriptor { get; } = new()
    {
        Id = NavigationSectionId.DeviceManager,
        Title = "Device Manager",
        ShortTitle = "Device Manager",
        Subtitle = "Inspect connected devices, hardware identity, battery, storage, and system properties.",
        Group = NavigationGroup.Overview,
        Availability = ModuleAvailability.Available,
        RoadmapPhase = "Phase 1 (Active)",
        IconKey = "Devices",
        ActiveCapabilities =
        [
            "Multi-device inventory with connection state, transport classification, and session timestamps",
            "Hardware, OS version, SDK level, security patch, CPU ABI, and build fingerprint inspection",
            "Battery health/charge telemetry and /data partition storage breakdown",
            "Confirmation-gated reboot actions (System, Recovery, Bootloader, Sideload) for authorized devices",
            "Searchable Android system property inspector (getprop) in Advanced Mode",
        ],
        PlannedCapabilities =
        [
            "Fastboot variable inspection and bootloader device enumeration (Phase 1.5)",
            "Detailed partition table and sensor inventory (Phase 2)",
        ],
        SafetyAndPlatformNotes =
        [
            "Every device command binds explicitly via adb -s <serial> so operations never target an unintended phone.",
            "Unauthorized or offline devices cannot be queried until USB debugging is authorized on the device screen.",
        ],
    };
}
