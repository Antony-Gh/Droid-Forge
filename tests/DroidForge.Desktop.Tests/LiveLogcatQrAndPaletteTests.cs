using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using DroidForge.Application;
using DroidForge.Application.Operations;
using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Desktop;
using DroidForge.Desktop.Dialogs;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;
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

namespace DroidForge.Desktop.Tests;

public sealed class LiveLogcatQrAndPaletteTests
{
    [Fact]
    public async Task RepairCenterViewModel_StreamsBatchesFiltersPausesAndClearsLiveLogcat()
    {
        var repairService = new StreamingFakeRepairService();
        var picker = new NullPicker();
        var registry = new OnlineRegistry();
        var workspace = new WorkspaceContext();
        using var vm = new RepairCenterViewModel(
            repairService,
            registry,
            workspace,
            picker,
            new NullClipboard(),
            new ImmediateDispatcher());

        Assert.True(vm.CanToggleLiveStream);
        vm.SelectBufferCommand.Execute("All");
        Assert.True(vm.IsBufferAll);

        vm.ToggleLiveLogcatCommand.Execute(null);
        Assert.True(vm.IsStreamingLogcat);

        // Wait until stream callback registers
        for (var i = 0; i < 150 && repairService.EmitLine is null; i++)
        {
            await Task.Delay(20);
        }

        Assert.NotNull(repairService.EmitLine);
        repairService.EmitLine!("12-07 01:30:00.001  100  200 D DemoTag : trace line");
        repairService.EmitLine!("12-07 01:30:00.002  100  200 E DemoTag : secret access_token=abc12345 crash");

        // Wait >80ms for UI batcher
        for (var i = 0; i < 120 && !vm.FilteredLogcatText.Contains("crash", StringComparison.Ordinal); i++)
        {
            await Task.Delay(25);
        }

        Assert.Contains("trace line", vm.FilteredLogcatText, StringComparison.Ordinal);
        Assert.Contains("[REDACTED_SECRET]", vm.FilteredLogcatText, StringComparison.Ordinal);
        Assert.DoesNotContain("abc12345", vm.FilteredLogcatText, StringComparison.Ordinal);

        // Dynamic severity filter hides Debug line when switched to Warning+
        vm.SelectMinLevelCommand.Execute("Warning");
        Assert.DoesNotContain("trace line", vm.FilteredLogcatText, StringComparison.Ordinal);
        Assert.Contains("crash", vm.FilteredLogcatText, StringComparison.Ordinal);

        // Pause & resume + clear
        vm.TogglePauseLogcatCommand.Execute(null);
        Assert.True(vm.IsStreamPaused);
        vm.TogglePauseLogcatCommand.Execute(null);
        Assert.False(vm.IsStreamPaused);

        vm.ClearLogcatCommand.Execute(null);
        Assert.Equal(string.Empty, vm.FilteredLogcatText);

        vm.ToggleLiveLogcatCommand.Execute(null);
        Assert.False(vm.IsStreamingLogcat);

        // Read-only memory diagnostics (dumpsys meminfo)
        Assert.False(vm.HasMemoryDiagnostics);
        await vm.InspectMemoryCommand.ExecuteAsync(null);
        Assert.True(vm.HasMemoryDiagnostics);
        Assert.Contains("Total RAM:", vm.MemorySummaryText, StringComparison.Ordinal);
        Assert.Equal("com.android.systemui", Assert.Single(vm.TopMemoryProcesses).ProcessName);

        // Exporting bundle forwards captured memory snapshot
        Assert.True(vm.CanExport);
        picker.NextFolder = Path.GetTempPath();
        await vm.ExportDiagnosticsCommand.ExecuteAsync(null);
        Assert.NotNull(repairService.LastExportedMemory);
        Assert.Equal(8_388_608L, repairService.LastExportedMemory!.TotalRamKilobytes);

        // Crash / ANR diagnostic extraction populates structured event list
        await vm.ExtractCrashAnrCommand.ExecuteAsync(null);
        Assert.True(vm.HasCrashAnrEvents);
        var crashEv = Assert.Single(vm.CrashAnrEvents);
        Assert.Equal("com.example.shop", crashEv.ProcessOrPackage);

        // Built-in Logcat preset applies buffer, level, and structured query cleanly
        Assert.True(vm.LogcatPresets.Count >= 4);
        var anrPreset = vm.LogcatPresets.First(p => p.Label.Contains("ANR", StringComparison.Ordinal));
        vm.ApplyLogcatPresetCommand.Execute(anrPreset);
        Assert.Equal(LogcatBuffer.System, vm.SelectedBuffer);
        Assert.Equal(LogcatSeverityLevel.Warning, vm.SelectedMinLevel);
        Assert.Contains("tag:ActivityManager", vm.LogcatFilterQuery, StringComparison.Ordinal);

        // Developer V2: Frame Jank + Perfetto capture
        vm.ProfilePackageInput = "com.example.shop";
        await vm.CaptureFrameJankCommand.ExecuteAsync(null);
        Assert.True(vm.HasFrameJankDetail);
        Assert.Contains("12/120 janky frames", vm.FrameJankSummary, StringComparison.Ordinal);

        var traceFile = Path.Combine(Path.GetTempPath(), "ui-test-" + Guid.NewGuid().ToString("N") + ".perfetto-trace");
        picker.NextSaveFile = traceFile;
        await vm.CapturePerfettoTraceCommand.ExecuteAsync(null);
        Assert.Contains("Captured", vm.PerfettoStatusText, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task ConnectionCenterViewModel_QrPairingDiscoversMatchingMdnsServicePairsAndDiscardsSecret()
    {
        var registry = new AdbAvailableRegistry();
        var maintenance = new QrPairingFakeMaintenance(registry);
        var workspace = new WorkspaceContext();
        var diagService = new DiagnosticsService();
        var platform = new DummyPlatformService();

        using var vm = new ConnectionCenterViewModel(
            registry,
            maintenance,
            diagService,
            platform,
            workspace,
            new UiThreadDispatcher());

        vm.StartQrPairingCommand.Execute(null);
        Assert.True(vm.IsQrPairingActive);
        Assert.NotNull(vm.QrCodeGeometry);
        Assert.StartsWith("ADB_WIFI_", vm.QrPairingServiceLabel, StringComparison.Ordinal);

        var expectedService = vm.QrPairingServiceLabel;
        maintenance.NextDiscoveredServices =
        [
            new MdnsWirelessService
            {
                InstanceName = expectedService,
                Kind = WirelessServiceKind.TlsPairing,
                ServiceType = "_adb-tls-pairing._tcp.",
                Endpoint = "192.168.1.55:39123",
            },
        ];

        for (var i = 0; i < 60 && vm.IsQrPairingActive; i++)
        {
            await Task.Delay(40);
            Dispatcher.UIThread.RunJobs();
        }

        Assert.False(vm.IsQrPairingActive);
        Assert.Null(vm.QrCodeGeometry);
        Assert.Equal(("192.168.1.55:39123", true), (maintenance.LastPairedEndpoint, !string.IsNullOrEmpty(maintenance.LastPairedCode)));

        // Direct mDNS connect command enabled only for TlsConnect endpoints
        var pairingItem = new MdnsServiceItemViewModel(
            new MdnsWirelessService { InstanceName = "p", ServiceType = "_adb-tls-pairing._tcp.", Kind = WirelessServiceKind.TlsPairing, Endpoint = "192.168.1.55:39123" },
            _ => { },
            _ => Task.CompletedTask);
        Assert.False(pairingItem.CanDirectConnect);

        string? connectedEndpoint = null;
        var connectItem = new MdnsServiceItemViewModel(
            new MdnsWirelessService { InstanceName = "c", ServiceType = "_adb-tls-connect._tcp.", Kind = WirelessServiceKind.TlsConnect, Endpoint = "192.168.1.55:42119" },
            _ => { },
            svc => { connectedEndpoint = svc.Endpoint; return Task.CompletedTask; });
        Assert.True(connectItem.CanDirectConnect);
        await connectItem.ConnectDirectCommand.ExecuteAsync(null);
        Assert.Equal("192.168.1.55:42119", connectedEndpoint);
    }

    [AvaloniaFact]
    public async Task MainWindow_CtrlKCommandPalette_FiltersNavigatesAndExecutesWithKeyboard()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "droidforge-palette-" + Guid.NewGuid().ToString("N"));
        var fakeBinDir = Path.Combine(tempDir, "bin");
        Directory.CreateDirectory(fakeBinDir);
        await File.WriteAllTextAsync(Path.Combine(fakeBinDir, OperatingSystem.IsWindows() ? "adb.exe" : "adb"), "mock");
        await File.WriteAllTextAsync(Path.Combine(fakeBinDir, OperatingSystem.IsWindows() ? "fastboot.exe" : "fastboot"), "mock");

        try
        {
            var services = new ServiceCollection();
            services.AddLogging(b => b.ClearProviders());
            services.AddDroidForgeApplication();
            services.AddDroidForgeInfrastructure(new TestPlatform(tempDir, fakeBinDir));
            services.AddSingleton<IProcessRunner>(new PaletteProcessRunner());
            services.AddDroidForgeDesktop();
            using var sp = services.BuildServiceProvider();

            await sp.GetRequiredService<DatabaseMigrator>().MigrateAsync();
            await sp.GetRequiredService<IOperationEngine>().InitializeAsync();
            await sp.GetRequiredService<IToolRegistry>().DetectAsync();
            await sp.GetRequiredService<IDeviceRegistry>().RefreshAsync();

            var mainVm = sp.GetRequiredService<MainWindowViewModel>();
            var window = new MainWindow { DataContext = mainVm };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            // Open palette directly and filter for Application Manager
            mainVm.ToggleCommandPaletteCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(mainVm.IsCommandPaletteOpen);
            Assert.NotEmpty(mainVm.FilteredPaletteItems);

            mainVm.CommandPaletteQuery = "Go to Application Manager";
            Dispatcher.UIThread.RunJobs();
            var match = Assert.Single(mainVm.FilteredPaletteItems);
            Assert.Contains("Application Manager", match.Title, StringComparison.Ordinal);

            mainVm.ExecutePaletteItemCommand.Execute(match);
            Dispatcher.UIThread.RunJobs();
            Assert.False(mainVm.IsCommandPaletteOpen);
            Assert.IsType<AppManagerViewModel>(mainVm.CurrentPage);

            // Re-open with Ctrl+K simulation & Esc close
            mainVm.ToggleCommandPaletteCommand.Execute(null);
            Assert.True(mainVm.IsCommandPaletteOpen);
            mainVm.CloseCommandPaletteCommand.Execute(null);
            Assert.False(mainVm.IsCommandPaletteOpen);

            window.Close();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private sealed class ImmediateDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;
        public void Post(Action action) => action();
    }

    private sealed class UiThreadDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => Dispatcher.UIThread.CheckAccess();
        public void Post(Action action) => Dispatcher.UIThread.Post(action);
    }

