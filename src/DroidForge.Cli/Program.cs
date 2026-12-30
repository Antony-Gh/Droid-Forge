using DroidForge.Application;
using DroidForge.Application.Services;
using DroidForge.Cli;
using DroidForge.Core.Interfaces;
using DroidForge.Infrastructure;
using DroidForge.Infrastructure.Database;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

var services = new ServiceCollection();
services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
services.AddDroidForgeInfrastructure();
services.AddDroidForgeApplication();
services.AddSingleton(new CliConfirmationService(autoApproveMutations: false));
services.AddSingleton<IConfirmationService>(sp => sp.GetRequiredService<CliConfirmationService>());
services.AddSingleton<CliCommandDispatcher>(sp => new CliCommandDispatcher(
    sp.GetRequiredService<IToolRegistry>(),
    sp.GetRequiredService<IDeviceRegistry>(),
    sp.GetRequiredService<IDiagnosticsService>(),
    sp.GetRequiredService<DroidForge.Application.UseCases.IDeviceMaintenanceService>(),
    sp.GetRequiredService<DroidForge.Application.UseCases.IAppManagerService>(),
    sp.GetRequiredService<IFleetExecutionService>(),
    sp.GetRequiredService<CliConfirmationService>(),
    Console.Out,
    Console.Error,
    sp.GetRequiredService<IRepairCenterService>(),
    sp.GetRequiredService<IRootAccessService>(),
    sp.GetRequiredService<ISamsungOdinService>(),
    sp.GetRequiredService<IBootPatchStagingService>(),
    sp.GetRequiredService<IBackupService>(),
    sp.GetRequiredService<DroidForge.Application.UseCases.IFileManagerService>(),
    sp.GetRequiredService<ITransferQueueService>(),
    sp.GetRequiredService<ICompanionSessionService>()));

await using var provider = services.BuildServiceProvider();
await provider.GetRequiredService<DatabaseMigrator>().MigrateAsync().ConfigureAwait(false);
await provider.GetRequiredService<ISettingsService>().InitializeAsync().ConfigureAwait(false);
await provider.GetRequiredService<DroidForge.Application.Operations.IOperationEngine>().InitializeAsync().ConfigureAwait(false);

var dispatcher = provider.GetRequiredService<CliCommandDispatcher>();
return await dispatcher.ExecuteAsync(args).ConfigureAwait(false);
