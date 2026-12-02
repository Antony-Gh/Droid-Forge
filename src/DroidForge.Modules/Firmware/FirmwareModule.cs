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
        Availability = ModuleAvailability.Available,
        RoadmapPhase = "Phase 5 — Active",
        IconKey = "Firmware",
        ActiveCapabilities =
        [
            "Local firmware package import, streaming SHA-256 checksum verification, and archive/partition manifest inspection",
            "11-point pre-flash compatibility validation (archive, SHA-256, manifest allowlist, serial, manufacturer, model/board, variant, region, anti-rollback, battery, bootloader state)",
            "Audited Fastboot flashing restricted to Advanced Mode, 11-point validation pass, allowlisted partitions, and Critical confirmation",
        ],
        SafetyAndPlatformNotes =
        [
            "DroidForge never downloads firmware from untrusted sources and never bypasses OEM signature verification, Secure Boot, or anti-rollback protections.",
        ],
    };
}
