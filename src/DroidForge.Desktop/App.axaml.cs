using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using DroidForge.Application;
using DroidForge.Application.Operations;
using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Desktop.Localization;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;
using DroidForge.Desktop.ViewModels;
using DroidForge.Desktop.Views;
using DroidForge.Infrastructure;
using DroidForge.Infrastructure.Database;
using DroidForge.Infrastructure.Logging;
using DroidForge.Infrastructure.Storage;
using DroidForge.Platform;
using DroidForge.Platform.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;

namespace DroidForge.Desktop;

public partial class App : Avalonia.Application
{
    private ServiceProvider? _serviceProvider;
    private IWorkspaceContext? _workspaceContext;

    /// <summary>Optional pre-built service provider injected by headless UI tests.</summary>
    public static ServiceProvider? TestServiceProviderOverride { get; set; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _serviceProvider = TestServiceProviderOverride ?? BuildProductionServices();

            var settingsService = _serviceProvider.GetService<ISettingsService>();
            if (TestServiceProviderOverride is null)
            {
                settingsService?.InitializeSynchronously();
            }

            _workspaceContext = _serviceProvider.GetRequiredService<IWorkspaceContext>();
            if (settingsService is not null && TestServiceProviderOverride is null)
            {
                var bootSettings = settingsService.Current;
                _workspaceContext.MaskSerialNumbers = bootSettings.MaskSerialNumbers;
                _workspaceContext.IsAdvancedMode = bootSettings.StartInAdvancedMode;
                _workspaceContext.ThemeMode = bootSettings.ThemeMode;
                _workspaceContext.UiLanguageCode = bootSettings.UiLanguageCode;
            }

            _workspaceContext.ThemeChanged += OnWorkspaceThemeChanged;
            ApplyThemeVariant(_workspaceContext.ThemeMode);

            var existingLanguage = _workspaceContext.UiLanguageCode;
            if (!string.IsNullOrWhiteSpace(existingLanguage))
            {
                Strings.ApplyLanguage(existingLanguage);
            }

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
        var deferredFileSink = new DeferredFileLogSink(liveLogBuffer);
        var levelController = new SerilogLogLevelController();
        var serilogLogger = LoggingConfiguration
            .CreateLoggerConfiguration(platform, liveLogBuffer, deferredFileSink: deferredFileSink, levelSwitch: levelController.LevelSwitch)
            .CreateLogger();

        Log.Logger = serilogLogger;

        var services = new ServiceCollection();
        services.AddLogging(builder =>
        {
            builder.ClearProviders();
            builder.AddSerilog(serilogLogger, dispose: true);
        });

        services.AddDroidForgeApplication();
        services.AddSingleton<ILiveLogBuffer>(liveLogBuffer);
        services.AddSingleton<ILogLevelController>(levelController);
        services.AddSingleton(deferredFileSink);
        services.AddDroidForgeInfrastructure(platform);
        services.AddDroidForgeDesktop();

        return services.BuildServiceProvider();
    }

    public static async Task InitializeRuntimeAsync(IServiceProvider services, bool startAutoRefresh = true)
    {
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("DroidForge.Startup");
        var version = AppVersionResolver.Resolve(typeof(App).Assembly);
        logger.LogInformation("DroidForge {Version} initializing...", version);

        var workspace = services.GetRequiredService<IWorkspaceContext>();
        var legacyMigrator = services.GetService<ILegacyDataMigrator>();
        if (legacyMigrator is not null)
        {
            var migration = await legacyMigrator.EnsureMigratedAsync().ConfigureAwait(false);
            if (migration.Status == DataMigrationStatus.Migrated && !string.IsNullOrWhiteSpace(migration.UserMessage))
            {
                workspace.Notify(migration.UserMessage, NotificationTone.Info);
            }
            else if (migration.Status == DataMigrationStatus.FallbackToLegacy && !string.IsNullOrWhiteSpace(migration.UserMessage))
            {
                workspace.Notify(migration.UserMessage, NotificationTone.Warning);
            }
        }

        var settingsService = services.GetRequiredService<ISettingsService>();
        await settingsService.InitializeAsync().ConfigureAwait(false);

        var runtimePaths = services.GetService<IRuntimeStoragePaths>();
        var deferredFileSink = services.GetService<DeferredFileLogSink>();
        deferredFileSink?.ActivateFileSink(
            runtimePaths?.EffectiveLogDirectory ?? services.GetRequiredService<IPlatformService>().LogDirectory,
            settingsService.Current.LogRetentionDays);

        var currentSettings = settingsService.Current;
        services.GetService<ILogLevelController>()?.SetVerbose(currentSettings.VerboseDiagnosticsLogging);
        void ApplyWorkspaceSettings()
        {
            workspace.MaskSerialNumbers = currentSettings.MaskSerialNumbers;
            workspace.IsAdvancedMode = currentSettings.StartInAdvancedMode;
            workspace.ThemeMode = currentSettings.ThemeMode;
            workspace.UiLanguageCode = currentSettings.UiLanguageCode;
            Strings.ApplyLanguage(currentSettings.UiLanguageCode);
        }

        var dispatcher = services.GetService<IUiDispatcher>();
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.Post(ApplyWorkspaceSettings);
        }
        else
        {
            ApplyWorkspaceSettings();
        }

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

