using DroidForge.Application.Operations;
using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using Microsoft.Extensions.DependencyInjection;

namespace DroidForge.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddDroidForgeApplication(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<ILiveLogBuffer>(_ => new LiveLogBuffer(500));
        services.AddSingleton<DeviceLockManager>();
        services.AddSingleton<IOperationEngine, OperationEngine>();
        services.AddSingleton<ISettingsService, SettingsService>();
        services.AddSingleton<IDeviceRegistry, DeviceRegistryService>();
        services.AddSingleton<IDiagnosticsService, DiagnosticsService>();
        services.AddSingleton<IDeviceMaintenanceService, DeviceMaintenanceService>();
        services.AddSingleton<IFileManagerService, FileManagerService>();
        services.AddSingleton<IRemoteFilePreviewService, RemoteFilePreviewService>();
        services.AddSingleton<ITransferQueueService, TransferQueueService>();
        services.AddSingleton<IAppIconService, AppIconService>();
        services.AddSingleton<ILocalApkInspector, LocalApkInspector>();
        services.AddSingleton<ICompanionVerificationService, CompanionVerificationService>();
        services.AddSingleton<ICompanionSessionService, CompanionSessionService>();
        services.AddSingleton<IEmbeddedMirrorSetupService, EmbeddedMirrorSetupService>();
        services.AddSingleton<IMirrorSocketCoordinator, MirrorSocketCoordinator>();
        services.AddSingleton<ICleanMirrorService, CleanMirrorService>();
        services.AddSingleton<IMultiDeviceMirrorService, MultiDeviceMirrorService>();
        services.AddSingleton<IScrcpyService, ScrcpyService>();
        services.AddSingleton<IOemCatalogService, OemCatalogService>();
        services.AddSingleton<IDeviceQuirkAdvisor, DeviceQuirkAdvisor>();
        services.AddSingleton<IFleetExecutionService, FleetExecutionService>();
        services.AddSingleton<IAppManagerService, AppManagerService>();
        services.AddSingleton<IBackupService, BackupService>();
        services.AddSingleton<IPimSyncService, PimSyncService>();
        services.AddSingleton<IRepairCenterService, RepairCenterService>();
        services.AddSingleton<IFirmwareCenterService, FirmwareCenterService>();
        services.AddSingleton<IFastbootBatchService, FastbootBatchProfileService>();
        services.AddSingleton<IRootAccessService, RootAccessService>();
        services.AddSingleton<IBootPatchStagingService, BootPatchStagingService>();
        services.AddSingleton<ISamsungOdinService, SamsungOdinService>();
        services.AddSingleton<IRecoveryCenterService, RecoveryCenterService>();
        services.AddSingleton<IUnlockCenterService, UnlockCenterService>();
        services.AddSingleton<IWorkstationPresetService, WorkstationPresetService>();
        services.AddSingleton<IAutoRefreshCoordinator, AutoRefreshCoordinator>();

        return services;
    }
}
