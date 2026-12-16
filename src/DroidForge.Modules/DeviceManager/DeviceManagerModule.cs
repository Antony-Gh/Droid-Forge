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
        RoadmapPhase = "Active (Core & Mirroring)",
        IconKey = "Devices",
        ActiveCapabilities =
        [
            "Unified ADB + Fastboot inventory classifying System, Recovery, Sideload, Rescue, Bootloader, and Fastbootd modes",
            "Hardware, OS build, kernel, baseband, active A/B slot, bootloader lock state, battery, and /data + /sdcard storage inspection",
            "Read-only Fastboot bootloader variable inspection (product, variant, lock state, secure boot, slots, bootloader version)",
            "Confirmation-gated reboot actions across ADB and Fastboot transports",
            "Searchable Android getprop and Fastboot getvar inspector in Advanced Mode",
            "Embedded clean-room DFCP/1 screen mirroring (H.264/H.265, input, clipboard), external scrcpy controls, and instant PNG screenshots",
            "Developer quick toggles, top-activity inspection, reusable device profiles, and multi-device fleet execution",
        ],
        SafetyAndPlatformNotes =
        [
            "Every ADB and Fastboot command binds explicitly via -s <serial> so operations never target an unintended device.",
            "Fastboot operations in Device Manager are read-only getvar inspection plus confirmation-gated reboots; audited partition flashing and bootloader unlock live in Firmware Center and Unlock Center.",
        ],
    };
}
