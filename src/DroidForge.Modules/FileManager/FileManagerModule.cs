namespace DroidForge.Modules.FileManager;

public static class FileManagerModule
{
    public static ModuleDescriptor Descriptor { get; } = new()
    {
        Id = NavigationSectionId.FileManager,
        Title = "File Manager",
        ShortTitle = "File Manager",
        Subtitle = "Browse accessible Android shared storage and manage queued file transfers.",
        Group = NavigationGroup.Management,
        Availability = ModuleAvailability.Foundation,
        RoadmapPhase = "Milestone 2B — Gate 4A",
        IconKey = "Files",
        ActiveCapabilities =
        [
            "Discover accessible Android storage roots and mount capability profiles",
            "Browse directories with breadcrumb navigation, metadata, and access-state badges",
            "Switch devices safely with cancellation and stale-result suppression",
        ],
        PlannedCapabilities =
        [
            "Host file pickers, folder creation, rename, and confirmation-gated deletion (Gate 4B)",
            "Persistent per-device transfer queue panel with byte-level progress and retry (Gate 4C)",
            "Physical Android 13 handset release validation (Gate 3.3 release blocker)",
        ],
        SafetyAndPlatformNotes =
        [
            "Respects Android scoped-storage boundaries; private app sandboxes (/data/data) and root partitions are not claimed as accessible without authorization.",
        ],
    };
}