        var transferQueue = services.GetService<ITransferQueueService>();
        if (transferQueue is not null)
        {
            await transferQueue.InitializeAsync().ConfigureAwait(false);
        }

        var toolRegistry = services.GetRequiredService<IToolRegistry>();
        await toolRegistry.DetectAsync().ConfigureAwait(false);

        var deviceRegistry = services.GetRequiredService<IDeviceRegistry>();
        await deviceRegistry.RefreshAsync().ConfigureAwait(false);

        if (startAutoRefresh)
        {
            var autoRefresh = services.GetRequiredService<IAutoRefreshCoordinator>();
            autoRefresh.Start();
        }

        logger.LogInformation("DroidForge startup initialization completed.");
    }

    private void OnWorkspaceThemeChanged(object? sender, EventArgs e)
    {
        if (_workspaceContext is not null)
        {
            ApplyThemeVariant(_workspaceContext.ThemeMode);
        }
    }

    public void ApplyThemeVariant(AppThemeMode mode)
    {
        var variant = mode switch
        {
            AppThemeMode.Light => ThemeVariant.Light,
            AppThemeMode.System => ThemeVariant.Default,
            _ => ThemeVariant.Dark,
        };

        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            RequestedThemeVariant = variant;
        }
        else
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() => RequestedThemeVariant = variant);
        }
    }

    private void OnDesktopExit(object? sender, ControlledApplicationLifetimeExitEventArgs e)
    {
        if (_workspaceContext is not null)
        {
            _workspaceContext.ThemeChanged -= OnWorkspaceThemeChanged;
            _workspaceContext = null;
        }

        if (_serviceProvider is not null && TestServiceProviderOverride is null)
        {
            var provider = _serviceProvider;
            _serviceProvider = null;
            var logger = provider.GetService<ILoggerFactory>()?.CreateLogger("DroidForge.Shutdown");
            logger?.LogInformation("DroidForge shutting down.");

            // Execute async stop/disposal off the UI SynchronizationContext so continuations cannot deadlock on exit.
            try
            {
                Task.Run(async () =>
                {
                    try
                    {
                        var autoRefresh = provider.GetService<IAutoRefreshCoordinator>();
                        if (autoRefresh is not null)
                        {
                            await autoRefresh.StopAsync().ConfigureAwait(false);
                        }
                    }
                    catch
                    {
                    }

                    try
                    {
                        var queue = provider.GetService<ITransferQueueService>();
                        if (queue is not null)
                        {
                            await queue.DisposeAsync().ConfigureAwait(false);
                        }
                    }
                    catch
                    {
                    }

                    try
                    {
                        var childReg = provider.GetService<IChildProcessRegistry>();
                        if (childReg is not null)
                        {
                            await childReg.TerminateAllAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                        }
                    }
                    catch
                    {
                    }
                }).Wait(TimeSpan.FromSeconds(6));
            }
            catch
            {
                // Best-effort bounded shutdown drain.
            }

            provider.Dispose();
            Log.CloseAndFlush();
        }
    }
}
