namespace DroidForge.Modules.Backup;

public static class BackupModule
{
    public static ModuleDescriptor Descriptor { get; } = new()
    {
        Id = NavigationSectionId.BackupRestore,
        Title = "Backup & Restore Center",
        ShortTitle = "Backup & Restore",
        Subtitle = "Selective file backups with SHA-256 manifests, integrity verification, and restore previews.",
        Group = NavigationGroup.Management,
        Availability = ModuleAvailability.Planned,
        RoadmapPhase = "Planned — Phase 3",
        IconKey = "Backup",
        PlannedCapabilities =
        [
            "Selective backup jobs for accessible shared storage, photos, videos, and documents",
            "Versioned JSON backup manifests with per-file SHA-256 checksums",
            "Standalone backup archive integrity verification and incomplete-backup detection",
            "Restore preview and selective file restoration without overwriting existing backups silently",
        ],
        SafetyAndPlatformNotes =
        [
            "Modern Android restricts access to private app data; DroidForge clearly distinguishes selective shared-storage backups from full device images.",
        ],
    };
}
