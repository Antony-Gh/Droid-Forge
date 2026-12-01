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
        Availability = ModuleAvailability.Planned,
        RoadmapPhase = "Planned — Phase 2",
        IconKey = "Files",
        PlannedCapabilities =
        [
            "Browse accessible shared storage (/storage/emulated/0) with metadata and search",
            "Upload and download files and directories with byte-level progress and cancellation",
            "Multi-item transfer queue backed by the central operation engine",
            "Create folders, rename items, and confirmation-gated deletion where permitted",
        ],
        SafetyAndPlatformNotes =
        [
            "Respects Android scoped-storage boundaries; private app sandboxes (/data/data) and root partitions are not claimed as accessible without authorization.",
        ],
    };
}
