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
        Availability = ModuleAvailability.Available,
        RoadmapPhase = "Phase 4 — Active",
        IconKey = "Repair",
        ActiveCapabilities =
        [
            "Automated multi-point device health report (storage thresholds, battery thermal/charge state, package manager responsiveness, uptime, security patch)",
            "Authorized logcat and crash-buffer capture with built-in privacy redaction (emails, IPs, tokens, IMEIs, serials)",
            "Documented, confirmation-gated non-destructive maintenance workflows with prerequisite and data-loss disclosures",
        ],
        SafetyAndPlatformNotes =
        [
            "DroidForge never labels ordinary diagnostics as guaranteed repair and never uses undocumented exploits.",
        ],
    };
}