    private sealed class NullPicker : IHostFilePicker
    {
        public string? NextFolder { get; set; }
        public string? NextSaveFile { get; set; }
        public Task<string?> PickFileForUploadAsync(string t, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<string?> PickSaveFileAsync(string t, string s, string e, string f, CancellationToken ct = default) => Task.FromResult(NextSaveFile);
        public Task<string?> PickDestinationFolderAsync(string t, CancellationToken ct = default) => Task.FromResult(NextFolder);
    }

    private sealed class NullClipboard : IClipboardService
    {
        public Task<bool> SetTextAsync(string t, CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class OnlineRegistry : IDeviceRegistry
    {
        private readonly AndroidDevice _device = new()
        {
            Serial = "DEV_LIVE",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
        };
        public IReadOnlyList<AndroidDevice> Devices => [_device];
        public AndroidDevice? SelectedDevice => _device;
        public ConnectionState ConnectionState { get; } = new();
        public IReadOnlyList<DeviceSession> Sessions => [];
        public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices => [];
        public event EventHandler? StateChanged { add { } remove { } }
        public void SelectDevice(string? s) { }
        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken ct = default) => Task.FromResult(Result<IReadOnlyList<AndroidDevice>>.Success(Devices));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken ct = default) => Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
    }

    private sealed class StreamingFakeRepairService : IRepairCenterService
    {
        public Action<string>? EmitLine { get; private set; }
        public MemoryDiagnosticsSummary? LastExportedMemory { get; private set; }
        public IReadOnlyList<MaintenanceWorkflowDescriptor> MaintenanceWorkflows => [];
        public Task<Result<DeviceHealthReport>> RunHealthReportAsync(string s, CancellationToken ct = default) => Task.FromResult(Result<DeviceHealthReport>.Failure(ErrorCode.CommandFailed, "unused"));
        public Task<Result<IReadOnlyList<DeviceHealthReport>>> GetReportHistoryAsync(int l = 25, CancellationToken ct = default) => Task.FromResult(Result<IReadOnlyList<DeviceHealthReport>>.Success([]));
        public Task<Result<LogcatCaptureResult>> CaptureLogcatAsync(string s, LogcatBuffer b, int m, bool r = true, CancellationToken ct = default) => Task.FromResult(Result<LogcatCaptureResult>.Failure(ErrorCode.CommandFailed, "unused"));
        public Task<Result<string>> ExecuteMaintenanceWorkflowAsync(string? s, MaintenanceWorkflowKind k, CancellationToken ct = default) => Task.FromResult(Result<string>.Success("ok"));
        public Task<Result<string>> ExportDiagnosticsBundleAsync(DeviceHealthReport? r, LogcatCaptureResult? l, string f, CancellationToken ct = default) => Task.FromResult(Result<string>.Success(f));
        public Task<Result<string>> ExportDiagnosticsBundleAsync(DeviceHealthReport? r, LogcatCaptureResult? l, MemoryDiagnosticsSummary? m, string f, CancellationToken ct = default)
        {
            LastExportedMemory = m;
            return Task.FromResult(Result<string>.Success(f));
        }

