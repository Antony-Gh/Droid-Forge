using System.Text.Json;
using DroidForge.Application.Operations;
using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using Xunit;

namespace DroidForge.Cli.Tests;

public sealed class CliCommandDispatcherTests : IDisposable
{
    private readonly string _tempDir;

    public CliCommandDispatcherTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "droidforge-cli-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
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
    public async Task ExecuteAsync_HelpAndUnknownVerbsReturnDeterministicExitCodes()
    {
        var (dispatcher, stdout, stderr) = CreateDispatcher(adbAvailable: true, devices: []);

        Assert.Equal(0, await dispatcher.ExecuteAsync(["--help"]));
        Assert.Contains("droidforge-cli", stdout.ToString());

        Assert.Equal(2, await dispatcher.ExecuteAsync(["nonsense-verb"]));
        Assert.Contains("Unknown command", stderr.ToString());
    }

    [Fact]
    public async Task ExecuteAsync_DevicesAndHealthJsonEmitValidStructuredJson()
    {
        var sample = new AndroidDevice
        {
            Serial = "PIX9CLI",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
            RawState = "device",
            Info = new DeviceInfo { Manufacturer = "Google", Model = "Pixel 9", AndroidVersion = "15", SdkLevel = 35 },
        };

        var (dispatcher, stdout, _) = CreateDispatcher(adbAvailable: true, devices: [sample]);

        Assert.Equal(0, await dispatcher.ExecuteAsync(["devices", "--json"]));
        using var doc = JsonDocument.Parse(stdout.ToString());
        Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
        Assert.Equal("PIX9CLI", doc.RootElement[0].GetProperty("serial").GetString());

        stdout.GetStringBuilder().Clear();
        Assert.Equal(0, await dispatcher.ExecuteAsync(["health", "--json"]));
        using var healthDoc = JsonDocument.Parse(stdout.ToString());
        Assert.True(healthDoc.RootElement.GetProperty("adb").GetProperty("isAvailable").GetBoolean());
        Assert.Equal(1, healthDoc.RootElement.GetProperty("authorizedDevices").GetInt32());
    }

    [Fact]
    public async Task ExecuteAsync_FleetRunRequiresYesAndWritesReportWhenApproved()
    {
        var sample = new AndroidDevice
        {
            Serial = "CLI1",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
            RawState = "device",
        };

        var profilePath = Path.Combine(_tempDir, "profile.json");
        var reportOutPath = Path.Combine(_tempDir, "report.json");
        await File.WriteAllTextAsync(profilePath, DeviceProfileSerializer.Serialize(new DeviceProfile
        {
            SchemaVersion = 1,
            Name = "CLI Profile",
            DisablePackages = ["com.google.android.feedback"],
        }));

        var (dispatcher1, _, stderr1) = CreateDispatcher(adbAvailable: true, devices: [sample]);
        Assert.Equal(2, await dispatcher1.ExecuteAsync(["fleet-run", "--profile", profilePath]));
        Assert.Contains("--yes", stderr1.ToString());

        var (dispatcher2, stdout2, _) = CreateDispatcher(adbAvailable: true, devices: [sample]);
        var code = await dispatcher2.ExecuteAsync(["fleet-run", "--profile", profilePath, "--out", reportOutPath, "--yes"]);
        Assert.Equal(0, code);
        Assert.True(File.Exists(reportOutPath));
        Assert.Contains("CLI Profile", stdout2.ToString());

        var (dispatcher3, _, stderr3) = CreateDispatcher(adbAvailable: true, devices: [sample]);
        var errCode = await dispatcher3.ExecuteAsync(["fleet-run", "--profile", profilePath, "--out", _tempDir, "--yes"]);
        Assert.Equal(4, errCode);
        Assert.Contains("Error writing fleet report", stderr3.ToString());
    }

