using DroidLab.Modules.AppManager;
using DroidLab.Modules.Backup;
using DroidLab.Modules.ConnectionCenter;
using DroidLab.Modules.Dashboard;
using DroidLab.Modules.DeviceManager;
using DroidLab.Modules.FileManager;
using DroidLab.Modules.Firmware;
using DroidLab.Modules.OperationHistory;
using DroidLab.Modules.Recovery;
using DroidLab.Modules.Repair;
using DroidLab.Modules.Unlock;

namespace DroidLab.Modules;

/// <summary>Ordered catalog of all 12 navigation sections in DroidLab.</summary>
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
