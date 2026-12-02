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
        Availability = ModuleAvailability.Available,
        RoadmapPhase = "Phase 6 — Active",
        IconKey = "Unlock",
        ActiveCapabilities =
        [
            "Read-only bootloader lock state, Secure Boot, and OEM unlock-allowed (get_unlock_ability) inspection via Fastboot",
            "Manufacturer-specific prerequisites, data-erasure warnings, and official OEM unlock portal guidance",
            "Audited, multi-step confirmation workflow (Advanced Mode + data-loss acknowledgment + Critical modal) for officially supported Fastboot devices",
        ],
        SafetyAndPlatformNotes =
        [
            "Bootloader unlocking erases all user data and requires physical on-device confirmation.",
            "DroidForge NEVER bypasses Factory Reset Protection (FRP), Google account verification, screen locks, activation locks, or enterprise ownership controls.",
        ],
    };
}
