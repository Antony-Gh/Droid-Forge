namespace DroidForge.Modules.Dashboard;

public static class DashboardModule
{
    public static ModuleDescriptor Descriptor { get; } = new()
    {
        Id = NavigationSectionId.Dashboard,
        Title = "Dashboard",
        ShortTitle = "Dashboard",
        Subtitle = "Live overview of connected Android devices, platform tool health, and recent operations.",
        Group = NavigationGroup.Overview,
        Availability = ModuleAvailability.Available,
        RoadmapPhase = "Phase 1 (Active)",
        IconKey = "Dashboard",
        ActiveCapabilities =
        [
            "Real-time summary of connected, authorized, unauthorized, and offline Android devices",
            "ADB and Fastboot host engine availability and version reporting",
            "Multi-device cards with explicit active device selection and serial privacy masking",
            "Selected-device hardware, Android build, battery, storage, and uptime summary",
            "Recent audited operations and error alerts",
        ],
        SafetyAndPlatformNotes =
        [
            "Displays only verified host and device telemetry; unavailable fields are explicitly marked.",
        ],
    };
}
