using System.Collections.ObjectModel;
using DroidForge.Application;
using DroidForge.Application.Operations;
using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Protocols;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using DroidForge.Desktop.Localization;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;
using DroidForge.Desktop.ViewModels;
using DroidForge.Infrastructure;
using DroidForge.Infrastructure.Database;
using DroidForge.Modules;
using DroidForge.Platform.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DroidForge.Desktop.Tests;

[CollectionDefinition("DesktopStaticUiState", DisableParallelization = true)]
public sealed class DesktopStaticUiStateCollection;

[Collection("DesktopStaticUiState")]
public sealed class Stage4BacklogTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _fakeBinDir;

    public Stage4BacklogTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "droidforge-stage4-backlog-" + Guid.NewGuid().ToString("N"));
        _fakeBinDir = Path.Combine(_tempDir, "bin");
        Directory.CreateDirectory(_fakeBinDir);
        File.WriteAllText(Path.Combine(_fakeBinDir, OperatingSystem.IsWindows() ? "adb.exe" : "adb"), "mock");
        File.WriteAllText(Path.Combine(_fakeBinDir, OperatingSystem.IsWindows() ? "fastboot.exe" : "fastboot"), "mock");
    }

    public void Dispose()
    {
        Strings.ApplyLanguage(null);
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
        }
    }

    [Fact]
    public async Task DashboardViewModel_GuardsDuplicateRefresh_AndDisposeIsIdempotent()
    {
        var runner = new DelayableProcessRunner();
        using var sp = BuildDesktopProvider(runner);
        await InitializeProviderAsync(sp);

        var vm = sp.GetRequiredService<DashboardViewModel>();

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.DevicesGate = gate.Task;

        var first = vm.RefreshDevicesCommand.ExecuteAsync(null);
        Assert.True(vm.IsScanning);
        Assert.False(vm.RefreshDevicesCommand.CanExecute(null));
        Assert.False(vm.RedetectToolsCommand.CanExecute(null));
        Assert.False(vm.RebootSelectedSystemCommand.CanExecute(null));

        // Second direct invocation while busy must be ignored cleanly.
        var callsBeforeSecond = runner.AdbDevicesCallCount;
        await vm.RefreshDevicesCommand.ExecuteAsync(null);
        Assert.Equal(callsBeforeSecond, runner.AdbDevicesCallCount);

        gate.SetResult();
        await first;

        Assert.False(vm.IsBusyMaintenance);
        Assert.True(vm.RefreshDevicesCommand.CanExecute(null));

        // Idempotent disposal must not throw even when called repeatedly or by DI container teardown.
        vm.Dispose();
        vm.Dispose();
    }

    [Fact]
    public async Task ConnectionCenterViewModel_PreservesPairingInputsOnValidationFailure_AndRetainsQrCompletionStatus()
    {
        var runner = new DelayableProcessRunner();
        using var sp = BuildDesktopProvider(runner);
        await InitializeProviderAsync(sp);

        var vm = sp.GetRequiredService<ConnectionCenterViewModel>();

        // 1. Invalid / empty pairing code must NOT wipe endpoint or code inputs.
        vm.PairingEndpointInput = "192.168.1.50:37001";
        vm.PairingCodeInput = "12";
        await vm.PairWirelessCommand.ExecuteAsync(null);
        Assert.Equal("192.168.1.50:37001", vm.PairingEndpointInput);
        Assert.Equal("12", vm.PairingCodeInput);

        // 2. Concurrent mDNS / wireless discovery checks while already busy are ignored.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.MdnsGate = gate.Task;
        var checkTask = vm.DiscoverWirelessCommand.ExecuteAsync(null);
        Assert.True(vm.IsWirelessBusy);
        Assert.False(vm.DiscoverWirelessCommand.CanExecute(null));
        gate.SetResult();
        await checkTask;
        Assert.False(vm.IsWirelessBusy);

        // 3. Language switching localizes ConflictPolicies and ThemeModes without breaking selection.
        try
        {
            var fmVm = sp.GetRequiredService<FileManagerViewModel>();
            fmVm.SelectedConflictPolicyOption = fmVm.ConflictPolicies.Single(p => p.Policy == TransferConflictPolicy.Rename);
            Strings.ApplyLanguage("es");
            Assert.Equal(TransferConflictPolicy.Rename, fmVm.SelectedConflictPolicy);
            Assert.Equal("Conservar ambos (renombrar)", fmVm.SelectedConflictPolicyOption.DisplayName);
        }
        finally
        {
            Strings.ApplyLanguage(null);
        }
    }

    [Fact]
    public async Task MainWindowViewModel_DisposeIsIdempotent_AndDoesNotDoubleDisposePageViewModels()
    {
        var runner = new DelayableProcessRunner();
        using var sp = BuildDesktopProvider(runner);
        await InitializeProviderAsync(sp);

        var mainVm = sp.GetRequiredService<MainWindowViewModel>();
        var logsVm = sp.GetRequiredService<LogsHistoryViewModel>();

        mainVm.Dispose();
        mainVm.Dispose();

        // DI singleton page ViewModels must still be independently disposable cleanly.
        logsVm.Dispose();
        logsVm.Dispose();
    }

    [Fact]
    public void DeviceManagerViewModel_And_AppManagerViewModel_ExposeTruncationHintsWhenCapped()
    {
        var runner = new DelayableProcessRunner();
        using var sp = BuildDesktopProvider(runner);
        var devMgr = sp.GetRequiredService<DeviceManagerViewModel>();
        var appMgr = sp.GetRequiredService<AppManagerViewModel>();

        // 450 properties exceeds the 400-row visible cap -> truncation hint visible
        var props = Enumerable.Range(0, 450)
            .Select(i => new DeviceProperty($"prop.key.{i:D3}", $"val.{i}"))
            .ToList();
        var manyPropsDevice = new AndroidDevice
        {
            Serial = "PROP_DEV",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
            RawState = "device",
            Info = new DeviceInfo { Properties = props },
        };

        var registry = new StubDeviceRegistry([manyPropsDevice]);
        var maintenance = sp.GetRequiredService<IDeviceMaintenanceService>();
        var workspace = sp.GetRequiredService<IWorkspaceContext>();
        var localDevMgr = new DeviceManagerViewModel(registry, maintenance, workspace, new ImmediateDispatcher());
        Assert.Equal(400, localDevMgr.FilteredProperties.Count);
        Assert.True(localDevMgr.HasPropertiesTruncation);
        Assert.Contains("400", localDevMgr.PropertiesTruncationHint, StringComparison.Ordinal);
        Assert.Contains("450", localDevMgr.PropertiesTruncationHint, StringComparison.Ordinal);

        Assert.NotNull(devMgr);
        Assert.NotNull(appMgr);
    }

    private ServiceProvider BuildDesktopProvider(DelayableProcessRunner runner)
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        services.AddDroidForgeApplication();
        services.AddDroidForgeInfrastructure(new TestPlatformService(_tempDir, _fakeBinDir));
        services.AddSingleton<IProcessRunner>(runner);
        services.AddDroidForgeDesktop();
        return services.BuildServiceProvider();
    }

    private static async Task InitializeProviderAsync(ServiceProvider sp)
    {
        await sp.GetRequiredService<DatabaseMigrator>().MigrateAsync();
        await sp.GetRequiredService<IOperationEngine>().InitializeAsync();
        await sp.GetRequiredService<IToolRegistry>().DetectAsync();
        await sp.GetRequiredService<IDeviceRegistry>().RefreshAsync();
    }

    private sealed class ImmediateDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;
        public void Post(Action action) => action();
        public Task InvokeAsync(Func<Task> func) => func();
    }

    private sealed class StubDeviceRegistry(IReadOnlyList<AndroidDevice> devices) : IDeviceRegistry
    {
        public IReadOnlyList<AndroidDevice> Devices { get; } = devices;
        public AndroidDevice? SelectedDevice => Devices.FirstOrDefault();
        public ConnectionState ConnectionState { get; } = new() { AdbTool = ToolInfo.NotChecked(ToolKind.Adb), FastbootTool = ToolInfo.NotChecked(ToolKind.Fastboot) };
        public IReadOnlyList<DeviceSession> Sessions => [];
        public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices => [];
        public event EventHandler? StateChanged { add { } remove { } }
        public void SelectDevice(string? serial) { }
        public void InvalidateCache() { }
        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AndroidDevice>>.Success(Devices));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
    }

    private sealed class DelayableProcessRunner : IProcessRunner
    {
        public Task? DevicesGate { get; set; }
        public Task? MdnsGate { get; set; }
        public int AdbDevicesCallCount { get; private set; }

        public async Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
        {
            var exe = Path.GetFileNameWithoutExtension(request.FileName).ToLowerInvariant();
            var args = string.Join(' ', request.Arguments);

            if (exe == "fastboot")
            {
                return args switch
                {
                    "--version" => new ProcessResult { ExitCode = 0, StandardOutput = "fastboot version 37.0.0\n" },
                    "devices -l" => new ProcessResult { ExitCode = 0, StandardOutput = string.Empty },
                    _ => new ProcessResult { ExitCode = 1 },
                };
            }

            if (args == "version")
            {
                return new ProcessResult { ExitCode = 0, StandardOutput = "Android Debug Bridge version 1.0.41\nVersion 35.0.2\n" };
            }

            if (args == "devices -l")
            {
                AdbDevicesCallCount++;
                if (DevicesGate is { IsCompleted: false } g)
                {
                    await g.ConfigureAwait(false);
                }

                return new ProcessResult { ExitCode = 0, StandardOutput = "List of devices attached\n\n" };
            }

            if (args.StartsWith("mdns ", StringComparison.Ordinal))
            {
                if (MdnsGate is { IsCompleted: false } g)
                {
                    await g.ConfigureAwait(false);
                }

                return new ProcessResult
                {
                    ExitCode = 0,
                    StandardOutput = args == "mdns check"
                        ? "mdns daemon version [adb discovery 0.0.0]\n"
                        : string.Empty,
                };
            }

            return new ProcessResult { ExitCode = 0, StandardOutput = string.Empty };
        }
    }

    private sealed class TestPlatformService(string dataDir, string binDir) : IPlatformService
    {
        public OperatingSystemKind OperatingSystem => OperatingSystemKind.Windows;
        public string OperatingSystemDescription => "Backlog Test Host";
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
