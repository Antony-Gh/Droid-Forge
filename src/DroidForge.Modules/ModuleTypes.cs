namespace DroidForge.Modules;

/// <summary>Canonical identifier for each primary navigation section in DroidForge.</summary>
public enum NavigationSectionId
{
    Dashboard = 0,
    DeviceManager,
    ConnectionCenter,
    FileManager,
    AppManager,
    BackupRestore,
    RepairCenter,
    FirmwareCenter,
    RecoveryCenter,
    UnlockCenter,
    LogsAndHistory,
    Settings,
}

/// <summary>Implementation maturity of a module in the current release.</summary>
public enum ModuleAvailability
{
    /// <summary>Fully functional in the current release.</summary>
    Available = 0,

    /// <summary>Core foundation is active; expanded workflows arrive in a later phase.</summary>
    Foundation,

    /// <summary>Scheduled for a future roadmap phase; documented and transparently marked as planned.</summary>
    Planned,
}

/// <summary>Logical grouping in the left navigation sidebar.</summary>
public enum NavigationGroup
{
    Overview = 0,
    Management,
    Servicing,
    System,
}
