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
        Availability = ModuleAvailability.Available,
        RoadmapPhase = "Phase 3 — Active",
        IconKey = "Backup",
        ActiveCapabilities =
        [
            "Selective backup jobs for accessible shared storage (DCIM, Pictures, Movies, Documents, Downloads, Music, and custom folders)",
            "Versioned JSON backup manifests with per-file SHA-256 checksums and canonical root hash verification",
            "Standalone archive integrity verification and incomplete-backup marker detection",
            "Restore preview (New vs Exists on device) and confirmation-gated selective restoration",
        ],
        SafetyAndPlatformNotes =
        [
            "Modern Android restricts access to private app data; DroidForge clearly distinguishes selective shared-storage backups from full device images.",
        ],
    };
}