    [Fact]
    public async Task ExecuteAsync_JsonModeErrorsEmitStructuredJsonToStdoutAndLeaveStderrEmpty()
    {
        // 1. devices --json when refresh fails
        var (devDisp, devOut, devErr) = CreateDispatcher(adbAvailable: false, devices: [], refreshFailure: true);
        Assert.Equal(3, await devDisp.ExecuteAsync(["devices", "--json"]));
        Assert.Equal(string.Empty, devErr.ToString());
        using (var doc = JsonDocument.Parse(devOut.ToString()))
        {
            var err = doc.RootElement.GetProperty("error");
            Assert.Equal("ToolNotFound", err.GetProperty("code").GetString());
            Assert.Equal("devices", err.GetProperty("command").GetString());
            Assert.Equal(3, err.GetProperty("exitCode").GetInt32());
        }

        // 2. info --json missing --serial & missing device
        var (infoDisp1, infoOut1, infoErr1) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(2, await infoDisp1.ExecuteAsync(["info", "--json"]));
        Assert.Equal(string.Empty, infoErr1.ToString());
        using (var doc = JsonDocument.Parse(infoOut1.ToString()))
        {
            var err = doc.RootElement.GetProperty("error");
            Assert.Equal("InvalidUsage", err.GetProperty("code").GetString());
            Assert.Equal("info", err.GetProperty("command").GetString());
            Assert.Equal(2, err.GetProperty("exitCode").GetInt32());
        }

        var (infoDisp2, infoOut2, infoErr2) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(3, await infoDisp2.ExecuteAsync(["info", "--serial", "MISSING1", "--json"]));
        Assert.Equal(string.Empty, infoErr2.ToString());
        using (var doc = JsonDocument.Parse(infoOut2.ToString()))
        {
            var err = doc.RootElement.GetProperty("error");
            Assert.Equal("DeviceNotFound", err.GetProperty("code").GetString());
            Assert.Equal("info", err.GetProperty("command").GetString());
            Assert.Equal(3, err.GetProperty("exitCode").GetInt32());
            Assert.Equal("MISSING1", err.GetProperty("serial").GetString());
        }

        // 3. health --json preserves diagnostic JSON output even when ADB unavailable (exit 3, empty stderr)
        var (healthDisp, healthOut, healthErr) = CreateDispatcher(adbAvailable: false, devices: []);
        Assert.Equal(3, await healthDisp.ExecuteAsync(["health", "--json"]));
        Assert.Equal(string.Empty, healthErr.ToString());
        using (var doc = JsonDocument.Parse(healthOut.ToString()))
        {
            Assert.False(doc.RootElement.GetProperty("adb").GetProperty("isAvailable").GetBoolean());
        }

        // 4. fleet-run --json error paths emit structured JSON with empty stderr
        var (fleetDisp, fleetOut, fleetErr) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(2, await fleetDisp.ExecuteAsync(["fleet-run", "--profile", "p.json", "--json"]));
        Assert.Equal(string.Empty, fleetErr.ToString());
        using (var doc = JsonDocument.Parse(fleetOut.ToString()))
        {
            var err = doc.RootElement.GetProperty("error");
            Assert.Equal("ConfirmationRequired", err.GetProperty("code").GetString());
            Assert.Equal("fleet-run", err.GetProperty("command").GetString());
            Assert.Equal(2, err.GetProperty("exitCode").GetInt32());
        }
    }

