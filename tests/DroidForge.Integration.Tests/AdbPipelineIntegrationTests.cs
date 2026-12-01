using DroidForge.Application;
using DroidForge.Application.Operations;
using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Infrastructure;
using DroidForge.Infrastructure.Database;
using DroidForge.Platform.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DroidForge.Integration.Tests;

public sealed class AdbPipelineIntegrationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _fakeBinDir;
    private readonly string _fakeAdbPath;

    public AdbPipelineIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "droidforge-int-tests-" + Guid.NewGuid().ToString("N"));
        _fakeBinDir = Path.Combine(_tempDir, "bin");
        Directory.CreateDirectory(_fakeBinDir);

        _fakeAdbPath = Path.Combine(_fakeBinDir, OperatingSystem.IsWindows() ? "adb.exe" : "adb");
        File.WriteAllText(_fakeAdbPath, "mock-adb-placeholder");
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
            // Ignore transient cleanup locks.
        }
    }

    [Fact]
    public async Task MissingAndInvalidAdb_AreReportedHonestlyWithoutFabricatedDevices()
    {
        var runner = new ProgrammableProcessRunner();
        using var spMissing = BuildTestProvider(runner, includeFakeBinDir: false, confirmResult: true);

        var toolRegistry = spMissing.GetRequiredService<IToolRegistry>();
        await toolRegistry.DetectAsync();
        Assert.Equal(ToolStatus.NotFound, toolRegistry.Get(ToolKind.Adb).Status);

        var deviceRegistry = spMissing.GetRequiredService<IDeviceRegistry>();
        var scanMissing = await deviceRegistry.RefreshAsync();
        Assert.False(scanMissing.IsSuccess);
        Assert.Equal(ErrorCode.ToolNotFound, scanMissing.Error.Code);
        Assert.Empty(deviceRegistry.Devices);

        // Invalid ADB binary (exits 0 with bogus banner)
        runner.Handler = _ => new ProcessResult { ExitCode = 0, StandardOutput = "Bogus Tool v0.0" };
        using var spInvalid = BuildTestProvider(runner, includeFakeBinDir: true, confirmResult: true);
        await spInvalid.GetRequiredService<IToolRegistry>().DetectAsync();
        Assert.Equal(ToolStatus.Invalid, spInvalid.GetRequiredService<IToolRegistry>().Get(ToolKind.Adb).Status);
    }

    [Fact]
    public async Task ZeroSingleMultipleDevices_ExplicitSerialTargeting_AndDisconnectionLifecycle()
    {
        var runner = new ProgrammableProcessRunner();
        var deviceListOutput = "List of devices attached\n\n";

        runner.Handler = req =>
        {
            var args = string.Join(' ', req.Arguments);
            if (args == "version")
            {
                return new ProcessResult
                {
                    ExitCode = 0,
                    StandardOutput = "Android Debug Bridge version 1.0.41\nVersion 35.0.2-12147458\n",
                };
            }

            if (args == "mdns check")
            {
                return new ProcessResult
                {
                    ExitCode = 0,
                    StandardOutput = "mdns daemon version [adb discovery 0.0.0]\n",
                };
            }

            if (args == "devices -l")
            {
                return new ProcessResult { ExitCode = 0, StandardOutput = deviceListOutput };
            }

            // Every device-specific call MUST begin with "-s <serial>"
            Assert.True(req.Arguments.Count >= 3 && req.Arguments[0] == "-s", $"Expected explicit -s targeting, got: {args}");
            var serial = req.Arguments[1];
            var subCmd = string.Join(' ', req.Arguments.Skip(2));

            if (serial == "PIXEL8PRO01")
            {
                return subCmd switch
                {
                    "shell getprop" => new ProcessResult
                    {
                        ExitCode = 0,
                        StandardOutput = """
                            [ro.product.model]: [Pixel 8 Pro]
                            [ro.product.manufacturer]: [Google]
                            [ro.build.version.release]: [15]
                            [ro.build.version.sdk]: [35]
                            [ro.build.version.security_patch]: [2026-11-05]
                            """,
                    },
                    "shell dumpsys battery" => new ProcessResult
                    {
                        ExitCode = 0,
                        StandardOutput = "  USB powered: true\n  status: 2\n  level: 84\n  scale: 100\n  temperature: 280\n  voltage: 4200\n",
                    },
                    "shell df -k /data" => new ProcessResult
                    {
                        ExitCode = 0,
                        StandardOutput = "Filesystem 1K-blocks Used Available Use% Mounted on\n/dev/block/dm-5 100000000 35000000 65000000 35% /data\n",
                    },
                    "shell settings get global device_name" => new ProcessResult
                    {
                        ExitCode = 0,
                        StandardOutput = "Anthony's Pixel 8 Pro\n",
                    },
                    "shell cat /proc/uptime" => new ProcessResult
                    {
                        ExitCode = 0,
                        StandardOutput = "7200.00 14000.00\n",
                    },
                    "reboot recovery" => new ProcessResult { ExitCode = 0 },
                    _ => new ProcessResult { ExitCode = 1, StandardError = $"Unexpected command {subCmd}" },
                };
            }

            return new ProcessResult { ExitCode = 1, StandardError = "error: device unauthorized." };
        };

        using var sp = BuildTestProvider(runner, includeFakeBinDir: true, confirmResult: true);
        await sp.GetRequiredService<DatabaseMigrator>().MigrateAsync();
        await sp.GetRequiredService<IOperationEngine>().InitializeAsync();
        await sp.GetRequiredService<IToolRegistry>().DetectAsync();

        var registry = sp.GetRequiredService<IDeviceRegistry>();
        var maintenance = sp.GetRequiredService<IDeviceMaintenanceService>();

        // 1. Zero devices
        var emptyScan = await registry.RefreshAsync();
        Assert.True(emptyScan.IsSuccess);
        Assert.Empty(registry.Devices);

        // 2. Multiple devices (Online + Unauthorized + Offline)
        deviceListOutput = """
            List of devices attached
            PIXEL8PRO01          device usb:1-1 product:husky model:Pixel_8_Pro device:husky transport_id:10
            SAMS24ULTRA          unauthorized usb:1-2 model:SM_S928B transport_id:11
            OLDPHONE99           offline transport_id:12
            """;

        var (_, multiOutcome) = await maintenance.ScanDevicesAsync();
        Assert.True(multiOutcome.IsSuccess);
        Assert.Equal(3, registry.Devices.Count);
        Assert.Equal(1, registry.ConnectionState.AuthorizedDevices);
        Assert.Equal(1, registry.ConnectionState.UnauthorizedDevices);
        Assert.Equal(1, registry.ConnectionState.OfflineDevices);

        // Authorized device is automatically selected first
        Assert.Equal("PIXEL8PRO01", registry.SelectedDevice?.Serial);
        Assert.Equal("Anthony's Pixel 8 Pro", registry.SelectedDevice?.DisplayName);
        Assert.Equal(84, registry.SelectedDevice?.Info?.Battery?.Percent);

        // Rebooting unauthorized device fails validation before running adb
        var (_, unauthReboot) = await maintenance.RebootDeviceAsync("SAMS24ULTRA", RebootMode.Recovery);
        Assert.False(unauthReboot.IsSuccess);
        Assert.Equal(ErrorCode.DeviceUnauthorized, unauthReboot.Error.Code);

        // Rebooting authorized device sends explicit "-s PIXEL8PRO01 reboot recovery"
        var (_, validReboot) = await maintenance.RebootDeviceAsync("PIXEL8PRO01", RebootMode.Recovery);
        Assert.True(validReboot.IsSuccess);
        Assert.Contains(runner.RecordedArguments, a => a.SequenceEqual(["-s", "PIXEL8PRO01", "reboot", "recovery"]));

        // 3. Disconnection closes active session
        deviceListOutput = "List of devices attached\n\n";
        await registry.RefreshAsync();
        Assert.Empty(registry.Devices);
        Assert.Null(registry.SelectedDevice);
        Assert.All(registry.Sessions, s => Assert.False(s.IsActive));
    }

    [Fact]
    public async Task TimeoutPermissionAndMalformedOutput_AreHandledSafely()
    {
        var runner = new ProgrammableProcessRunner();
        var mode = "timeout";

        runner.Handler = req =>
        {
            var args = string.Join(' ', req.Arguments);
            if (args == "version")
            {
                return new ProcessResult
                {
                    ExitCode = 0,
                    StandardOutput = "Android Debug Bridge version 1.0.41\nVersion 35.0.2\n",
                };
            }

            if (args == "mdns check")
            {
                return new ProcessResult
                {
                    ExitCode = 0,
                    StandardOutput = "mdns daemon version [adb discovery 0.0.0]\n",
                };
            }

            return mode switch
            {
                "timeout" => new ProcessResult { TimedOut = true },
                "malformed" => new ProcessResult { ExitCode = 0, StandardOutput = "corrupted output without header" },
                "permission" => new ProcessResult { ExitCode = 1, StandardError = "error: insufficient permissions for device" },
                _ => new ProcessResult { ExitCode = 0, StandardOutput = "List of devices attached\n" },
            };
        };

        using var sp = BuildTestProvider(runner, includeFakeBinDir: true, confirmResult: true);
        await sp.GetRequiredService<IToolRegistry>().DetectAsync();
        var registry = sp.GetRequiredService<IDeviceRegistry>();

        var timeoutRes = await registry.RefreshAsync();
        Assert.False(timeoutRes.IsSuccess);
        Assert.Equal(ErrorCode.Timeout, timeoutRes.Error.Code);

        mode = "malformed";
        var malformedRes = await registry.RefreshAsync();
        Assert.False(malformedRes.IsSuccess);
        Assert.Equal(ErrorCode.MalformedOutput, malformedRes.Error.Code);

        mode = "permission";
        var permRes = await registry.RefreshAsync();
        Assert.False(permRes.IsSuccess);
        Assert.Equal(ErrorCode.PermissionDenied, permRes.Error.Code);
    }

    private ServiceProvider BuildTestProvider(ProgrammableProcessRunner runner, bool includeFakeBinDir, bool confirmResult)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddDroidForgeApplication();
        services.AddDroidForgeInfrastructure(new TestPlatformService(_tempDir, includeFakeBinDir ? [_fakeBinDir] : []));
        services.AddSingleton<IProcessRunner>(runner);
        services.AddSingleton<IConfirmationService>(new FixedConfirmationService(confirmResult));
        return services.BuildServiceProvider();
    }

    private sealed class FixedConfirmationService(bool accept) : IConfirmationService
    {
        public Task<bool> ConfirmAsync(ConfirmationRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(accept);
    }

    private sealed class ProgrammableProcessRunner : IProcessRunner
    {
        public List<IReadOnlyList<string>> RecordedArguments { get; } = [];

        public Func<ProcessRequest, ProcessResult> Handler { get; set; } =
            _ => new ProcessResult { ExitCode = 0 };

        public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
        {
            lock (RecordedArguments)
            {
                RecordedArguments.Add(request.Arguments.ToArray());
            }

            return Task.FromResult(Handler(request));
        }
    }

    private sealed class TestPlatformService(string dataDir, IReadOnlyList<string> toolDirs) : IPlatformService
    {
        public OperatingSystemKind OperatingSystem => OperatingSystemKind.Windows;
        public string OperatingSystemDescription => "Test Host";
        public string ApplicationDataDirectory => dataDir;
        public string LogDirectory => Path.Combine(dataDir, "logs");
        public string DatabasePath => Path.Combine(dataDir, "droidforge.db");
        public string SettingsPath => Path.Combine(dataDir, "settings.json");

        public string GetExecutableFileName(string baseName) =>
            System.OperatingSystem.IsWindows() ? baseName + ".exe" : baseName;

        public IReadOnlyList<ToolSearchLocation> GetToolSearchLocations(ToolKind kind) =>
            toolDirs.Select(d => new ToolSearchLocation(d, ToolSource.SystemPath)).ToArray();

        public IReadOnlyList<string> GetConnectionTroubleshootingHints() => ["Hint 1"];
        public IReadOnlyList<string> GetKnownLimitations() => ["Limitation 1"];
    }
}
