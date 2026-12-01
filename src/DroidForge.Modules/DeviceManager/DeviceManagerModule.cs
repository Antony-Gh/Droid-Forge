namespace DroidForge.Modules.DeviceManager;

public static class DeviceManagerModule
{
    public static ModuleDescriptor Descriptor { get; } = new()
    {
        Id = NavigationSectionId.DeviceManager,
        Title = "Device Manager",
        ShortTitle = "Device Manager",
        Subtitle = "Unified ADB & Fastboot device inventory, bootloader variables, hardware identity, and mode transitions.",
        Group = NavigationGroup.Overview,
        Availability = ModuleAvailability.Available,
        RoadmapPhase = "Phase 1.5 (Active)",
        IconKey = "Devices",
        ActiveCapabilities =
        [
            "Unified ADB + Fastboot inventory classifying System, Recovery, Sideload, Rescue, Bootloader, and Fastbootd modes",
            "Hardware, OS build, kernel, baseband, active A/B slot, bootloader lock state, battery, and /data + /sdcard storage inspection",
            "Read-only Fastboot bootloader variable inspection (product, variant, lock state, secure boot, slots, bootloader version)",
            "Confirmation-gated reboot actions across ADB and Fastboot transports",
            "Searchable Android getprop and Fastboot getvar inspector in Advanced Mode",
        ],
        PlannedCapabilities =
        [
            "Detailed sensor and display hardware profile (Phase 2)",
        ],
        SafetyAndPlatformNotes =
        [
            "Every ADB and Fastboot command binds explicitly via -s <serial> so operations never target an unintended device.",
            "Fastboot integration in Phase 1.5 is strictly read-only plus reboot; partition writes remain disabled.",
        ],
    };
}
