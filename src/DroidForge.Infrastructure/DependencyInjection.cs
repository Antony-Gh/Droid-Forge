using DroidForge.Application.Services;
using DroidForge.Core.Interfaces;
using DroidForge.Infrastructure.Adb;
using DroidForge.Infrastructure.Adb.Sync;
using DroidForge.Infrastructure.Companion;
using DroidForge.Infrastructure.Database;
using DroidForge.Infrastructure.Fastboot;
using DroidForge.Infrastructure.Logging;
using DroidForge.Infrastructure.Mirror;
using DroidForge.Infrastructure.Processes;
using DroidForge.Infrastructure.Samsung;
using DroidForge.Infrastructure.Storage;
using DroidForge.Infrastructure.Usb;
using DroidForge.Platform;
using DroidForge.Platform.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace DroidForge.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddDroidForgeInfrastructure(
        this IServiceCollection services,
        IPlatformService? platformService = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var platform = platformService ?? PlatformServiceFactory.CreateForCurrentPlatform();
        services.AddSingleton(platform);
        services.AddSingleton<IRuntimeStoragePaths, RuntimeStoragePaths>();
        services.AddSingleton<ILegacyDataMigrator, LegacyDataMigrator>();

        services.AddSingleton<IChildProcessRegistry, ChildProcessRegistry>();
        services.AddSingleton<IProcessRunner, SafeProcessRunner>();
        services.AddSingleton<IScrcpyLauncher, ScrcpyProcessLauncher>();
        services.AddSingleton<IToolLocator, ToolLocator>();
        services.AddSingleton<IToolRegistry, ToolRegistry>();
        services.AddSingleton<IPlatformToolsDownloader, PlatformToolsDownloader>();
        services.AddSingleton<IAdbClient, AdbClient>();
        services.AddSingleton<IAdbDiagnosticsClient, AdbDiagnosticsClient>();
        services.AddSingleton<IAdbRecoveryClient, AdbRecoveryClient>();
        services.AddSingleton<IAdbFileMutationClient, AdbFileMutationClient>();
        services.AddSingleton<IAdbPackageClient, AdbPackageClient>();
        services.AddSingleton<ICompanionRpcClient, AdbCompanionRpcClient>();
        services.AddSingleton<ICompanionApkLocator, CompanionApkLocator>();
        services.AddSingleton<IMirrorSessionClient, AdbMirrorSessionClient>();
        services.AddSingleton<IFfmpegToolManager, FfmpegToolManager>();
        services.AddSingleton<IMirrorVideoDecoderFactory, FfmpegPipeVideoDecoderFactory>();
        services.AddSingleton<IMirrorVideoRecorderFactory, FfmpegMirrorRecorderFactory>();
        services.AddSingleton<IMirrorAudioDecoderFactory, FfmpegPipeAudioDecoderFactory>();
        services.AddSingleton<IMirrorAudioSinkFactory, MirrorAudioSinkFactory>();
        services.AddSingleton<IAdbSocketFactory, LoopbackAdbSocketFactory>();
        services.AddSingleton<AdbDaemonTransport>();
        services.AddSingleton<IAdbDeviceTracker, AdbDeviceTracker>();
        services.AddSingleton<IAdbSyncClient, AdbSyncClient>();
        services.AddSingleton<IFastbootClient, FastbootClient>();
        services.AddSingleton<IFastbootFlashClient, FastbootFlashClient>();
        services.AddSingleton<IFastbootUnlockClient, FastbootUnlockClient>();
        services.AddSingleton<IRootMaintenanceClient, RootMaintenanceClient>();
        services.AddSingleton<ILokeUsbChannelFactory, PlatformLokeUsbChannelFactory>();
        services.AddSingleton<ISamsungDownloadFlashClient, SamsungDownloadFlashClient>();
        services.AddSingleton<IUsbMonitor>(sp => UsbMonitorFactory.CreateForCurrentPlatform(sp.GetRequiredService<ILoggerFactory>()));

        services.AddSingleton<ISqliteConnectionFactory>(sp =>
            new SqliteConnectionFactory(sp.GetRequiredService<IRuntimeStoragePaths>()));
        services.AddSingleton<DatabaseMigrator>();
        services.AddSingleton<IOperationRepository, SqliteOperationRepository>();
        services.AddSingleton<IDeviceRepository, SqliteDeviceRepository>();
        services.AddSingleton<ITransferJobRepository, SqliteTransferJobRepository>();
        services.AddSingleton<IBackupRepository, SqliteBackupRepository>();
        services.AddSingleton<IDiagnosticReportRepository, SqliteDiagnosticReportRepository>();
        services.AddSingleton<IFirmwareRepository, SqliteFirmwareRepository>();
        services.AddSingleton<IUndoJournalRepository, SqliteUndoJournalRepository>();

        services.TryAddSingleton<ILogLevelController>(_ => new SerilogLogLevelController());
        services.AddSingleton<ISettingsStore>(sp =>
            new JsonSettingsStore(sp.GetRequiredService<IRuntimeStoragePaths>(), sp.GetRequiredService<ILogger<JsonSettingsStore>>()));
        services.AddSingleton<ILogExportService>(sp =>
            new ZipLogExportService(sp.GetRequiredService<IRuntimeStoragePaths>()));

        return services;
    }
}
