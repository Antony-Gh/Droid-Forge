namespace DroidForge.Modules.Firmware;

public static class FirmwareModule
{
    public static ModuleDescriptor Descriptor { get; } = new()
    {
        Id = NavigationSectionId.FirmwareCenter,
        Title = "Firmware Center",
        ShortTitle = "Firmware Center",
        Subtitle = "Local firmware library, archive inspection, SHA-256 verification, and strict compatibility checks.",
        Group = NavigationGroup.Servicing,
        Availability = ModuleAvailability.Planned,
        RoadmapPhase = "Planned — Phase 5",
        IconKey = "Firmware",
        PlannedCapabilities =
        [
            "Local firmware package import, SHA-256 checksum verification, and archive/partition manifest inspection",
            "11-point pre-flash compatibility validation (exact model, hardware variant, carrier/region, anti-rollback, battery, bootloader state)",
            "Documented flashing workflows restricted to verified, officially supported devices",
        ],
        SafetyAndPlatformNotes =
        [
            "Firmware flashing is intentionally disabled in Phase 1.",
            "DroidForge never downloads firmware from untrusted sources and never bypasses OEM signature verification, Secure Boot, or anti-rollback protections.",
        ],
    };
}
