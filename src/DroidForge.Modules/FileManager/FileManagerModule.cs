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
        Availability = ModuleAvailability.Available,
        RoadmapPhase = "Milestone 2B — Complete",
        IconKey = "Files",
        ActiveCapabilities =
        [
            "Discover accessible Android storage roots and mount capability profiles",
            "Explorer-grade browsing with Back/Forward history, editable address bar, Details & Grid thumbnail views, and Properties pane",
            "Drag-and-drop Copy/Move dialog, Cut/Copy/Paste, direct file opening, and long-click animated multi-selection",
            "Upload and download files via the persistent transfer queue with explicit conflict policies and SHA-256 verification",
            "Create folders/files, rename items, and confirmation-gated deletion via OperationEngine",
        ],
        SafetyAndPlatformNotes =
        [
            "Respects Android scoped-storage boundaries; private app sandboxes (/data/data) and root partitions are not claimed as accessible without authorization.",
        ],
    };
}
