using DroidForge.Application.Operations;
using DroidForge.Application.Services;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DroidForge.Application.Tests;

public sealed class RepairCenterServiceTests
{
    [Fact]
    public void LogcatPrivacyRedactor_MasksEmailsIpsTokensImeisAndSerial_WhilePreservingLoopback()
    {
        var raw = "06-01 12:00:01.000 I/Auth: user=alice@example.com ip=192.168.1.42 local=127.0.0.1 token=Bearer secret123 imei=358240051111110 dev=RF8N90ABCDE";
        var (redacted, count) = LogcatPrivacyRedactor.Redact(raw, "RF8N90ABCDE");

        Assert.DoesNotContain("alice@example.com", redacted);
        Assert.DoesNotContain("192.168.1.42", redacted);
        Assert.DoesNotContain("secret123", redacted);
        Assert.DoesNotContain("358240051111110", redacted);
        Assert.DoesNotContain("RF8N90ABCDE", redacted);
        Assert.Contains("127.0.0.1", redacted);
        Assert.Contains("[REDACTED_EMAIL]", redacted);
        Assert.Contains("[REDACTED_IP]", redacted);
        Assert.Contains("[REDACTED_TOKEN]", redacted);
        Assert.Contains("[REDACTED_ID]", redacted);
        Assert.Contains("[REDACTED_SERIAL]", redacted);
        Assert.Equal(5, count);
    }

    [Fact]
    public async Task RunHealthReportAsync_FlagsCriticalStorageAndOverheatingAndPersistsReport()
    {
        var adb = new FakeRepairAdbClient
        {
            DataStorage = new StorageInfo { MountPoint = "/data", TotalBytes = 100_000_000_000, UsedBytes = 97_000_000_000, AvailableBytes = 3_000_000_000 },
            SharedStorage = new StorageInfo { MountPoint = "/sdcard", TotalBytes = 100_000_000_000, UsedBytes = 50_000_000_000, AvailableBytes = 50_000_000_000 },
            Battery = new BatteryInfo { Level = 80, Scale = 100, Status = BatteryChargingStatus.Charging, TemperatureCelsius = 49.5 },
        };
        var diagClient = new FakeDiagnosticsClient();
        var repo = new InMemoryReportRepo();
        var service = CreateService(adb, diagClient, repo, confirmAll: true);

        var res = await service.RunHealthReportAsync("RF8N90ABCDE");

        Assert.True(res.IsSuccess);
        Assert.Equal(HealthCheckStatus.Critical, res.Value.OverallStatus);
        Assert.True(res.Value.HealthScore <= 50);
        Assert.Single(repo.Reports);
        Assert.Contains(res.Value.Checks, c => c.Name == "Internal /data Partition" && c.Status == HealthCheckStatus.Critical);
        Assert.Contains(res.Value.Checks, c => c.Name == "Battery Temperature" && c.Status == HealthCheckStatus.Critical);
    }

    [Fact]
    public async Task CaptureLogcatAsync_AppliesPrivacyRedactionByDefault()
    {
        var diagClient = new FakeDiagnosticsClient
        {
            LogcatOutput = "06-01 12:00:01 E/Crash: email=bob@corp.org serial=RF8N90ABCDE\n06-01 12:00:02 E/Crash: boom",
        };
        var service = CreateService(new FakeRepairAdbClient(), diagClient, new InMemoryReportRepo(), confirmAll: true);

        var res = await service.CaptureLogcatAsync("RF8N90ABCDE", LogcatBuffer.Crash, 200, applyPrivacyRedaction: true);

        Assert.True(res.IsSuccess);
        Assert.True(res.Value.PrivacyRedacted);
        Assert.Equal(2, res.Value.LineCount);
        Assert.Equal(2, res.Value.RedactedMatches);
        Assert.DoesNotContain("bob@corp.org", res.Value.Content);
    }

    [Fact]
    public async Task ExecuteMaintenanceWorkflowAsync_TrimsCachesWhenConfirmedAndCancelsWhenDeclined()
    {
        var diagClient = new FakeDiagnosticsClient();
        var approvedService = CreateService(new FakeRepairAdbClient(), diagClient, new InMemoryReportRepo(), confirmAll: true);
        var ok = await approvedService.ExecuteMaintenanceWorkflowAsync("RF8N90ABCDE", MaintenanceWorkflowKind.TrimAppCaches);
        Assert.True(ok.IsSuccess);
        Assert.Equal(1, diagClient.TrimCalls);

        var declinedService = CreateService(new FakeRepairAdbClient(), diagClient, new InMemoryReportRepo(), confirmAll: false);
        var declined = await declinedService.ExecuteMaintenanceWorkflowAsync("RF8N90ABCDE", MaintenanceWorkflowKind.TrimAppCaches);
        Assert.False(declined.IsSuccess);
        Assert.Equal(1, diagClient.TrimCalls);
    }

