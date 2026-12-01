namespace DroidForge.Modules.AppManager;

public static class AppManagerModule
{
    public static ModuleDescriptor Descriptor { get; } = new()
    {
        Id = NavigationSectionId.AppManager,
        Title = "Application Manager",
        ShortTitle = "App Manager",
        Subtitle = "Inspect user and system packages, install single or split APKs, and export packages.",
        Group = NavigationGroup.Management,
        Availability = ModuleAvailability.Planned,
        RoadmapPhase = "Planned — Phase 2",
        IconKey = "Apps",
        PlannedCapabilities =
        [
            "List user-installed and system packages with version and installer details",
            "Install single APKs and split APK bundles (adb install-multiple) with progress reporting",
            "Confirmation-gated application uninstall (never silently removing system packages)",
            "Export base APK archives where permitted by Android package visibility",
        ],
        SafetyAndPlatformNotes =
        [
            "Uninstalling or disabling system packages can prevent Android from booting and always requires explicit risk confirmation.",
        ],
    };
}
