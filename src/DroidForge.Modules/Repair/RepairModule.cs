namespace DroidForge.Modules.Repair;

public static class RepairModule
{
    public static ModuleDescriptor Descriptor { get; } = new()
    {
        Id = NavigationSectionId.RepairCenter,
        Title = "Diagnostics & Repair Center",
        ShortTitle = "Repair Center",
        Subtitle = "Structured health diagnostics, log collection, and documented maintenance workflows.",
        Group = NavigationGroup.Servicing,
        Availability = ModuleAvailability.Planned,
        RoadmapPhase = "Planned — Phase 4",
        IconKey = "Repair",
        ActiveCapabilities =
        [
            "Host ADB/Fastboot connectivity checks and reboot maintenance are available today in Connection Center and Device Manager",
        ],
        PlannedCapabilities =
        [
            "Automated multi-point device health report (storage thresholds, battery health, package manager status)",
            "Authorized logcat and crash-buffer capture with privacy filtering",
            "Documented, non-destructive maintenance workflows with clear prerequisite and data-loss disclosures",
        ],
        SafetyAndPlatformNotes =
        [
            "DroidForge never labels ordinary diagnostics as guaranteed repair and never uses undocumented exploits.",
        ],
    };
}
