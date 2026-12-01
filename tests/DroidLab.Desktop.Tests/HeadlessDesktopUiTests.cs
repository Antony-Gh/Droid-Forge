using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using DroidLab.Application;
using DroidLab.Application.Operations;
using DroidLab.Application.Services;
using DroidLab.Core.Enums;
using DroidLab.Core.Interfaces;
using DroidLab.Core.Models;
using DroidLab.Desktop;
using DroidLab.Desktop.Dialogs;
using DroidLab.Desktop.ViewModels;
using DroidLab.Desktop.Views;
using DroidLab.Infrastructure;
using DroidLab.Infrastructure.Database;
using DroidLab.Modules;
using DroidLab.Platform.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(DroidLab.Desktop.Tests.TestAppBuilder))]

namespace DroidLab.Desktop.Tests;

public static class TestAppBuilder
{
    public static Avalonia.AppBuilder BuildAvaloniaApp() =>
        Avalonia.AppBuilder.Configure<App>()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions
            {
                UseHeadlessDrawing = true,
            });
}

public sealed class HeadlessDesktopUiTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _fakeBinDir;

    public HeadlessDesktopUiTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "droidlab-ui-tests-" + Guid.NewGuid().ToString("N"));
        _fakeBinDir = Path.Combine(_tempDir, "bin");
        Directory.CreateDirectory(_fakeBinDir);
        File.WriteAllText(Path.Combine(_fakeBinDir, OperatingSystem.IsWindows() ? "adb.exe" : "adb"), "mock");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup locks.
        }
    }

    [AvaloniaFact]
    public async Task MainWindow_NavigatesAllSections_SwitchesModes_SelectsDevices_AndConfirmsOperations()
    {
        var runner = new UiTestProcessRunner();
        using var sp = BuildDesktopProvider(runner);

        await sp.GetRequiredService<DatabaseMigrator>().MigrateAsync();
        await sp.GetRequiredService<IOperationEngine>().InitializeAsync();
        await sp.GetRequiredService<IToolRegistry>().DetectAsync();
        await sp.GetRequiredService<IDeviceRegistry>().RefreshAsync();

        var mainVm = sp.GetRequiredService<MainWindowViewModel>();
        var window = new MainWindow
        {
            DataContext = mainVm,
        };

        window.Show();
        Dispatcher.UIThread.RunJobs();

        // 1. Verify all 12 navigation sections exist and render real ViewModels
        Assert.Equal(12, mainVm.NavigationItems.Count);
        foreach (var section in Enum.GetValues<NavigationSectionId>())
        {
            mainVm.NavigateTo(section);
            Dispatcher.UIThread.RunJobs();
            Assert.NotNull(mainVm.CurrentPage);
        }

        // Return to Dashboard and verify multi-device state
        mainVm.NavigateTo(NavigationSectionId.Dashboard);
        Dispatcher.UIThread.RunJobs();

        var dashboardVm = Assert.IsType<DashboardViewModel>(mainVm.CurrentPage);
        Assert.Equal(2, dashboardVm.ConnectedCount);
        Assert.Equal(2, dashboardVm.DeviceCards.Count);
        Assert.Equal("Pixel 9", dashboardVm.SelectedDeviceCard?.DisplayName);

        // 2. Select second device (unauthorized) and switch to Advanced Mode without losing selection
        dashboardVm.DeviceCards[1].SelectCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("UNAUTH778899", sp.GetRequiredService<IDeviceRegistry>().SelectedDevice?.Serial);

        mainVm.IsAdvancedMode = true;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("Advanced Mode", mainVm.ModeLabel);
        Assert.True(dashboardVm.IsAdvancedMode);
        Assert.Equal("UNAUTH778899", sp.GetRequiredService<IDeviceRegistry>().SelectedDevice?.Serial);

        // Reselect online device and verify DeviceManager property filter in Advanced Mode
        dashboardVm.DeviceCards[0].SelectCommand.Execute(null);
        mainVm.NavigateTo(NavigationSectionId.DeviceManager);
        Dispatcher.UIThread.RunJobs();

        var deviceMgrVm = Assert.IsType<DeviceManagerViewModel>(mainVm.CurrentPage);
        Assert.True(deviceMgrVm.TotalPropertyCount >= 3);
        deviceMgrVm.PropertySearchText = "Pixel 9";
        Dispatcher.UIThread.RunJobs();
        Assert.Single(deviceMgrVm.FilteredProperties);

        // 3. Trigger confirmation-gated Reboot and verify ModalConfirmationService overlay
        var rebootTask = deviceMgrVm.RebootSystemCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        Assert.True(mainVm.HasActiveConfirmation);
        Assert.NotNull(mainVm.ActiveConfirmation);
        mainVm.ActiveConfirmation!.ConfirmCommand.Execute(null);

        await rebootTask;
        Dispatcher.UIThread.RunJobs();

        Assert.False(mainVm.HasActiveConfirmation);
        Assert.Contains(runner.RebootedSerials, s => s == "ONLINE112233");

        window.Close();
    }

    private ServiceProvider BuildDesktopProvider(UiTestProcessRunner runner)
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        services.AddDroidLabApplication();
        services.AddDroidLabInfrastructure(new UiTestPlatformService(_tempDir, _fakeBinDir));
        services.AddSingleton<IProcessRunner>(runner);
        services.AddDroidLabDesktop();
        return services.BuildServiceProvider();
    }

    private sealed class UiTestProcessRunner : IProcessRunner
    {
        public List<string> RebootedSerials { get; } = [];

        public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
        {
            var args = string.Join(' ', request.Arguments);
            if (args == "version")
            {
                return Task.FromResult(new ProcessResult
                {
                    ExitCode = 0,
                    StandardOutput = "Android Debug Bridge version 1.0.41\nVersion 35.0.2\n",
                });
            }

            if (args == "devices -l")
            {
                return Task.FromResult(new ProcessResult
                {
                    ExitCode = 0,
                    StandardOutput = """
                        List of devices attached
                        ONLINE112233         device usb:1-1 model:Pixel_9 transport_id:1
                        UNAUTH778899         unauthorized usb:1-2 model:Galaxy_S24 transport_id:2
                        """,
                });
            }

            if (request.Arguments is ["-s", var serial, "reboot"])
            {
                RebootedSerials.Add(serial);
                return Task.FromResult(new ProcessResult { ExitCode = 0 });
            }

            return args switch
            {
                "-s ONLINE112233 shell getprop" => Task.FromResult(new ProcessResult
                {
                    ExitCode = 0,
                    StandardOutput = """
                        [ro.product.model]: [Pixel 9]
                        [ro.product.manufacturer]: [Google]
                        [ro.build.version.release]: [15]
                        [ro.build.version.sdk]: [35]
                        """,
                }),
                "-s ONLINE112233 shell dumpsys battery" => Task.FromResult(new ProcessResult
                {
                    ExitCode = 0,
                    StandardOutput = "  level: 91\n  scale: 100\n  status: 5\n",
                }),
                "-s ONLINE112233 shell df -k /data" => Task.FromResult(new ProcessResult
                {
                    ExitCode = 0,
                    StandardOutput = "Filesystem 1K-blocks Used Available Use% Mounted on\n/dev/dm-0 64000000 20000000 44000000 32% /data\n",
                }),
                "-s ONLINE112233 shell settings get global device_name" => Task.FromResult(new ProcessResult
                {
                    ExitCode = 0,
                    StandardOutput = "Pixel 9\n",
                }),
                "-s ONLINE112233 shell cat /proc/uptime" => Task.FromResult(new ProcessResult
                {
                    ExitCode = 0,
                    StandardOutput = "3600.0 7200.0\n",
                }),
                _ => Task.FromResult(new ProcessResult { ExitCode = 1, StandardError = "unhandled" }),
            };
        }
    }

    private sealed class UiTestPlatformService(string dataDir, string binDir) : IPlatformService
    {
        public OperatingSystemKind OperatingSystem => OperatingSystemKind.Windows;
        public string OperatingSystemDescription => "UI Test Host";
        public string ApplicationDataDirectory => dataDir;
        public string LogDirectory => Path.Combine(dataDir, "logs");
        public string DatabasePath => Path.Combine(dataDir, "droidlab.db");
        public string SettingsPath => Path.Combine(dataDir, "settings.json");

        public string GetExecutableFileName(string baseName) =>
            System.OperatingSystem.IsWindows() ? baseName + ".exe" : baseName;

        public IReadOnlyList<ToolSearchLocation> GetToolSearchLocations(ToolKind kind) =>
            [new ToolSearchLocation(binDir, ToolSource.SystemPath)];

        public IReadOnlyList<string> GetConnectionTroubleshootingHints() => ["Check cable"];
        public IReadOnlyList<string> GetKnownLimitations() => ["Polling mode"];
    }
}
