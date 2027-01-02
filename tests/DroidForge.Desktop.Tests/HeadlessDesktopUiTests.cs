using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DroidForge.Application;
using DroidForge.Application.Operations;
using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Desktop;
using DroidForge.Desktop.Dialogs;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.ViewModels;
using DroidForge.Desktop.Views;
using DroidForge.Infrastructure;
using DroidForge.Infrastructure.Database;
using DroidForge.Modules;
using DroidForge.Platform.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(DroidForge.Desktop.Tests.TestAppBuilder))]

namespace DroidForge.Desktop.Tests;

public static class TestAppBuilder
{
    public static Avalonia.AppBuilder BuildAvaloniaApp() =>
        Avalonia.AppBuilder.Configure<App>()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions
            {
                UseHeadlessDrawing = true,
            });
}

[Collection("DesktopStaticUiState")]
public sealed class HeadlessDesktopUiTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _fakeBinDir;

    public HeadlessDesktopUiTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "droidforge-ui-tests-" + Guid.NewGuid().ToString("N"));
        _fakeBinDir = Path.Combine(_tempDir, "bin");
        Directory.CreateDirectory(_fakeBinDir);
        File.WriteAllText(Path.Combine(_fakeBinDir, OperatingSystem.IsWindows() ? "adb.exe" : "adb"), "mock");
        File.WriteAllText(Path.Combine(_fakeBinDir, OperatingSystem.IsWindows() ? "fastboot.exe" : "fastboot"), "mock");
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

        Assert.Equal(Avalonia.Controls.WindowState.Maximized, window.WindowState);
        Assert.Equal(mainVm.WindowTitle, window.Title);
        Assert.StartsWith("8.5.0", mainVm.AppVersion, StringComparison.Ordinal);
        Assert.Contains(mainVm.AppVersion, mainVm.StatusBarHostText, StringComparison.Ordinal);
        Assert.False(mainVm.IsSidebarCollapsed);
        Assert.Equal(256, mainVm.SidebarWidth);
        mainVm.ToggleSidebarCommand.Execute(null);
        Assert.True(mainVm.IsSidebarCollapsed);
        Assert.Equal(68, mainVm.SidebarWidth);
        mainVm.ToggleSidebarCommand.Execute(null);
        Assert.False(mainVm.IsSidebarCollapsed);

        // Verify 4-second auto-dismiss toast behavior (accelerated to 80ms for deterministic test)
        Assert.Equal(TimeSpan.FromSeconds(4), mainVm.NotificationAutoDismissDelay);
        mainVm.NotificationAutoDismissDelay = TimeSpan.FromMilliseconds(80);
        sp.GetRequiredService<IWorkspaceContext>().Notify("Toast auto-dismiss check", NotificationTone.Success);
        Dispatcher.UIThread.RunJobs();
        Assert.True(mainVm.HasNotification);
        Assert.True(mainVm.IsNotificationSuccess);
        for (var i = 0; i < 150 && mainVm.HasNotification; i++)
        {
            await Task.Delay(20);
            Dispatcher.UIThread.RunJobs();
        }
        Assert.False(mainVm.HasNotification);
        mainVm.NotificationAutoDismissDelay = TimeSpan.FromSeconds(4);

        window.Show();
        Dispatcher.UIThread.RunJobs();

        // 1. Verify all 12 navigation sections exist and render real ViewModels (including FileManagerViewModel!)
        Assert.Equal(12, mainVm.NavigationItems.Count);
        foreach (var section in Enum.GetValues<NavigationSectionId>())
        {
            mainVm.NavigateTo(section);
            Dispatcher.UIThread.RunJobs();
            Assert.NotNull(mainVm.CurrentPage);
            if (section == NavigationSectionId.FileManager)
            {
                Assert.IsType<FileManagerViewModel>(mainVm.CurrentPage);
            }
            else if (section == NavigationSectionId.AppManager)
            {
                Assert.IsType<AppManagerViewModel>(mainVm.CurrentPage);
            }
            else if (section == NavigationSectionId.BackupRestore)
            {
                Assert.IsType<BackupRestoreViewModel>(mainVm.CurrentPage);
            }
            else if (section == NavigationSectionId.RepairCenter)
            {
                Assert.IsType<RepairCenterViewModel>(mainVm.CurrentPage);
            }
            else if (section == NavigationSectionId.FirmwareCenter)
            {
                Assert.IsType<FirmwareCenterViewModel>(mainVm.CurrentPage);
            }
            else if (section == NavigationSectionId.RecoveryCenter)
            {
                Assert.IsType<RecoveryCenterViewModel>(mainVm.CurrentPage);
            }
            else if (section == NavigationSectionId.UnlockCenter)
            {
                Assert.IsType<UnlockCenterViewModel>(mainVm.CurrentPage);
            }
            else if (section == NavigationSectionId.Settings)
            {
                var settingsVm = Assert.IsType<SettingsViewModel>(mainVm.CurrentPage);
                Assert.Equal($"DroidForge {mainVm.AppVersion}", settingsVm.ProductVersion);
            }
        }

        // Return to Dashboard and verify multi-device state (ADB + Fastboot)
        mainVm.NavigateTo(NavigationSectionId.Dashboard);
        Dispatcher.UIThread.RunJobs();

        var dashboardVm = Assert.IsType<DashboardViewModel>(mainVm.CurrentPage);
        Assert.Equal(3, dashboardVm.ConnectedCount);
        Assert.Equal(3, dashboardVm.DeviceCards.Count);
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

        // Select Fastboot device and verify Fastboot variable inspector & reboot button gating
        dashboardVm.DeviceCards[2].SelectCommand.Execute(null);
        mainVm.NavigateTo(NavigationSectionId.DeviceManager);
        Dispatcher.UIThread.RunJobs();

        var deviceMgrVm = Assert.IsType<DeviceManagerViewModel>(mainVm.CurrentPage);
        Assert.True(deviceMgrVm.IsSelectedFastboot);
        Assert.True(deviceMgrVm.CanReboot);
        Assert.False(deviceMgrVm.CanRebootRecoveryOrSideload);
        Assert.Contains("fastboot getvar", deviceMgrVm.PropertyInspectorTitle, StringComparison.OrdinalIgnoreCase);

        // Verify Wireless Pairing in Connection Center immediately wipes ephemeral pairing code from UI
        mainVm.NavigateTo(NavigationSectionId.ConnectionCenter);
        Dispatcher.UIThread.RunJobs();
        var connVm = Assert.IsType<ConnectionCenterViewModel>(mainVm.CurrentPage);
        await connVm.DiscoverWirelessCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        Assert.True(connVm.HasMdnsServices);
        connVm.DiscoveredServices[0].UseEndpointCommand.Execute(null);
        Assert.Equal("192.168.1.99:38888", connVm.PairingEndpointInput);
        connVm.PairingCodeInput = "654321";
        await connVm.PairWirelessCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(string.Empty, connVm.PairingCodeInput);

        // Reselect online ADB device and verify DeviceManager property filter in Advanced Mode
        mainVm.NavigateTo(NavigationSectionId.Dashboard);
        Dispatcher.UIThread.RunJobs();
        dashboardVm.DeviceCards[0].SelectCommand.Execute(null);
        mainVm.NavigateTo(NavigationSectionId.DeviceManager);
        Dispatcher.UIThread.RunJobs();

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

        // 4. Verify 5-second background device rescans with unchanged devices do NOT flicker
        //    the Scan Devices button (IsRefreshing) or recreate Dashboard DeviceCards!
        mainVm.NavigateTo(NavigationSectionId.Dashboard);
        Dispatcher.UIThread.RunJobs();
        var cardsBeforeRescan = dashboardVm.DeviceCards.ToArray();
        Assert.False(mainVm.IsRefreshing);
        Assert.False(dashboardVm.IsScanning);

        await sp.GetRequiredService<IDeviceRegistry>().RefreshAsync();
        Dispatcher.UIThread.RunJobs();

        Assert.False(mainVm.IsRefreshing);
        Assert.False(dashboardVm.IsScanning);
        Assert.Equal(cardsBeforeRescan.Length, dashboardVm.DeviceCards.Count);
        for (var i = 0; i < cardsBeforeRescan.Length; i++)
        {
            Assert.Same(cardsBeforeRescan[i], dashboardVm.DeviceCards[i]);
        }

        // 5. Verify File Manager Enlarge Mode toggles MainWindow Focus Mode cleanly
        //    and multi-selecting many files does NOT auto-scroll ListBoxes to the bottom
        mainVm.NavigateTo(NavigationSectionId.FileManager);
        Dispatcher.UIThread.RunJobs();
        var fmVm = Assert.IsType<FileManagerViewModel>(mainVm.CurrentPage);
        var fmView = new FileManagerView { DataContext = fmVm };
        var listBoxes = new[] { fmView.FindControl<Avalonia.Controls.ListBox>("EntriesListBox"), fmView.FindControl<Avalonia.Controls.ListBox>("GridEntriesListBox") };
        foreach (var lb in listBoxes)
        {
            Assert.NotNull(lb);
            Assert.False(lb!.AutoScrollToSelectedItem);
        }

        Assert.False(mainVm.IsFocusMode);
        fmVm.ToggleEnlargeCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.True(mainVm.IsFocusMode);
        Assert.True(fmVm.IsEnlarged);
        mainVm.NavigateTo(NavigationSectionId.Dashboard);
        Dispatcher.UIThread.RunJobs();
        Assert.False(mainVm.IsFocusMode);
        Assert.False(fmVm.IsEnlarged);

        window.Close();
    }

    [AvaloniaFact]
    public async Task MainWindow_SupportsThemeSwitching_AndCancelsModalConfirmationOnEscape()
    {
        var runner = new UiTestProcessRunner();
        using var sp = BuildDesktopProvider(runner);

        await sp.GetRequiredService<DatabaseMigrator>().MigrateAsync();
        await sp.GetRequiredService<IOperationEngine>().InitializeAsync();
        await sp.GetRequiredService<IToolRegistry>().DetectAsync();
        await sp.GetRequiredService<IDeviceRegistry>().RefreshAsync();

        var mainVm = sp.GetRequiredService<MainWindowViewModel>();
        var window = new MainWindow { DataContext = mainVm };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        // 1. Verify Theme switching in SettingsViewModel updates workspace and App.RequestedThemeVariant.
        mainVm.NavigateTo(NavigationSectionId.Settings);
        Dispatcher.UIThread.RunJobs();
        var settingsVm = Assert.IsType<SettingsViewModel>(mainVm.CurrentPage);
        var workspace = sp.GetRequiredService<IWorkspaceContext>();

        settingsVm.ThemeMode = AppThemeMode.Light;
        await settingsVm.SaveSettingsCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(AppThemeMode.Light, workspace.ThemeMode);

        var app = Assert.IsType<App>(Avalonia.Application.Current);
        app.ApplyThemeVariant(AppThemeMode.Light);
        Assert.Equal(Avalonia.Styling.ThemeVariant.Light, app.RequestedThemeVariant);
        app.ApplyThemeVariant(AppThemeMode.System);
        Assert.Equal(Avalonia.Styling.ThemeVariant.Default, app.RequestedThemeVariant);
        app.ApplyThemeVariant(AppThemeMode.Dark);
        Assert.Equal(Avalonia.Styling.ThemeVariant.Dark, app.RequestedThemeVariant);

        // 2. Verify ModalConfirmation traps tab navigation and dismisses cleanly on Escape.
        mainVm.NavigateTo(NavigationSectionId.DeviceManager);
        Dispatcher.UIThread.RunJobs();
        var deviceMgrVm = Assert.IsType<DeviceManagerViewModel>(mainVm.CurrentPage);

        var confirmationCard = window.FindControl<Avalonia.Controls.Border>("ConfirmationCard");
        var cancelBtn = window.FindControl<Avalonia.Controls.Button>("ConfirmationCancelButton");
        Assert.NotNull(confirmationCard);
        Assert.NotNull(cancelBtn);
        Assert.Equal(
            Avalonia.Input.KeyboardNavigationMode.Cycle,
            Avalonia.Input.KeyboardNavigation.GetTabNavigation(confirmationCard!));
        Assert.False(string.IsNullOrWhiteSpace(Avalonia.Automation.AutomationProperties.GetName(cancelBtn!)));

        var rebootTask = deviceMgrVm.RebootSystemCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        Assert.True(mainVm.HasActiveConfirmation);
        window.KeyPressQwerty(Avalonia.Input.PhysicalKey.Escape, Avalonia.Input.RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();

        await rebootTask;
        Dispatcher.UIThread.RunJobs();

        Assert.False(mainVm.HasActiveConfirmation);
        Assert.Empty(runner.RebootedSerials);

        // 3. Verify newly added v2.0 UI controls across Connection Center, Device Manager, App Manager, and Settings render without binding errors.
        mainVm.IsAdvancedMode = true;
        Dispatcher.UIThread.RunJobs();

        mainVm.NavigateTo(NavigationSectionId.ConnectionCenter);
        Dispatcher.UIThread.RunJobs();
        Assert.Contains(window.GetVisualDescendants().OfType<Button>(),
            b => string.Equals(b.Content?.ToString(), "Inspect Companion", StringComparison.Ordinal));
        Assert.Contains(window.GetVisualDescendants().OfType<Button>(),
            b => string.Equals(b.Content?.ToString(), "Enable TCP/IP Mode...", StringComparison.Ordinal));

        mainVm.NavigateTo(NavigationSectionId.DeviceManager);
        Dispatcher.UIThread.RunJobs();
        Assert.Contains(window.GetVisualDescendants().OfType<CheckBox>(),
            c => string.Equals(c.Content?.ToString(), "Mute Audio (--no-audio)", StringComparison.Ordinal));
        Assert.Contains(window.GetVisualDescendants().OfType<CheckBox>(),
            c => string.Equals(c.Content?.ToString(), "Virtual Display (--new-display)", StringComparison.Ordinal));
        Assert.Contains(window.GetVisualDescendants().OfType<Button>(),
            b => string.Equals(b.Content?.ToString(), "Save Preset", StringComparison.Ordinal));

        mainVm.NavigateTo(NavigationSectionId.AppManager);
        Dispatcher.UIThread.RunJobs();
        Assert.Contains(window.GetVisualDescendants().OfType<CheckBox>(),
            c => string.Equals(c.Content?.ToString(), "Bypass low targetSdk block (Android 14+)", StringComparison.Ordinal));

        mainVm.NavigateTo(NavigationSectionId.Settings);
        Dispatcher.UIThread.RunJobs();
        Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(),
            t => string.Equals(t.Text, "Android Platform Tools", StringComparison.Ordinal));

        // 4. BusyOverlay Cancel callback fires when clicked/invoked & Light ThemeDictionary exposes Color tokens
        var cancelledBusy = false;
        using (workspace.BeginBusyOperation("Long Operation", "Testing cancel", 42.0, () => cancelledBusy = true))
        {
            Dispatcher.UIThread.RunJobs();
            Assert.True(mainVm.HasActiveBusyOperation);
            Assert.True(mainVm.CanCancelBusyOperation);
            mainVm.CancelBusyOperationCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
        }
        Assert.True(cancelledBusy);
        Assert.False(mainVm.HasActiveBusyOperation);

        Assert.True(app.Resources.TryGetResource("MainBgColor", Avalonia.Styling.ThemeVariant.Light, out var lightBgColor));
        Assert.IsType<Avalonia.Media.Color>(lightBgColor);

        // 5. Workstation Preset export/import round-trip in SettingsViewModel (gated by confirmation)
        settingsVm.PresetNameInput = "UI Headless Preset";
        settingsVm.PresetIncludeStayAwake = true;
        settingsVm.PresetStayAwakeValue = true;
        var presetFile = Path.Combine(Path.GetTempPath(), "df-ui-preset-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var exportRes = await settingsVm.ExportWorkstationPresetToFileAsync(presetFile);
            Assert.True(exportRes.IsSuccess);
            Assert.True(File.Exists(presetFile));

            settingsVm.CommandTimeoutSeconds = 99;
            await settingsVm.SaveSettingsCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();

            var importTask = settingsVm.ImportWorkstationPresetFromFileAsync(presetFile, applyOnboardingToSelectedDevice: false);
            for (var i = 0; i < 60 && !mainVm.HasActiveConfirmation && !importTask.IsCompleted; i++)
            {
                await Task.Delay(15);
                Dispatcher.UIThread.RunJobs();
            }
            Assert.True(mainVm.HasActiveConfirmation);
            mainVm.ActiveConfirmation!.ConfirmCommand.Execute(null);
            var importRes = await importTask;
            Dispatcher.UIThread.RunJobs();
            Assert.True(importRes.IsSuccess);
            Assert.True(importRes.Value.SettingsUpdated);
        }
        finally
        {
            try { if (File.Exists(presetFile)) File.Delete(presetFile); } catch { }
        }

        window.Close();
    }

    private ServiceProvider BuildDesktopProvider(UiTestProcessRunner runner)
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        services.AddDroidForgeApplication();
        services.AddDroidForgeInfrastructure(new UiTestPlatformService(_tempDir, _fakeBinDir));
        services.AddSingleton<IProcessRunner>(runner);
        services.AddDroidForgeDesktop();
        return services.BuildServiceProvider();
    }

    private sealed class UiTestProcessRunner : IProcessRunner
    {
        public List<string> RebootedSerials { get; } = [];

        public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
        {
            var exe = Path.GetFileNameWithoutExtension(request.FileName).ToLowerInvariant();
            var args = string.Join(' ', request.Arguments);

            if (exe == "fastboot")
            {
                return Task.FromResult(args switch
                {
                    "--version" => new ProcessResult { ExitCode = 0, StandardOutput = "fastboot version 37.0.0\n" },
                    "devices -l" => new ProcessResult { ExitCode = 0, StandardOutput = "FBDEV001\tfastboot usb:1-3\n" },
                    "-s FBDEV001 getvar all" => new ProcessResult
                    {
                        ExitCode = 0,
                        StandardError = "(bootloader) product: tokay\n(bootloader) unlocked: no\nFinished. Total time: 0.01s\n",
                    },
                    _ => new ProcessResult { ExitCode = 1 },
                });
            }

            if (args == "version")
            {
                return Task.FromResult(new ProcessResult
                {
                    ExitCode = 0,
                    StandardOutput = "Android Debug Bridge version 1.0.41\nVersion 35.0.2\n",
                });
            }

            if (args == "mdns check")
            {
                return Task.FromResult(new ProcessResult
                {
                    ExitCode = 0,
                    StandardOutput = "mdns daemon version [adb discovery 0.0.0]\n",
                });
            }

            if (args == "mdns services")
            {
                return Task.FromResult(new ProcessResult
                {
                    ExitCode = 0,
                    StandardOutput = "List of discovered mdns services\nadb-TOKAY\t_adb-tls-pairing._tcp.\t192.168.1.99:38888\n",
                });
            }

            if (args == "pair 192.168.1.99:38888" && string.Equals(request.StandardInputText?.Trim(), "654321", StringComparison.Ordinal))
            {
                return Task.FromResult(new ProcessResult
                {
                    ExitCode = 0,
                    StandardOutput = "Enter pairing code: Successfully paired to 192.168.1.99:38888\n",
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
        public string DatabasePath => Path.Combine(dataDir, "droidforge.db");
        public string SettingsPath => Path.Combine(dataDir, "settings.json");

        public string GetExecutableFileName(string baseName) =>
            System.OperatingSystem.IsWindows() ? baseName + ".exe" : baseName;

        public IReadOnlyList<ToolSearchLocation> GetToolSearchLocations(ToolKind kind) =>
            [new ToolSearchLocation(binDir, ToolSource.SystemPath)];

        public IReadOnlyList<string> GetConnectionTroubleshootingHints() => ["Check cable"];
        public IReadOnlyList<string> GetKnownLimitations() => ["Polling mode"];
    }
}
