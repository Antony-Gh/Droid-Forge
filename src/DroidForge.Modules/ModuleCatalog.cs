using DroidForge.Modules.AppManager;
using DroidForge.Modules.Backup;
using DroidForge.Modules.ConnectionCenter;
using DroidForge.Modules.Dashboard;
using DroidForge.Modules.DeviceManager;
using DroidForge.Modules.FileManager;
using DroidForge.Modules.Firmware;
using DroidForge.Modules.OperationHistory;
using DroidForge.Modules.Recovery;
using DroidForge.Modules.Repair;
using DroidForge.Modules.Unlock;

namespace DroidForge.Modules;

/// <summary>Ordered catalog of all 12 navigation sections in DroidForge.</summary>
public static class ModuleCatalog
{
    public static IReadOnlyList<ModuleDescriptor> All { get; } =
    [
        DashboardModule.Descriptor,
        DeviceManagerModule.Descriptor,
        ConnectionCenterModule.Descriptor,
        FileManagerModule.Descriptor,
        AppManagerModule.Descriptor,
        BackupModule.Descriptor,
        RepairModule.Descriptor,
        FirmwareModule.Descriptor,
        RecoveryModule.Descriptor,
        UnlockModule.Descriptor,
        OperationHistoryModule.Descriptor,
        OperationHistoryModule.SettingsDescriptor,
    ];

    public static ModuleDescriptor Get(NavigationSectionId id) =>
        All.First(m => m.Id == id);
}
