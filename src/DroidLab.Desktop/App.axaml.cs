using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using DroidLab.Application;
using DroidLab.Application.Operations;
using DroidLab.Application.Services;
using DroidLab.Core.Interfaces;
using DroidLab.Desktop.Navigation;
using DroidLab.Desktop.ViewModels;
using DroidLab.Desktop.Views;
using DroidLab.Infrastructure;
using DroidLab.Infrastructure.Database;
using DroidLab.Infrastructure.Logging;
using DroidLab.Platform;
using DroidLab.Platform.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;

namespace DroidLab.Desktop;

public partial class App : Avalonia.Application
{
    private ServiceProvider? _serviceProvider;

    /// <summary>Optional pre-built service provider injected by headless UI tests.</summary>
    public static ServiceProvider? TestServiceProviderOverride { get; set; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _serviceProvider = TestServiceProviderOverride ?? BuildProductionServices();

            var mainViewModel = _serviceProvider.GetRequiredService<MainWindowViewModel>();
            var mainWindow = new MainWindow
            {
                DataContext = mainViewModel,
            };

            desktop.MainWindow = mainWindow;
            desktop.Exit += OnDesktopExit;

            if (TestServiceProviderOverride is null)
            {
                _ = InitializeRuntimeAsync(_serviceProvider);
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    public static ServiceProvider BuildProductionServices(IPlatformService? platformOverride = null)
    {
        var platform = platformOverride ?? PlatformServiceFactory.CreateForCurrentPlatform();
        var liveLogBuffer = new LiveLogBuffer(500);
        var serilogLogger = LoggingConfiguration
            .CreateLoggerConfiguration(platform, liveLogBuffer)
            .CreateLogger();

        Log.Logger = serilogLogger;

        var services = new ServiceCollection();
        services.AddLogging(builder =>
        {
            builder.ClearProviders();
            builder.AddSerilog(serilogLogger, dispose: true);
        });

        services.AddDroidLabApplication();
        services.AddSingleton<ILiveLogBuffer>(liveLogBuffer);
        services.AddDroidLabInfrastructure(platform);
        services.AddDroidLabDesktop();

        return services.BuildServiceProvider();
    }

    public static async Task InitializeRuntimeAsync(IServiceProvider services, bool startAutoRefresh = true)
    {
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("DroidLab.Startup");
        logger.LogInformation("DroidLab 0.1.0 initializing...");

        var settingsService = services.GetRequiredService<ISettingsService>();
        await settingsService.InitializeAsync().ConfigureAwait(false);

        var workspace = services.GetRequiredService<IWorkspaceContext>();
        workspace.MaskSerialNumbers = settingsService.Current.MaskSerialNumbers;
        workspace.IsAdvancedMode = settingsService.Current.StartInAdvancedMode;

        try
        {
            var migrator = services.GetRequiredService<DatabaseMigrator>();
            await migrator.MigrateAsync().ConfigureAwait(false);

            var opRepo = services.GetRequiredService<IOperationRepository>();
            var retentionCutoff = DateTimeOffset.UtcNow.AddDays(-Math.Clamp(settingsService.Current.HistoryRetentionDays, 1, 3650));
            await opRepo.DeleteOlderThanAsync(retentionCutoff).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Database initialization encountered an error; continuing with in-memory session state.");
        }

        var operationEngine = services.GetRequiredService<IOperationEngine>();
        await operationEngine.InitializeAsync().ConfigureAwait(false);

        var toolRegistry = services.GetRequiredService<IToolRegistry>();
        await toolRegistry.DetectAsync().ConfigureAwait(false);

        var deviceRegistry = services.GetRequiredService<IDeviceRegistry>();
        await deviceRegistry.RefreshAsync().ConfigureAwait(false);

        if (startAutoRefresh)
        {
            var autoRefresh = services.GetRequiredService<IAutoRefreshCoordinator>();
            autoRefresh.Start();
        }

        logger.LogInformation("DroidLab startup initialization completed.");
    }

    private void OnDesktopExit(object? sender, ControlledApplicationLifetimeExitEventArgs e)
    {
        if (_serviceProvider is not null && TestServiceProviderOverride is null)
        {
            var logger = _serviceProvider.GetService<ILoggerFactory>()?.CreateLogger("DroidLab.Shutdown");
            logger?.LogInformation("DroidLab shutting down.");

            try
            {
                _serviceProvider.GetService<IAutoRefreshCoordinator>()?.StopAsync().GetAwaiter().GetResult();
            }
            catch
            {
                // Ignore shutdown cancellation exceptions.
            }

            _serviceProvider.Dispose();
            Log.CloseAndFlush();
        }
    }
}
