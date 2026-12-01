namespace DroidForge.Modules.Unlock;

public static class UnlockModule
{
    public static ModuleDescriptor Descriptor { get; } = new()
    {
        Id = NavigationSectionId.UnlockCenter,
        Title = "Bootloader Unlock Center",
        ShortTitle = "Unlock Center",
        Subtitle = "Bootloader lock state inspection and official OEM unlocking requirement guidance.",
        Group = NavigationGroup.Servicing,
        Availability = ModuleAvailability.Planned,
        RoadmapPhase = "Planned — Phase 6",
        IconKey = "Unlock",
        PlannedCapabilities =
        [
            "Read-only bootloader lock and OEM unlock-allowed state inspection via Fastboot",
            "Manufacturer-specific prerequisites, data-erasure warnings, and official OEM unlock portal guidance",
            "Audited, multi-step confirmation workflow for officially supported Fastboot devices",
        ],
        SafetyAndPlatformNotes =
        [
            "Bootloader unlocking is intentionally disabled in Phase 1 and erases user data when performed.",
            "DroidForge NEVER bypasses Factory Reset Protection (FRP), Google account verification, screen locks, activation locks, or enterprise ownership controls.",
        ],
    };
}
