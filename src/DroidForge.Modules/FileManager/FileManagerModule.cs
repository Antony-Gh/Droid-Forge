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
        RoadmapPhase = "Milestone 2B — Gate 4B",
        IconKey = "Files",
        ActiveCapabilities =
        [
            "Discover accessible Android storage roots and mount capability profiles",
            "Browse directories with breadcrumb navigation, metadata, and access-state badges",
            "Upload and download files via the persistent transfer queue with explicit conflict policies",
            "Create folders, rename items, and confirmation-gated file/directory deletion via OperationEngine",
        ],
        PlannedCapabilities =
        [
            "Persistent per-device transfer queue panel with live progress, cancellation, and retry (Gate 4C)",
            "Integrated File Manager + Transfer Queue workflow polish (Gate 4D)",
            "Physical Android 13 handset release validation (Gate 3.3 release blocker)",
        ],
        SafetyAndPlatformNotes =
        [
            "Respects Android scoped-storage boundaries; private app sandboxes (/data/data) and root partitions are not claimed as accessible without authorization.",
        ],
    };
}