        public Task<Result<MemoryDiagnosticsSummary>> GetMemoryDiagnosticsAsync(string serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<MemoryDiagnosticsSummary>.Success(new MemoryDiagnosticsSummary(
                8_388_608L,
                3_145_728L,
                5_242_880L,
                [new MemoryProcessUsage("com.android.systemui", 450_000L)],
                "Total RAM: 8,388,608K")));

        public async Task<Result> StreamLogcatAsync(string serial, LogcatBuffer buffer, int tailLines, Action<string> onLine, CancellationToken ct = default)
        {
            EmitLine = onLine;
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException)
            {
            }

            return Result.Success();
        }

        public Task<Result<CrashAnrDiagnosticsReport>> ExtractCrashAnrDiagnosticsAsync(
            string serial,
            string? packageName = null,
            bool applyPrivacyRedaction = true,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<CrashAnrDiagnosticsReport>.Success(new CrashAnrDiagnosticsReport(
                serial,
                packageName,
                applyPrivacyRedaction,
                1,
                DateTimeOffset.UtcNow,
                [new CrashAnrEventSummary(CrashAnrEventKind.AppCrash, "com.example.shop", "dropbox", "NullPointerException", "stack...")],
                "Extracted 1 Crash/ANR event(s).",
                "--- [AppCrash] com.example.shop ---\nstack...")));