    [Fact]
    public async Task GetMemoryDiagnosticsAsync_ReturnsParsedSummaryForOnlineDevice()
    {
        var diagClient = new FakeDiagnosticsClient();
        var service = CreateService(new FakeRepairAdbClient(), diagClient, new InMemoryReportRepo(), confirmAll: true);

        var res = await service.GetMemoryDiagnosticsAsync("RF8N90ABCDE");
        Assert.True(res.IsSuccess);
        Assert.Equal(8_388_608L, res.Value.TotalRamKilobytes);
        Assert.Contains("systemui", res.Value.TopProcesses[0].ProcessName, StringComparison.Ordinal);

        var offline = await service.GetMemoryDiagnosticsAsync("MISSING");
        Assert.False(offline.IsSuccess);
    }

    [Fact]
    public async Task ExportDiagnosticsBundleAsync_WritesMeminfoJsonAndTxtWithRedaction()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"droidforge-diag-mem-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var service = CreateService(new FakeRepairAdbClient(), new FakeDiagnosticsClient(), new InMemoryReportRepo(), confirmAll: true);
            var mem = new MemoryDiagnosticsSummary(
                8_388_608L,
                2_097_152L,
                6_291_456L,
                [new MemoryProcessUsage("com.android.systemui", 450_000L)],
                "user=alice@example.com Total RAM: 8,388,608K");

            var exportRes = await service.ExportDiagnosticsBundleAsync(null, null, mem, tempDir);
            Assert.True(exportRes.IsSuccess);

            var memJsonPath = Path.Combine(exportRes.Value, "meminfo.json");
            var memTxtPath = Path.Combine(exportRes.Value, "meminfo.txt");
            Assert.True(File.Exists(memJsonPath));
            Assert.True(File.Exists(memTxtPath));

