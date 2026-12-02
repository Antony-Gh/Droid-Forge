namespace DroidForge.Modules.Recovery;

public static class RecoveryModule
{
    public static ModuleDescriptor Descriptor { get; } = new()
    {
        Id = NavigationSectionId.RecoveryCenter,
        Title = "Recovery Center",
        ShortTitle = "Recovery Center",
        Subtitle = "Recovery and ADB sideload state detection, OTA package validation, and guided recovery workflows.",
        Group = NavigationGroup.Servicing,
        Availability = ModuleAvailability.Available,
        RoadmapPhase = "Phase 6 — Active",
        IconKey = "Recovery",
        ActiveCapabilities =
        [
            "Recovery and ADB sideload state detection with controlled reboot transitions",
            "Authorized OTA package (.zip) SHA-256 verification, payload/metadata inspection, and audited adb sideload",
            "Recovery log (/tmp/recovery.log) inspection where exposed by the recovery environment",
            "Model-specific documented OEM key-combination recovery entry guides",
        ],
        SafetyAndPlatformNotes =
        [
            "Uses only official ADB sideload and documented recovery interfaces; no exploit-based recovery methods are implemented.",
        ],
    };
}
