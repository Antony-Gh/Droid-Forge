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
        Availability = ModuleAvailability.Planned,
        RoadmapPhase = "Planned — Phase 6",
        IconKey = "Recovery",
        ActiveCapabilities =
        [
            "Recovery and sideload ADB states are already classified during device enumeration in Phase 1",
        ],
        PlannedCapabilities =
        [
            "Authorized OTA / recovery package verification and adb sideload progress tracking",
            "Recovery log inspection where exposed by the recovery environment",
            "Model-specific documented key-combination and recovery entry guides",
        ],
        SafetyAndPlatformNotes =
        [
            "Uses only official ADB sideload and documented recovery interfaces; no exploit-based recovery methods are implemented.",
        ],
    };
}
