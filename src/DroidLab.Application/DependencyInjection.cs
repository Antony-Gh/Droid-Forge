using DroidLab.Application.Operations;
using DroidLab.Application.Services;
using DroidLab.Application.UseCases;
using Microsoft.Extensions.DependencyInjection;

namespace DroidLab.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddDroidLabApplication(this IServiceCollection services)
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
        services.AddSingleton<IAutoRefreshCoordinator, AutoRefreshCoordinator>();

        return services;
    }
}
