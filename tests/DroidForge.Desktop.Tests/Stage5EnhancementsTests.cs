using DroidForge.Application;
using DroidForge.Application.Operations;
using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;
using DroidForge.Desktop.ViewModels;
using DroidForge.Infrastructure;
using DroidForge.Infrastructure.Logging;
using DroidForge.Platform.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DroidForge.Desktop.Tests;

[Collection("DesktopStaticUiState")]
public sealed class Stage5EnhancementsTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _fakeBinDir;

    public Stage5EnhancementsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "droidforge-stage5-" + Guid.NewGuid().ToString("N"));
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
        }
    }

    [Fact]
    public async Task LogsHistoryViewModel_FiltersBySeverityAndQuery_AndTogglesVerboseDiagnostics()
    {
        var runner = new DummyProcessRunner();
        var levelController = new SerilogLogLevelController();
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        services.AddSingleton<ILogLevelController>(levelController);
        services.AddDroidForgeApplication();
        services.AddDroidForgeInfrastructure(new TestPlatformService(_tempDir, _fakeBinDir));
        services.AddSingleton<IProcessRunner>(runner);
        services.AddDroidForgeDesktop();

        using var sp = services.BuildServiceProvider();
        await sp.GetRequiredService<IOperationEngine>().InitializeAsync();
        var settingsService = sp.GetRequiredService<ISettingsService>();
        await settingsService.InitializeAsync();

        var buffer = sp.GetRequiredService<ILiveLogBuffer>();
        var vm = sp.GetRequiredService<LogsHistoryViewModel>();

        buffer.Append(new LiveLogEntry(DateTimeOffset.UtcNow, LiveLogSeverity.Debug, "DfcpClient", "Frame hex 0x01"));
        buffer.Append(new LiveLogEntry(DateTimeOffset.UtcNow, LiveLogSeverity.Information, "AdbClient", "Connected PIX9USB01"));
        buffer.Append(new LiveLogEntry(DateTimeOffset.UtcNow, LiveLogSeverity.Warning, "MirrorServer", "Audio degraded"));
        buffer.Append(new LiveLogEntry(DateTimeOffset.UtcNow, LiveLogSeverity.Error, "DfcpClient", "EOF during handshake"));

        Assert.Equal(4, vm.LiveLogs.Count);
        Assert.Equal("4 / 4", vm.LiveLogSummary);
        Assert.True(vm.HasFilteredLiveLogs);

        vm.SetLogSeverityFilterCommand.Execute("Error");
        Assert.True(vm.IsFilterError);
        var onlyErr = Assert.Single(vm.LiveLogs);
        Assert.Contains("EOF during handshake", onlyErr, StringComparison.Ordinal);

        vm.SetLogSeverityFilterCommand.Execute("Warning");
        Assert.Equal(2, vm.LiveLogs.Count);

        vm.SetLogSeverityFilterCommand.Execute("Debug");
        Assert.Single(vm.LiveLogs);

        vm.SetLogSeverityFilterCommand.Execute("All");
        vm.LiveLogSearchQuery = "DfcpClient";
        Assert.Equal(2, vm.LiveLogs.Count);
        Assert.Equal("2 / 4", vm.LiveLogSummary);

        vm.LiveLogSearchQuery = "NonExistentToken";
        Assert.Empty(vm.LiveLogs);
        Assert.False(vm.HasFilteredLiveLogs);

        // Live verbose diagnostics toggle updates controller & persists into AppSettings
        vm.IsVerboseDiagnosticsEnabled = true;
        await Task.Delay(50);
        Assert.True(levelController.IsVerboseEnabled);
        Assert.True(settingsService.Current.VerboseDiagnosticsLogging);
    }

    private sealed class DummyProcessRunner : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ProcessResult { ExitCode = 0, StandardOutput = string.Empty });
    }

    private sealed class TestPlatformService(string dataDir, string binDir) : IPlatformService
    {
        public OperatingSystemKind OperatingSystem => OperatingSystemKind.Windows;
        public string OperatingSystemDescription => "Stage5 Test Host";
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
