using DroidLab.Core.Interfaces;
using DroidLab.Infrastructure.Adb;
using DroidLab.Infrastructure.Database;
using DroidLab.Infrastructure.Logging;
using DroidLab.Infrastructure.Processes;
using DroidLab.Infrastructure.Storage;
using DroidLab.Platform;
using DroidLab.Platform.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace DroidLab.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddDroidLabInfrastructure(
        this IServiceCollection services,
        IPlatformService? platformService = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var platform = platformService ?? PlatformServiceFactory.CreateForCurrentPlatform();
        services.AddSingleton(platform);

        services.AddSingleton<IProcessRunner, SafeProcessRunner>();
        services.AddSingleton<IToolLocator, ToolLocator>();
        services.AddSingleton<IToolRegistry, ToolRegistry>();
        services.AddSingleton<IAdbClient, AdbClient>();

        services.AddSingleton<ISqliteConnectionFactory, SqliteConnectionFactory>();
        services.AddSingleton<DatabaseMigrator>();
        services.AddSingleton<IOperationRepository, SqliteOperationRepository>();
        services.AddSingleton<IDeviceRepository, SqliteDeviceRepository>();

        services.AddSingleton<ISettingsStore, JsonSettingsStore>();
        services.AddSingleton<ILogExportService, ZipLogExportService>();

        return services;
    }
}
