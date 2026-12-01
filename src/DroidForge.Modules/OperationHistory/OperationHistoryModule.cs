namespace DroidForge.Modules.OperationHistory;

public static class OperationHistoryModule
{
    public static ModuleDescriptor Descriptor { get; } = new()
    {
        Id = NavigationSectionId.LogsAndHistory,
        Title = "Logs & Operation History",
        ShortTitle = "Logs & History",
        Subtitle = "Persisted operation audit history, per-operation logs, and diagnostic log export.",
        Group = NavigationGroup.System,
        Availability = ModuleAvailability.Available,
        RoadmapPhase = "Phase 1 (Active)",
        IconKey = "History",
        ActiveCapabilities =
        [
            "SQLite-persisted operation history across sessions with status, risk level, duration, and error details",
            "Per-operation structured audit log viewer",
            "One-click diagnostic log bundle (.zip) export and history retention cleanup",
        ],
        SafetyAndPlatformNotes =
        [
            "Sensitive paths and arguments are sanitized before logging; credentials and private file contents are never recorded.",
        ],
    };

    public static ModuleDescriptor SettingsDescriptor { get; } = new()
    {
        Id = NavigationSectionId.Settings,
        Title = "Settings",
        ShortTitle = "Settings",
        Subtitle = "Configure platform tool paths, polling intervals, privacy masking, Modes, and data retention.",
        Group = NavigationGroup.System,
        Availability = ModuleAvailability.Available,
        RoadmapPhase = "Phase 1 (Active)",
        IconKey = "Settings",
        ActiveCapabilities =
        [
            "Explicit ADB and Fastboot executable path overrides with immediate validation",
            "Automatic device scan toggle, scan interval, and command timeout controls",
            "Serial number privacy masking and default Normal / Advanced Mode preferences",
            "Log and operation history retention configuration",
        ],
    };
}