            var jsonText = await File.ReadAllTextAsync(memJsonPath);
            var txtText = await File.ReadAllTextAsync(memTxtPath);
            Assert.DoesNotContain("alice@example.com", jsonText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("alice@example.com", txtText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("com.android.systemui", txtText, StringComparison.Ordinal);

            // Empty bundle inputs and blank folder rejected cleanly
            var noInputs = await service.ExportDiagnosticsBundleAsync(null, null, null, tempDir);
            Assert.False(noInputs.IsSuccess);
            Assert.Equal(ErrorCode.ValidationFailed, noInputs.Error.Code);

            var noDir = await service.ExportDiagnosticsBundleAsync(null, null, mem, "   ");
            Assert.False(noDir.IsSuccess);
            Assert.Equal(ErrorCode.ValidationFailed, noDir.Error.Code);

            // Combined bundle writes health-report.json + logcat-main.txt + meminfo.* and redacts device serial
            var report = new DeviceHealthReport("id1", "RF8N90ABCDE", "Pixel 9", "15", DateTimeOffset.UtcNow, 95, HealthCheckStatus.Healthy, []);
            var logcat = new LogcatCaptureResult("RF8N90ABCDE", LogcatBuffer.Main, 1, false, 0, DateTimeOffset.UtcNow, "dev=RF8N90ABCDE ok");
            var fullRes = await service.ExportDiagnosticsBundleAsync(report, logcat, mem with { RawExcerpt = "serial=RF8N90ABCDE ok" }, tempDir);
            Assert.True(fullRes.IsSuccess);
            Assert.True(File.Exists(Path.Combine(fullRes.Value, "health-report.json")));
            Assert.True(File.Exists(Path.Combine(fullRes.Value, "logcat-main.txt")));
            Assert.DoesNotContain("RF8N90ABCDE", await File.ReadAllTextAsync(Path.Combine(fullRes.Value, "meminfo.txt")), StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task RunHealthReportAsync_PassesDeviceSdkLevel_AndRestartAdbInvalidatesCache()
    {
        var adb = new FakeRepairAdbClient();
        var diagClient = new FakeDiagnosticsClient();
        var pkgClient = new FakePkgClient();
        var registry = new OnlineRegistry("RF8N90ABCDE", sdkLevel: 35);
        var repo = new InMemoryReportRepo();
        var engine = new OperationEngine(
            new InMemoryOpRepo(),
            new AutoConfirm(true),
            new DeviceLockManager(),
            NullLogger<OperationEngine>.Instance,
            TimeProvider.System);
        var service = new RepairCenterService(
            adb,
            diagClient,
            pkgClient,
            registry,
            repo,
            engine,
            TimeProvider.System,
            NullLogger<RepairCenterService>.Instance);

        var healthRes = await service.RunHealthReportAsync("RF8N90ABCDE");
        Assert.True(healthRes.IsSuccess);
        Assert.Equal(35, pkgClient.LastRequestedSdkLevel);

        var restartRes = await service.ExecuteMaintenanceWorkflowAsync(null, MaintenanceWorkflowKind.RestartAdbServer);
        Assert.True(restartRes.IsSuccess);
        Assert.Equal(1, registry.InvalidateCalls);
        Assert.Equal(1, registry.RefreshCalls);
    }

    [Fact]
    public async Task ExportDiagnosticsBundleAsync_PullsAndRedactsCompanionDfcpLogsWhenAvailable()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "droidforge-dfcp-bundle-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var adb = new FakeRepairAdbClient();
            var diagClient = new FakeDiagnosticsClient();
            var pkgClient = new FakePkgClient();
            var registry = new OnlineRegistry("RF8N90ABCDE", sdkLevel: 35);
            var repo = new InMemoryReportRepo();
            var engine = new OperationEngine(
                new InMemoryOpRepo(),
                new AutoConfirm(true),
                new DeviceLockManager(),
                NullLogger<OperationEngine>.Instance,
                TimeProvider.System);
            var sessionService = new StubCompanionSessionService(
                ["12:00:01.000 [I] Bound socket for RF8N90ABCDE email=dev@example.com"]);
            var service = new RepairCenterService(
                adb,
                diagClient,
                pkgClient,
                registry,
                repo,
                engine,
                TimeProvider.System,
                NullLogger<RepairCenterService>.Instance,
                sessionService);

            var report = new DeviceHealthReport("id1", "RF8N90ABCDE", "Pixel 9", "15", DateTimeOffset.UtcNow, 95, HealthCheckStatus.Healthy, []);
            var exportRes = await service.ExportDiagnosticsBundleAsync(report, null, null, tempDir);
            Assert.True(exportRes.IsSuccess);

            var companionLogPath = Path.Combine(exportRes.Value, "companion-dfcp-logs.txt");
            Assert.True(File.Exists(companionLogPath));
            var text = await File.ReadAllTextAsync(companionLogPath);
            Assert.Contains("Bound socket", text, StringComparison.Ordinal);
            Assert.DoesNotContain("RF8N90ABCDE", text, StringComparison.Ordinal);
            Assert.DoesNotContain("dev@example.com", text, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private sealed class StubCompanionSessionService(IReadOnlyList<string> logs) : ICompanionSessionService
    {
        public Task<Result<ICompanionSession>> OpenVerifiedSessionAsync(
            string serial,
            CompanionHelperProfile? profileOverride = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<ICompanionSession>.Success(new StubCompanionSession(logs)));
    }

    private sealed class StubCompanionSession(IReadOnlyList<string> logs) : ICompanionSession
    {
        public DeviceSerial DeviceSerial => DeviceSerial.Create("RF8N90ABCDE");
        public int LocalForwardPort => 55500;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<Result<long>> PingAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<long>.Success(1));
        public Task<Result<CompanionCapabilities>> GetCapabilitiesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<string>>> GetLogsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<string>>.Success(logs));
        public Task<Result<IReadOnlyList<PimContactEntry>>> ExportContactsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<PimCallLogEntry>>> ExportCallLogsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<PimSmsEntry>>> ExportSmsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<CompanionBackupRoot>>> GetBackupRootsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<long>> StreamBackupFileAsync(string remotePath, Stream destination, IProgress<long>? bytesProgress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static RepairCenterService CreateService(
        IAdbClient adb,
        IAdbDiagnosticsClient diagClient,
        IDiagnosticReportRepository repo,
        bool confirmAll)
    {
        var engine = new OperationEngine(
            new InMemoryOpRepo(),
            new AutoConfirm(confirmAll),
            new DeviceLockManager(),
            NullLogger<OperationEngine>.Instance,
            TimeProvider.System);

        return new RepairCenterService(
            adb,
            diagClient,
            new FakePkgClient(),
            new OnlineRegistry("RF8N90ABCDE"),
            repo,
            engine,
            TimeProvider.System,
            NullLogger<RepairCenterService>.Instance);
    }

    private sealed class FakeDiagnosticsClient : IAdbDiagnosticsClient
    {
        public string LogcatOutput { get; set; } = string.Empty;
        public int TrimCalls { get; private set; }

        public Task<Result<string>> CaptureLogcatAsync(DeviceSerial serial, LogcatBuffer buffer, int maxLines = 400, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<string>.Success(LogcatOutput));

        public Task<Result<string>> TrimAppCachesAsync(DeviceSerial serial, string targetSizeToken = "256M", CancellationToken cancellationToken = default)
        {
            TrimCalls++;
            return Task.FromResult(Result<string>.Success($"Trimmed {targetSizeToken}"));
        }

        public Task<Result<MemoryDiagnosticsSummary>> GetMemoryDiagnosticsAsync(DeviceSerial serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<MemoryDiagnosticsSummary>.Success(new MemoryDiagnosticsSummary(
                8_388_608L,
                2_097_152L,
                6_291_456L,
                [new MemoryProcessUsage("com.android.systemui", 450_000L)],
                "Total RAM: 8,388,608K")));
    }

    private sealed class FakeRepairAdbClient : IAdbClient
    {
        public StorageInfo DataStorage { get; set; } = new() { MountPoint = "/data", TotalBytes = 100_000_000_000, UsedBytes = 40_000_000_000, AvailableBytes = 60_000_000_000 };
        public StorageInfo SharedStorage { get; set; } = new() { MountPoint = "/sdcard", TotalBytes = 100_000_000_000, UsedBytes = 40_000_000_000, AvailableBytes = 60_000_000_000 };
        public BatteryInfo Battery { get; set; } = new() { Level = 85, Scale = 100, Status = BatteryChargingStatus.Discharging, TemperatureCelsius = 31.0 };

        public Task<Result<IReadOnlyList<DeviceListEntry>>> ListDevicesAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<DeviceListEntry>>.Success([]));
        public Task<Result<IReadOnlyList<DeviceProperty>>> GetPropertiesAsync(DeviceSerial serial, CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<DeviceProperty>>.Success([]));
        public Task<Result<BatteryInfo>> GetBatteryAsync(DeviceSerial serial, CancellationToken cancellationToken = default) => Task.FromResult(Result<BatteryInfo>.Success(Battery));
        public Task<Result<StorageInfo>> GetStorageAsync(DeviceSerial serial, CancellationToken cancellationToken = default) => Task.FromResult(Result<StorageInfo>.Success(DataStorage));
        public Task<Result<StorageInfo>> GetSharedStorageAsync(DeviceSerial serial, CancellationToken cancellationToken = default) => Task.FromResult(Result<StorageInfo>.Success(SharedStorage));
        public Task<Result<string?>> GetUserDeviceNameAsync(DeviceSerial serial, CancellationToken cancellationToken = default) => Task.FromResult(Result<string?>.Success("Test Phone"));
        public Task<Result<string?>> GetKernelVersionAsync(DeviceSerial serial, CancellationToken cancellationToken = default) => Task.FromResult(Result<string?>.Success("5.10"));
        public Task<Result<TimeSpan>> GetUptimeAsync(DeviceSerial serial, CancellationToken cancellationToken = default) => Task.FromResult(Result<TimeSpan>.Success(TimeSpan.FromHours(12)));
        public Task<Result> RebootAsync(DeviceSerial serial, RebootMode mode, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
        public Task<Result<string>> CheckMdnsAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<string>.Success("ok"));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> ListMdnsServicesAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
        public Task<Result<string>> PairWirelessAsync(NetworkEndpoint endpoint, PairingCode code, CancellationToken cancellationToken = default) => Task.FromResult(Result<string>.Success("ok"));
        public Task<Result<string>> ConnectWirelessAsync(NetworkEndpoint endpoint, CancellationToken cancellationToken = default) => Task.FromResult(Result<string>.Success("ok"));
        public Task<Result<string>> DisconnectWirelessAsync(NetworkEndpoint endpoint, CancellationToken cancellationToken = default) => Task.FromResult(Result<string>.Success("ok"));
        public Task<Result> StartServerAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
        public Task<Result> KillServerAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
    }

    private sealed class FakePkgClient : IAdbPackageClient
    {
        public int? LastRequestedSdkLevel { get; private set; }

        public Task<Result<IReadOnlyList<AndroidPackageSummary>>> ListPackagesAsync(DeviceSerial serial, CancellationToken cancellationToken = default) =>
            ListPackagesAsync(serial, null, cancellationToken);

        public Task<Result<IReadOnlyList<AndroidPackageSummary>>> ListPackagesAsync(DeviceSerial serial, int? deviceSdkLevel, CancellationToken cancellationToken = default)
        {
            LastRequestedSdkLevel = deviceSdkLevel;
            return Task.FromResult(Result<IReadOnlyList<AndroidPackageSummary>>.Success([
                new AndroidPackageSummary { PackageName = AndroidPackageName.Create("com.example.user"), IsSystemApp = false, IsDisabled = false }
            ]));
        }
        public Task<Result<AndroidPackageDetails>> GetPackageDetailsAsync(DeviceSerial serial, AndroidPackageName packageName, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AndroidPackageDetails>.Failure(ErrorCode.CommandFailed, "Unused"));
        public Task<Result<string>> InstallApkAsync(DeviceSerial serial, string localApkPath, ApkInstallOptions options, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<string>.Success("Success"));
        public Task<Result<string>> InstallSplitApksAsync(DeviceSerial serial, IReadOnlyList<string> localApkPaths, ApkInstallOptions options, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<string>.Success("Success"));
        public Task<Result> UninstallPackageAsync(DeviceSerial serial, AndroidPackageName packageName, bool keepData, bool forCurrentUserOnly, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());
        public Task<Result> SetPackageEnabledAsync(DeviceSerial serial, AndroidPackageName packageName, bool enabled, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());
        public Task<Result> ForceStopPackageAsync(DeviceSerial serial, AndroidPackageName packageName, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());
        public Task<Result<string>> LaunchPackageAsync(DeviceSerial serial, AndroidPackageName packageName, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<string>.Success("Launched"));
    }

    private sealed class InMemoryReportRepo : IDiagnosticReportRepository
    {
        public List<DeviceHealthReport> Reports { get; } = [];
        public Task<IReadOnlyList<DeviceHealthReport>> GetRecentAsync(int limit = 50, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<DeviceHealthReport>>(Reports.Take(limit).ToList());
        public Task SaveAsync(DeviceHealthReport report, CancellationToken cancellationToken = default) { Reports.Insert(0, report); return Task.CompletedTask; }
        public Task DeleteAsync(string reportId, CancellationToken cancellationToken = default) { Reports.RemoveAll(r => r.Id == reportId); return Task.CompletedTask; }
    }

    private sealed class InMemoryOpRepo : IOperationRepository
    {
        public Task SaveAsync(OperationRecord operation, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<OperationRecord>> GetRecentAsync(int limit, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<OperationRecord>>([]);
        public Task<OperationRecord?> GetAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<OperationRecord?>(null);
        public Task<int> MarkInterruptedAsync(DateTimeOffset now, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<int> DeleteAllAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
    }

    private sealed class AutoConfirm(bool approve) : IConfirmationService
    {
        public Task<bool> ConfirmAsync(ConfirmationRequest request, CancellationToken cancellationToken = default) => Task.FromResult(approve);
    }

    private sealed class OnlineRegistry(string serial, int? sdkLevel = null) : IDeviceRegistry
    {
        private readonly AndroidDevice _device = new()
        {
            Serial = serial,
            ListingModel = "Pixel_8",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
            Info = sdkLevel.HasValue ? new DeviceInfo { SdkLevel = sdkLevel } : null,
        };
        public int InvalidateCalls { get; private set; }
        public int RefreshCalls { get; private set; }
        public IReadOnlyList<AndroidDevice> Devices => [_device];
        public AndroidDevice? SelectedDevice => _device;
        public ConnectionState ConnectionState { get; } = new() { AdbTool = ToolInfo.NotChecked(ToolKind.Adb), FastbootTool = ToolInfo.NotChecked(ToolKind.Fastboot) };
        public IReadOnlyList<DeviceSession> Sessions => [];
        public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices => [];
        public event EventHandler? StateChanged { add { } remove { } }
        public void SelectDevice(string? serial1) { }
        public void InvalidateCache(string? serial = null) => InvalidateCalls++;
        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default)
        {
            RefreshCalls++;
            return Task.FromResult(Result<IReadOnlyList<AndroidDevice>>.Success(Devices));
        }
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
    }
}