    private static (CliCommandDispatcher Dispatcher, StringWriter Stdout, StringWriter Stderr) CreateDispatcher(
        bool adbAvailable,
        IReadOnlyList<AndroidDevice> devices,
        bool refreshFailure = false)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var confirmation = new CliConfirmationService(false);
        var registry = new StubRegistry(adbAvailable, devices, refreshFailure);
        var dispatcher = new CliCommandDispatcher(
            new StubToolRegistry(adbAvailable),
            registry,
            new StubDiagnostics(),
            new StubMaintenance(),
            new StubAppManager(),
            new StubFleet(),
            confirmation,
            stdout,
            stderr);
        return (dispatcher, stdout, stderr);
    }

    private sealed class StubToolRegistry(bool adbAvailable) : IToolRegistry
    {
        public ToolInfo Get(ToolKind kind) => new()
        {
            Kind = kind,
            Status = kind == ToolKind.Adb && adbAvailable ? ToolStatus.Available : ToolStatus.NotFound,
            Path = kind == ToolKind.Adb && adbAvailable ? "/usr/bin/adb" : null,
            Version = adbAvailable ? "35.0.2" : null,
        };
        public event EventHandler? ToolsChanged { add { } remove { } }
        public Task<IReadOnlyList<ToolInfo>> DetectAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ToolInfo>>([Get(ToolKind.Adb)]);
    }

    private sealed class StubRegistry(bool adbAvailable, IReadOnlyList<AndroidDevice> devices, bool refreshFailure = false) : IDeviceRegistry
    {
        public IReadOnlyList<AndroidDevice> Devices => devices;
        public AndroidDevice? SelectedDevice => devices.FirstOrDefault();
        public ConnectionState ConnectionState => new()
        {
            AdbTool = new StubToolRegistry(adbAvailable).Get(ToolKind.Adb),
            TotalConnectedDevices = devices.Count,
            AuthorizedDevices = devices.Count(d => d.Status == DeviceStatus.Online),
        };
        public IReadOnlyList<DeviceSession> Sessions => [];
        public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices => [];
        public event EventHandler? StateChanged { add { } remove { } }
        public void SelectDevice(string? serial) { }
        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(refreshFailure
                ? Result<IReadOnlyList<AndroidDevice>>.Failure(ErrorCode.ToolNotFound, "ADB executable not found.")
                : Result<IReadOnlyList<AndroidDevice>>.Success(devices));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
    }

    private sealed class StubDiagnostics : IDiagnosticsService
    {
        public IReadOnlyList<DeviceDiagnostic> Evaluate(ConnectionState state, IReadOnlyList<AndroidDevice> devices, bool maskSerialNumbers = true) => [];
    }

    private sealed class StubMaintenance : IDeviceMaintenanceService
    {
        public Task<(OperationRecord Record, Result<IReadOnlyList<AndroidDevice>> Outcome)> ScanDevicesAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<IReadOnlyList<ToolInfo>> Outcome)> RedetectToolsAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<(OperationRecord Record, Result Outcome)> StartAdbServerAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<(OperationRecord Record, Result Outcome)> RestartAdbServerAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<(OperationRecord Record, Result Outcome)> RebootDeviceAsync(string serial, RebootMode mode, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<IReadOnlyList<MdnsWirelessService>> Outcome)> DiscoverWirelessServicesAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<string> Outcome)> PairWirelessDeviceAsync(string endpointText, string pairingCodeText, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<string> Outcome)> ConnectWirelessDeviceAsync(string endpointText, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<string> Outcome)> DisconnectWirelessDeviceAsync(string endpointText, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class StubAppManager : IAppManagerService
    {
        public Task<Result<IReadOnlyList<AndroidPackageSummary>>> ListPackagesAsync(string serial, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<Result<AndroidPackageDetails>> GetPackageDetailsAsync(string serial, AndroidPackageName packageName, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<string> Outcome)> InstallApksAsync(string serial, IReadOnlyList<string> localApkPaths, ApkInstallOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<(OperationRecord Record, Result Outcome)> UninstallPackageAsync(string serial, AndroidPackageSummary package, bool keepData = false, bool allowSystemUserUninstall = false, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<(OperationRecord Record, Result Outcome)> SetPackageEnabledAsync(string serial, AndroidPackageSummary package, bool enabled, bool allowSystemModification = false, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<(OperationRecord Record, Result Outcome)> ForceStopPackageAsync(string serial, AndroidPackageName packageName, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<string> Outcome)> ExportApkAsync(string serial, AndroidPackageSummary package, string hostDestinationDirectory, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class StubFleet : IFleetExecutionService
    {
        public Task<Result<FleetRunReport>> ExecuteProfileAsync(DeviceProfile profile, IReadOnlyList<AndroidDevice> targetDevices, bool maskSerialsInReport = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<FleetRunReport>.Success(new FleetRunReport(
                Guid.NewGuid(),
                profile.Name,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow,
                targetDevices.Select(d => new FleetDeviceResult(d.Serial, SerialMasker.Mask(d.Serial), "id", d.DisplayName, true, 1, 0, 0, "1 applied", [])).ToArray())));

        public Task<Result> RollbackUndoRecordAsync(Guid undoRecordId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());

        public Task<IReadOnlyList<UndoRecord>> GetRecentUndoRecordsAsync(string? deviceIdentity = null, int limit = 100, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<UndoRecord>>([]);

        public string ExportReportJson(FleetRunReport report) => JsonSerializer.Serialize(report);
    }
}
