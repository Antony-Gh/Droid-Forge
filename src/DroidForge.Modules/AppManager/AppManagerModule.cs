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
        Availability = ModuleAvailability.Available,
        RoadmapPhase = "Milestone 2C — Application Manager",
        IconKey = "Apps",
        ActiveCapabilities =
        [
            "Enumerate user-installed, system, and disabled Android packages with instant search and scope filtering",
            "Inspect package versions, SDK targets, installer source, APK paths, and granted/requested permissions",
            "Install single APKs (adb install) and split APK bundles (adb install-multiple) with INSTALL_FAILED_* diagnostics",
            "Confirmation-gated uninstall, enable/disable, force-stop, and atomic base APK export over ADB Sync",
        ],
        SafetyAndPlatformNotes =
        [
            "Critical Android OS packages are protected from removal or disabling; removing or disabling non-critical system packages requires Advanced Mode and explicit confirmation.",
        ],
    };
}