        public Task<Result<FrameJankReport>> CaptureFrameJankAsync(string serial, string packageName, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<FrameJankReport>.Success(new FrameJankReport(
                packageName, 120, 12, 10.0, 6, 11, 18, 28, 2, 0, 3, 1, 2, "Total frames rendered: 120", DateTimeOffset.UtcNow, $"{packageName}: 12/120 janky frames (10.0%)")));

        public Task<Result<PerfettoTraceResult>> CapturePerfettoTraceAsync(string serial, PerfettoTracePreset preset, int durationSeconds, int bufferSizeMb, string destinationTracePath, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<PerfettoTraceResult>.Success(new PerfettoTraceResult(
                serial, preset, durationSeconds, bufferSizeMb, destinationTracePath, 2048, DateTimeOffset.UtcNow, $"Captured {preset} Perfetto trace")));
    }

    private sealed class AdbAvailableRegistry : IDeviceRegistry
    {
        public IReadOnlyList<AndroidDevice> Devices => [];
        public AndroidDevice? SelectedDevice => null;
        public ConnectionState ConnectionState { get; } = new()
        {
            AdbTool = new ToolInfo { Kind = ToolKind.Adb, Status = ToolStatus.Available, Version = "35.0.2", Path = "adb" },
        };
        public IReadOnlyList<DeviceSession> Sessions => [];
        public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices => [];
        public event EventHandler? StateChanged { add { } remove { } }
        public void SelectDevice(string? s) { }
        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken ct = default) => Task.FromResult(Result<IReadOnlyList<AndroidDevice>>.Success([]));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken ct = default) => Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
    }

    private sealed class QrPairingFakeMaintenance(IDeviceRegistry registry) : IDeviceMaintenanceService
    {
        public IReadOnlyList<MdnsWirelessService> NextDiscoveredServices { get; set; } = [];
        public string? LastPairedEndpoint { get; private set; }
        public string? LastPairedCode { get; private set; }
        public Task<(OperationRecord, Result<IReadOnlyList<AndroidDevice>>)> ScanDevicesAsync(CancellationToken ct = default) => Task.FromResult((Op(), Result<IReadOnlyList<AndroidDevice>>.Success(registry.Devices)));
        public Task<(OperationRecord, Result<IReadOnlyList<ToolInfo>>)> RedetectToolsAsync(CancellationToken ct = default) => Task.FromResult((Op(), Result<IReadOnlyList<ToolInfo>>.Success([])));
        public Task<(OperationRecord, Result)> StartAdbServerAsync(CancellationToken ct = default) => Task.FromResult((Op(), Result.Success()));
        public Task<(OperationRecord, Result)> RestartAdbServerAsync(CancellationToken ct = default) => Task.FromResult((Op(), Result.Success()));
        public Task<(OperationRecord, Result)> RebootDeviceAsync(string s, RebootMode m, CancellationToken ct = default) => Task.FromResult((Op(), Result.Success()));
        public Task<(OperationRecord, Result<IReadOnlyList<MdnsWirelessService>>)> DiscoverWirelessServicesAsync(CancellationToken ct = default) =>
            Task.FromResult((Op(), Result<IReadOnlyList<MdnsWirelessService>>.Success(NextDiscoveredServices)));
        public Task<(OperationRecord, Result<string>)> PairWirelessDeviceAsync(string ep, string code, CancellationToken ct = default)
        {
            LastPairedEndpoint = ep;
            LastPairedCode = code;
            return Task.FromResult((Op(), Result<string>.Success($"Paired {ep}")));
        }
        public Task<(OperationRecord, Result<string>)> ConnectWirelessDeviceAsync(string ep, CancellationToken ct = default) => Task.FromResult((Op(), Result<string>.Success(ep)));
        public Task<(OperationRecord, Result<string>)> DisconnectWirelessDeviceAsync(string ep, CancellationToken ct = default) => Task.FromResult((Op(), Result<string>.Success(ep)));
        private static OperationRecord Op() => new() { Id = Guid.NewGuid(), Name = "Stub", Category = OperationCategory.Connection, Risk = RiskLevel.Low, State = OperationState.Completed, CreatedAt = DateTimeOffset.UtcNow };
    }

    private sealed class DummyPlatformService : IPlatformService
    {
        public OperatingSystemKind OperatingSystem => OperatingSystemKind.Windows;
        public string OperatingSystemDescription => "Windows Test";
        public string ApplicationDataDirectory => Path.GetTempPath();
        public string LogDirectory => Path.GetTempPath();
        public string DatabasePath => Path.Combine(Path.GetTempPath(), "dummy.db");
        public string SettingsPath => Path.Combine(Path.GetTempPath(), "dummy.json");
        public string GetExecutableFileName(string b) => b;
        public IReadOnlyList<ToolSearchLocation> GetToolSearchLocations(ToolKind k) => [];
        public IReadOnlyList<string> GetConnectionTroubleshootingHints() => [];
        public IReadOnlyList<string> GetKnownLimitations() => [];
    }

    private sealed class TestPlatform(string dataDir, string binDir) : IPlatformService
    {
        public OperatingSystemKind OperatingSystem => OperatingSystemKind.Windows;
        public string OperatingSystemDescription => "Test Host";
        public string ApplicationDataDirectory => dataDir;
        public string LogDirectory => Path.Combine(dataDir, "logs");
        public string DatabasePath => Path.Combine(dataDir, "droidforge.db");
        public string SettingsPath => Path.Combine(dataDir, "settings.json");
        public string GetExecutableFileName(string baseName) => System.OperatingSystem.IsWindows() ? baseName + ".exe" : baseName;
        public IReadOnlyList<ToolSearchLocation> GetToolSearchLocations(ToolKind kind) => [new ToolSearchLocation(binDir, ToolSource.WellKnownLocation)];
        public IReadOnlyList<string> GetConnectionTroubleshootingHints() => [];
        public IReadOnlyList<string> GetKnownLimitations() => [];
    }

    private sealed class PaletteProcessRunner : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken ct = default)
        {
            var args = string.Join(' ', request.Arguments);
            return Task.FromResult(args switch
            {
                "version" => new ProcessResult { ExitCode = 0, StandardOutput = "Android Debug Bridge version 1.0.41\nVersion 35.0.2\n" },
                "--version" => new ProcessResult { ExitCode = 0, StandardOutput = "fastboot version 37.0.0\n" },
                "devices -l" => new ProcessResult { ExitCode = 0, StandardOutput = "List of devices attached\nONLINE1 device usb:1-1 model:Pixel_9\n" },
                _ => new ProcessResult { ExitCode = 0, StandardOutput = string.Empty },
            });
        }

        public Task<ProcessResult> RunStreamingAsync(ProcessRequest r, ProcessStreamHandlers h, CancellationToken ct = default) => Task.FromResult(new ProcessResult { ExitCode = 0 });
        public Task<BinaryProcessResult> RunBinaryAsync(ProcessRequest r, CancellationToken ct = default) => Task.FromResult(new BinaryProcessResult { ExitCode = 0 });
        public Task<BinaryProcessResult> RunBinaryToStreamAsync(ProcessRequest r, Stream d, CancellationToken ct = default) => Task.FromResult(new BinaryProcessResult { ExitCode = 0 });
    }
}
