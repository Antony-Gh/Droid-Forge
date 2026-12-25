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

    [Fact]
    public async Task ExecuteAsync_ScreenshotBugreportAndInstallJsonSupportSuccessAndErrorEnvelopes()
    {
        var shotPath = Path.Combine(_tempDir, "screen.png");
        var bugPath = Path.Combine(_tempDir, "bugreport.zip");
        var apkPath = Path.Combine(_tempDir, "app.apk");
        await File.WriteAllBytesAsync(apkPath, "PK-APK"u8.ToArray());

        // 1. screenshot --json success & error
        var (shotDisp, shotOut, shotErr) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await shotDisp.ExecuteAsync(["screenshot", "--serial", "SER1", "--out", shotPath, "--json"]));
        Assert.Equal(string.Empty, shotErr.ToString());
        using (var doc = JsonDocument.Parse(shotOut.ToString()))
        {
            Assert.Equal("screenshot", doc.RootElement.GetProperty("command").GetString());
            Assert.Equal("SER1", doc.RootElement.GetProperty("serial").GetString());
            Assert.Equal(Path.GetFullPath(shotPath), doc.RootElement.GetProperty("outputPath").GetString());
            Assert.Equal(3L, doc.RootElement.GetProperty("sizeBytes").GetInt64());
        }

        var (shotUsageDisp, shotUsageOut, shotUsageErr) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(2, await shotUsageDisp.ExecuteAsync(["screenshot", "--json"]));
        Assert.Equal(string.Empty, shotUsageErr.ToString());
        using (var doc = JsonDocument.Parse(shotUsageOut.ToString()))
        {
            var err = doc.RootElement.GetProperty("error");
            Assert.Equal("InvalidUsage", err.GetProperty("code").GetString());
            Assert.Equal("screenshot", err.GetProperty("command").GetString());
            Assert.Equal(2, err.GetProperty("exitCode").GetInt32());
        }

        // 2. bugreport --json success & failure
        var (bugDisp, bugOut, bugErr) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await bugDisp.ExecuteAsync(["bugreport", "--serial", "SER1", "--out", bugPath, "--yes", "--json"]));
        Assert.Equal(string.Empty, bugErr.ToString());
        using (var doc = JsonDocument.Parse(bugOut.ToString()))
        {
            Assert.Equal("bugreport", doc.RootElement.GetProperty("command").GetString());
            Assert.Equal("SER1", doc.RootElement.GetProperty("serial").GetString());
            Assert.Equal(Path.GetFullPath(bugPath), doc.RootElement.GetProperty("outputPath").GetString());
            Assert.Equal(3L, doc.RootElement.GetProperty("sizeBytes").GetInt64());
        }

        var (bugFailDisp, bugFailOut, bugFailErr) = CreateDispatcher(adbAvailable: true, devices: [], bugreportFailure: true);
        Assert.Equal(3, await bugFailDisp.ExecuteAsync(["bugreport", "--serial", "SER1", "--out", bugPath, "--yes", "--json"]));
        Assert.Equal(string.Empty, bugFailErr.ToString());
        using (var doc = JsonDocument.Parse(bugFailOut.ToString()))
        {
            var err = doc.RootElement.GetProperty("error");
            Assert.Equal("DeviceNotFound", err.GetProperty("code").GetString());
            Assert.Equal("bugreport", err.GetProperty("command").GetString());
            Assert.Equal(3, err.GetProperty("exitCode").GetInt32());
        }

        // 3. install --json success & plain-text compatibility preserved
        var (instDisp, instOut, instErr) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await instDisp.ExecuteAsync(["install", "--serial", "SER1", "--apk", apkPath, "--replace", "--grant", "--yes", "--json"]));
        Assert.Equal(string.Empty, instErr.ToString());
        using (var doc = JsonDocument.Parse(instOut.ToString()))
        {
            Assert.Equal("install", doc.RootElement.GetProperty("command").GetString());
            Assert.Equal("SER1", doc.RootElement.GetProperty("serial").GetString());
            Assert.True(doc.RootElement.GetProperty("replaceExisting").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("grantRuntimePermissions").GetBoolean());
            Assert.Equal("Success", doc.RootElement.GetProperty("summary").GetString());
        }

        var (plainDisp, plainOut, plainErr) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await plainDisp.ExecuteAsync(["screenshot", "--serial", "SER1", "--out", shotPath]));
        Assert.Equal(string.Empty, plainErr.ToString());
        Assert.Equal(Path.GetFullPath(shotPath), plainOut.ToString().Trim());
    }

    [Fact]
    public async Task ExecuteAsync_PackagesForwardAndMeminfo_EmitStructuredJsonAndValidateErrors()
    {
        // 1. packages --scope user --json & invalid scope JSON error
        var (pkgDisp, pkgOut, pkgErr) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await pkgDisp.ExecuteAsync(["packages", "--serial", "SER1", "--scope", "user", "--json"]));
        Assert.Equal(string.Empty, pkgErr.ToString());
        using (var doc = JsonDocument.Parse(pkgOut.ToString()))
        {
            Assert.Equal("packages", doc.RootElement.GetProperty("command").GetString());
            Assert.Equal("User", doc.RootElement.GetProperty("scope").GetString());
            Assert.Equal(1, doc.RootElement.GetProperty("count").GetInt32());
            Assert.Equal("com.example.user", doc.RootElement.GetProperty("packages")[0].GetProperty("packageName").GetString());
        }

        var (badScopeDisp, badScopeOut, badScopeErr) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(2, await badScopeDisp.ExecuteAsync(["packages", "--serial", "SER1", "--scope", "bogus", "--json"]));
        Assert.Equal(string.Empty, badScopeErr.ToString());
        using (var doc = JsonDocument.Parse(badScopeOut.ToString()))
        {
            Assert.Equal("InvalidUsage", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        }

        // 2. forward --json & plain text
        var (fwdDisp, fwdOut, fwdErr) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await fwdDisp.ExecuteAsync(["forward", "--serial", "SER1", "--json"]));
        Assert.Equal(string.Empty, fwdErr.ToString());
        using (var doc = JsonDocument.Parse(fwdOut.ToString()))
        {
            Assert.Equal("forward", doc.RootElement.GetProperty("command").GetString());
            Assert.Equal(1, doc.RootElement.GetProperty("count").GetInt32());
            Assert.Equal(8080, doc.RootElement.GetProperty("rules")[0].GetProperty("hostPort").GetInt32());
        }

        // 3. meminfo --json & plain text
        var (memDisp, memOut, memErr) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await memDisp.ExecuteAsync(["meminfo", "--serial", "SER1", "--json"]));
        Assert.Equal(string.Empty, memErr.ToString());
        using (var doc = JsonDocument.Parse(memOut.ToString()))
        {
            Assert.Equal("meminfo", doc.RootElement.GetProperty("command").GetString());
            Assert.Equal(8_388_608L, doc.RootElement.GetProperty("totalRamKilobytes").GetInt64());
            Assert.Equal("com.android.systemui", doc.RootElement.GetProperty("topProcesses")[0].GetProperty("processName").GetString());
        }

        var (memUsageDisp, memUsageOut, memUsageErr) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(2, await memUsageDisp.ExecuteAsync(["meminfo", "--json"]));
        Assert.Equal(string.Empty, memUsageErr.ToString());
        using (var doc = JsonDocument.Parse(memUsageOut.ToString()))
        {
            Assert.Equal("meminfo", doc.RootElement.GetProperty("error").GetProperty("command").GetString());
        }

        // 4. Plain-text output & device/service error exit codes (exit 2, 3, 4)
        var (pkgPlainDisp, pkgPlainOut, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await pkgPlainDisp.ExecuteAsync(["packages", "--serial", "SER1"]));
        Assert.Contains("com.example.user\tuser\tenabled", pkgPlainOut.ToString());
        Assert.Contains("com.android.settings\tsystem\tarchived", pkgPlainOut.ToString());

        var (pkgArchDisp, pkgArchOut, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await pkgArchDisp.ExecuteAsync(["packages", "--serial", "SER1", "--scope", "archived", "--json"]));
        using (var doc = JsonDocument.Parse(pkgArchOut.ToString()))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("count").GetInt32());
            Assert.Equal("com.android.settings", doc.RootElement.GetProperty("packages")[0].GetProperty("packageName").GetString());
        }

        var (fwdPlainDisp, fwdPlainOut, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await fwdPlainDisp.ExecuteAsync(["forward", "--serial", "SER1"]));
        Assert.Contains("8080", fwdPlainOut.ToString());

        var (fwdEmptyDisp, fwdEmptyOut, _) = CreateDispatcher(adbAvailable: true, devices: [], forwardRulesOverride: []);
        Assert.Equal(0, await fwdEmptyDisp.ExecuteAsync(["forward", "--serial", "SER1"]));
        Assert.Contains("No active ADB forward or reverse tunnels.", fwdEmptyOut.ToString());

        var (fwdMissingDisp, _, fwdMissingErr) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(2, await fwdMissingDisp.ExecuteAsync(["forward"]));
        Assert.Contains("Usage:", fwdMissingErr.ToString());

        var (memPlainDisp, memPlainOut, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await memPlainDisp.ExecuteAsync(["meminfo", "--serial", "SER1"]));
        Assert.Contains("Total RAM:", memPlainOut.ToString());
        Assert.Contains("com.android.systemui", memPlainOut.ToString());

        var (memOffDisp, memOffOut, memOffErr) = CreateDispatcher(adbAvailable: true, devices: [], failDeviceLookup: true);
        Assert.Equal(3, await memOffDisp.ExecuteAsync(["meminfo", "--serial", "MISSING", "--json"]));
        Assert.Equal(string.Empty, memOffErr.ToString());
        using (var doc = JsonDocument.Parse(memOffOut.ToString()))
        {
            Assert.Equal("DeviceOffline", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        }

        var (memNoSvcDisp, memNoSvcOut, memNoSvcErr) = CreateDispatcher(adbAvailable: true, devices: [], includeRepairCenter: false);
        Assert.Equal(4, await memNoSvcDisp.ExecuteAsync(["meminfo", "--serial", "SER1", "--json"]));
        Assert.Equal(string.Empty, memNoSvcErr.ToString());
        using (var doc = JsonDocument.Parse(memNoSvcOut.ToString()))
        {
            Assert.Equal(4, doc.RootElement.GetProperty("error").GetProperty("exitCode").GetInt32());
        }
    }

    [Fact]
    public async Task ExecuteAsync_UnknownVerbJson_AndReservedHostOutputPath_ReturnStructuredErrors()
    {
        var (dispatcher, stdout, stderr) = CreateDispatcher(adbAvailable: true, devices: []);

        Assert.Equal(2, await dispatcher.ExecuteAsync(["mystery-cmd", "--json"]));
        Assert.Equal(string.Empty, stderr.ToString());
        using (var doc = JsonDocument.Parse(stdout.ToString()))
        {
            Assert.Equal("UnknownCommand", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        }

        stdout.GetStringBuilder().Clear();
        var reservedPath = Path.Combine(_tempDir, "CON.png");
        Assert.Equal(2, await dispatcher.ExecuteAsync(["screenshot", "--serial", "SER1", "--out", reservedPath, "--json"]));
        using (var doc = JsonDocument.Parse(stdout.ToString()))
        {
            Assert.Equal(nameof(ErrorCode.ValidationFailed), doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        }
    }

    private static (CliCommandDispatcher Dispatcher, StringWriter Stdout, StringWriter Stderr) CreateDispatcher(
        bool adbAvailable,
        IReadOnlyList<AndroidDevice> devices,
        bool refreshFailure = false,
        bool bugreportFailure = false,
        bool failDeviceLookup = false,
        bool includeRepairCenter = true,
        IReadOnlyList<AdbPortForwardRule>? forwardRulesOverride = null)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var confirmation = new CliConfirmationService(false);
        var registry = new StubRegistry(adbAvailable, devices, refreshFailure);
        var dispatcher = new CliCommandDispatcher(
            new StubToolRegistry(adbAvailable),
            registry,
            new StubDiagnostics(),
            new StubMaintenance(bugreportFailure, forwardRulesOverride),
            new StubAppManager(),
            new StubFleet(),
            confirmation,
            stdout,
            stderr,
            includeRepairCenter ? new StubRepairCenter(failDeviceLookup) : null);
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

    private sealed class StubMaintenance(
        bool failBugreport = false,
        IReadOnlyList<AdbPortForwardRule>? forwardRulesOverride = null) : IDeviceMaintenanceService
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

        public async Task<(OperationRecord Record, Result<string> Outcome)> CaptureScreenshotAsync(string serial, string destinationPngPath, CancellationToken cancellationToken = default)
        {
            await File.WriteAllBytesAsync(destinationPngPath, [1, 2, 3], cancellationToken).ConfigureAwait(false);
            return (MakeCliOp(), Result<string>.Success(destinationPngPath));
        }

        public async Task<(OperationRecord Record, Result<string> Outcome)> CaptureBugreportAsync(string serial, string destinationZipPath, CancellationToken cancellationToken = default)
        {
            if (failBugreport)
            {
                return (MakeCliOp(), Result<string>.Failure(ErrorCode.DeviceNotFound, $"Device '{serial}' was not found."));
            }

            await File.WriteAllBytesAsync(destinationZipPath, [1, 2, 3], cancellationToken).ConfigureAwait(false);
            return (MakeCliOp(), Result<string>.Success(destinationZipPath));
        }

        public Task<Result<IReadOnlyList<AdbPortForwardRule>>> ListPortForwardsAsync(string serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AdbPortForwardRule>>.Success(forwardRulesOverride ??
            [
                new AdbPortForwardRule(AdbForwardDirection.Forward, 8080, 8081, "tcp:8080", "tcp:8081"),
            ]));
    }

    private sealed class StubAppManager : IAppManagerService
    {
        public Task<Result<IReadOnlyList<AndroidPackageSummary>>> ListPackagesAsync(string serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AndroidPackageSummary>>.Success([
                new AndroidPackageSummary { PackageName = AndroidPackageName.Create("com.example.user"), IsSystemApp = false, InstallerPackage = "com.android.vending" },
                new AndroidPackageSummary { PackageName = AndroidPackageName.Create("com.android.settings"), IsSystemApp = true, IsArchived = true },
            ]));
        public Task<Result<AndroidPackageDetails>> GetPackageDetailsAsync(string serial, AndroidPackageName packageName, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<string> Outcome)> InstallApksAsync(string serial, IReadOnlyList<string> localApkPaths, ApkInstallOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult((MakeCliOp(), Result<string>.Success("Success")));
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

    private sealed class StubRepairCenter(bool failDeviceLookup = false) : IRepairCenterService
    {
        public IReadOnlyList<MaintenanceWorkflowDescriptor> MaintenanceWorkflows => [];
        public Task<Result<DeviceHealthReport>> RunHealthReportAsync(string serial, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<DeviceHealthReport>>> GetReportHistoryAsync(int limit = 25, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<LogcatCaptureResult>> CaptureLogcatAsync(string serial, LogcatBuffer buffer, int maxLines, bool applyPrivacyRedaction = true, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<string>> ExecuteMaintenanceWorkflowAsync(string? serial, MaintenanceWorkflowKind kind, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<string>> ExportDiagnosticsBundleAsync(DeviceHealthReport? report, LogcatCaptureResult? logcat, string destinationFolder, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<MemoryDiagnosticsSummary>> GetMemoryDiagnosticsAsync(string serial, CancellationToken cancellationToken = default) =>
            failDeviceLookup
                ? Task.FromResult(Result<MemoryDiagnosticsSummary>.Failure(ErrorCode.DeviceOffline, "Device offline."))
                : Task.FromResult(Result<MemoryDiagnosticsSummary>.Success(new MemoryDiagnosticsSummary(
                    8_388_608L,
                    2_097_152L,
                    6_291_456L,
                    [new MemoryProcessUsage("com.android.systemui", 450_000L)],
                    "Total RAM: 8,388,608K")));
    }

    private static OperationRecord MakeCliOp() => new()
    {
        Id = Guid.NewGuid(),
        Name = "CLI Stub",
        Category = OperationCategory.Maintenance,
        Risk = RiskLevel.Low,
        State = OperationState.Completed,
        CreatedAt = DateTimeOffset.UtcNow,
    };
}
