using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using DroidForge.Infrastructure.Adb;
using DroidForge.Infrastructure.Database;
using DroidForge.Infrastructure.Logging;
using DroidForge.Infrastructure.Processes;
using DroidForge.Infrastructure.Storage;
using DroidForge.Platform;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DroidForge.Infrastructure.Tests;

[Collection("SqliteSerialCollection")]
public sealed class InfrastructureTests : IDisposable
{
    private readonly string _tempDir;

    public InfrastructureTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "droidforge-infra-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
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
    public void AdbParsers_ParsesVersionsAndComplexDeviceListings()
    {
        const string adbVerOutput = """
            Android Debug Bridge version 1.0.41
            Version 35.0.2-12147458
            Installed as C:\Sdk\platform-tools\adb.exe
            """;

        var parsedVer = AdbParsers.ParseAdbVersion(adbVerOutput);
        Assert.NotNull(parsedVer);
        Assert.Equal("35.0.2-12147458", parsedVer.Value.Version);
        Assert.Equal("1.0.41", parsedVer.Value.ProtocolVersion);
        Assert.Null(AdbParsers.ParseAdbVersion("Python 3.12.0"));

        Assert.Equal("37.0.0-14910828", AdbParsers.ParseFastbootVersion("fastboot version 37.0.0-14910828\nInstalled as /usr/bin/fastboot"));
        Assert.Null(AdbParsers.ParseFastbootVersion("not fastboot"));

        const string devicesOutput = """
            * daemon not running; starting now at tcp:5037
            * daemon started successfully
            List of devices attached
            R58M42ABCDE          device usb:1-2 product:husky model:Pixel_8_Pro device:husky transport_id:1
            SAMS998877           unauthorized usb:1-3 transport_id:2
            XIAOMI1122           offline transport_id:3
            REC990011            recovery product:cheetah model:Pixel_7_Pro transport_id:4
            SIDE7788             sideload transport_id:5
            LINUXUSB01           no permissions (user in plugdev group; are your udev rules wrong?); see [http://developer.android.com/tools/device.html] usb:1-4
            """;

        var listResult = AdbParsers.ParseDeviceList(devicesOutput);
        Assert.True(listResult.IsSuccess);
        Assert.Equal(6, listResult.Value.Count);

        Assert.Equal(DeviceStatus.Online, listResult.Value[0].Status);
        Assert.Equal(DeviceMode.System, listResult.Value[0].Mode);
        Assert.Equal("Pixel_8_Pro", listResult.Value[0].GetAttribute("model"));

        Assert.Equal(DeviceStatus.Unauthorized, listResult.Value[1].Status);
        Assert.Equal(DeviceMode.Unknown, listResult.Value[1].Mode);

        Assert.Equal(DeviceStatus.Offline, listResult.Value[2].Status);

        Assert.Equal(DeviceStatus.Online, listResult.Value[3].Status);
        Assert.Equal(DeviceMode.Recovery, listResult.Value[3].Mode);

        Assert.Equal(DeviceStatus.Online, listResult.Value[4].Status);
        Assert.Equal(DeviceMode.Sideload, listResult.Value[4].Mode);

        Assert.Equal(DeviceStatus.NoPermissions, listResult.Value[5].Status);
        Assert.Equal("1-4", listResult.Value[5].GetAttribute("usb"));
        Assert.Contains("plugdev", listResult.Value[5].StateMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        var malformed = AdbParsers.ParseDeviceList("unexpected garbage output");
        Assert.False(malformed.IsSuccess);
        Assert.Equal(ErrorCode.MalformedOutput, malformed.Error.Code);
    }

    [Fact]
    public void AdbParsers_ParsesPropertiesBatteryStorageAndUptime()
    {
        const string propOutput = """
            [ro.product.model]: [SM-S928B]
            [ro.product.manufacturer]: [samsung]
            [ro.empty.key]: []
            [init.svc.multiline]: [line1
            line2]
            """;
        var props = AdbParsers.ParseProperties(propOutput);
        Assert.Equal(4, props.Count);
        Assert.Contains(props, p => p.Key == "ro.product.model" && p.Value == "SM-S928B");
        Assert.Contains(props, p => p.Key == "init.svc.multiline" && p.Value.Contains("line2", StringComparison.Ordinal));

        const string batteryOutput = """
            Current Battery Service state:
              AC powered: false
              USB powered: true
              Wireless powered: false
              status: 2
              level: 78
              scale: 100
              voltage: 4185
              temperature: 295
              technology: Li-ion
            """;
        var battery = AdbParsers.ParseBattery(batteryOutput);
        Assert.True(battery.IsSuccess);
        Assert.Equal(78, battery.Value.Percent);
        Assert.Equal(BatteryChargingStatus.Charging, battery.Value.Status);
        Assert.Equal(29.5, battery.Value.TemperatureCelsius);
        Assert.Equal(4185, battery.Value.VoltageMillivolts);

        const string dfOutput = """
            Filesystem       1K-blocks     Used Available Use% Mounted on
            /dev/block/dm-42 118489088 42100000  76389088  36% /data
            """;
        var storage = AdbParsers.ParseStorage(dfOutput);
        Assert.True(storage.IsSuccess);
        Assert.Equal("/data", storage.Value.MountPoint);
        Assert.Equal(118489088L * 1024L, storage.Value.TotalBytes);

        var uptime = AdbParsers.ParseUptime("86400.50 172000.12\n");
        Assert.True(uptime.IsSuccess);
        Assert.Equal(TimeSpan.FromSeconds(86400.5), uptime.Value);
    }

    [Fact]
    public async Task SafeProcessRunner_RejectsShellsRelativePathsAndNulBytes_AndRunsRealBinarySafely()
    {
        var runner = new SafeProcessRunner(NullLogger<SafeProcessRunner>.Instance);

        var relative = await runner.RunAsync(new ProcessRequest { FileName = "adb.exe" });
        Assert.True(relative.StartFailed);

        var shell = await runner.RunAsync(new ProcessRequest
        {
            FileName = OperatingSystem.IsWindows() ? @"C:\Windows\System32\cmd.exe" : "/bin/sh",
            Arguments = ["/c", "echo unsafe"],
        });
        Assert.True(shell.StartFailed);
        Assert.Contains("prohibited", shell.StartError ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        var nulArg = await runner.RunAsync(new ProcessRequest
        {
            FileName = Environment.ProcessPath!,
            Arguments = ["bad\0arg"],
        });
        Assert.True(nulArg.StartFailed);

        var valid = await runner.RunAsync(new ProcessRequest
        {
            FileName = Environment.ProcessPath!,
            Arguments = ["--info"],
            Timeout = TimeSpan.FromSeconds(15),
            MaxOutputChars = 1024,
        });
        Assert.False(valid.StartFailed);
        Assert.True(valid.StandardOutput.Length <= 1024);
    }

    [Fact]
    public async Task SqliteMigrationsRepositoriesSettingsAndLogExport_WorkEndToEnd()
    {
        var dbPath = Path.Combine(_tempDir, "test.db");
        var factory = new SqliteConnectionFactory(dbPath);
        var migrator = new DatabaseMigrator(factory, NullLogger<DatabaseMigrator>.Instance);

        await migrator.MigrateAsync();
        await migrator.MigrateAsync(); // Idempotent second execution
        Assert.Equal(DatabaseMigrator.LatestVersion, await migrator.GetCurrentVersionAsync());

        var deviceRepo = new SqliteDeviceRepository(factory);
        var t0 = DateTimeOffset.UtcNow.AddHours(-2);
        await deviceRepo.UpsertAsync(new KnownDevice
        {
            Serial = "R58M42ABCDE",
            Model = "Pixel 8 Pro",
            Manufacturer = "Google",
            AndroidVersion = "15",
            FirstSeen = t0,
            LastSeen = t0,
        });

        var t1 = DateTimeOffset.UtcNow;
        await deviceRepo.UpsertAsync(new KnownDevice
        {
            Serial = "R58M42ABCDE",
            Model = null, // e.g., device reconnected unauthorized — existing model must be preserved
            Manufacturer = null,
            AndroidVersion = null,
            FirstSeen = t0,
            LastSeen = t1,
        });

        var loadedDevice = await deviceRepo.GetAsync("R58M42ABCDE");
        Assert.NotNull(loadedDevice);
        Assert.Equal("Pixel 8 Pro", loadedDevice.Model);
        Assert.Equal(t1, loadedDevice.LastSeen);

        var opRepo = new SqliteOperationRepository(factory);
        var runningId = Guid.NewGuid();
        await opRepo.SaveAsync(new OperationRecord
        {
            Id = runningId,
            Name = "Interrupted Scan",
            Category = OperationCategory.Discovery,
            Risk = RiskLevel.None,
            State = OperationState.Running,
            CreatedAt = t0,
            Log = [new OperationLogEntry(t0, OperationLogLevel.Information, "Started")],
        });

        var interruptedCount = await opRepo.MarkInterruptedAsync(t1);
        Assert.Equal(1, interruptedCount);

        var recovered = await opRepo.GetAsync(runningId);
        Assert.NotNull(recovered);
        Assert.Equal(OperationState.Failed, recovered.State);
        Assert.Single(recovered.Log);

        // Settings store round-trip + corrupt file resilience
        var settingsPath = Path.Combine(_tempDir, "settings.json");
        var settingsStore = new JsonSettingsStore(settingsPath, NullLogger<JsonSettingsStore>.Instance);
        await settingsStore.SaveAsync(new AppSettings { AutoRefreshIntervalSeconds = 12, MaskSerialNumbers = false });
        var loadedSettings = await settingsStore.LoadAsync();
        Assert.Equal(12, loadedSettings.AutoRefreshIntervalSeconds);
        Assert.False(loadedSettings.MaskSerialNumbers);

        await File.WriteAllTextAsync(settingsPath, "{not-valid-json");
        var fallbackSettings = await settingsStore.LoadAsync();
        Assert.Equal(5, fallbackSettings.AutoRefreshIntervalSeconds);

        // Shared log file export test
        Environment.SetEnvironmentVariable(PlatformServiceBase.DataDirectoryOverrideVariable, _tempDir);
        try
        {
            var platform = PlatformServiceFactory.CreateForCurrentPlatform();
            Directory.CreateDirectory(platform.LogDirectory);
            var activeLog = Path.Combine(platform.LogDirectory, "droidforge-20261201.log");
            await using var openWriter = new FileStream(activeLog, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            await using var sw = new StreamWriter(openWriter);
            await sw.WriteLineAsync("2026-12-01 [INF] Active log line");
            await sw.FlushAsync();

            var exporter = new ZipLogExportService(platform);
            var zipPath = Path.Combine(_tempDir, "export.zip");
            var count = await exporter.ExportAsync(zipPath);
            Assert.Equal(1, count);
            Assert.True(File.Exists(zipPath));
        }
        finally
        {
            Environment.SetEnvironmentVariable(PlatformServiceBase.DataDirectoryOverrideVariable, null);
        }
    }

    [Fact]
    public void SerilogLogLevelController_TogglesDebugEmissionAtRuntime()
    {
        var liveBuffer = new DroidForge.Application.Services.LiveLogBuffer(50);
        var platform = PlatformServiceFactory.CreateForCurrentPlatform();
        var controller = new SerilogLogLevelController();
        using var serilog = LoggingConfiguration
            .CreateLoggerConfiguration(platform, liveBuffer, deferredFileSink: null, levelSwitch: controller.LevelSwitch)
            .CreateLogger();

        Assert.False(controller.IsVerboseEnabled);
        serilog.Debug("Hidden debug line before verbose toggle");
        Assert.Empty(liveBuffer.Entries);

        var eventFired = new List<bool>();
        controller.VerboseChanged += (_, v) => eventFired.Add(v);
        controller.SetVerbose(true);

        Assert.True(controller.IsVerboseEnabled);
        Assert.Equal([true], eventFired);

        serilog.Debug("Visible debug DFCP trace");
        var entry = Assert.Single(liveBuffer.Entries);
        Assert.Equal(DroidForge.Application.Services.LiveLogSeverity.Debug, entry.Severity);
        Assert.Contains("Visible debug DFCP trace", entry.Message, StringComparison.Ordinal);

        controller.SetVerbose(false);
        Assert.False(controller.IsVerboseEnabled);
        serilog.Debug("Suppressed again");
        Assert.Single(liveBuffer.Entries);
    }
}
