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

public sealed class FleetAndUndoJournalTests
{
    [Fact]
    public void DeviceProfileSerializer_RejectsProtectedOsPackagesAndMalformedSchemas()
    {
        var protectedJson = """
            {
              "schemaVersion": 1,
              "name": "Unsafe",
              "disablePackages": ["com.android.systemui"]
            }
            """;

        var rejected = DeviceProfileSerializer.ParseAndValidate(protectedJson);
        Assert.False(rejected.IsSuccess);
        Assert.Equal(ErrorCode.PermissionDenied, rejected.Error.Code);

        var wrongSchema = """{ "schemaVersion": 99, "name": "Future", "disablePackages": ["com.example.foo"] }""";
        var wrongSchemaResult = DeviceProfileSerializer.ParseAndValidate(wrongSchema);
        Assert.False(wrongSchemaResult.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, wrongSchemaResult.Error.Code);
    }

    [Fact]
    public async Task FleetExecutionService_ExecutesAcrossMultipleDevicesPrescreensOfflineAndRollsBack()
    {
        var undoRepo = new InMemoryUndoJournalRepository();

        var online1 = new AndroidDevice
        {
            Serial = "PIX8A",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
            RawState = "device",
            Info = new DeviceInfo { Manufacturer = "Google", Model = "Pixel 8", BuildFingerprint = "google/shiba/14" },
        };

        var online2 = new AndroidDevice
        {
            Serial = "SAM24",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
            RawState = "device",
            Info = new DeviceInfo { Manufacturer = "Samsung", Model = "SM-S928B", BuildFingerprint = "samsung/e3q/14" },
        };

        var unauthorized = new AndroidDevice
        {
            Serial = "UNAUTH1",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Unauthorized,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
            RawState = "unauthorized",
        };

        var pkgClient = new RecordingPackageClient();
        pkgClient.InstalledBySerial["PIX8A"] =
        [
            new AndroidPackageSummary { PackageName = AndroidPackageName.Create("com.google.android.feedback"), IsSystemApp = true },
            new AndroidPackageSummary { PackageName = AndroidPackageName.Create("com.example.app"), IsSystemApp = false },
        ];
        pkgClient.InstalledBySerial["SAM24"] =
        [
            new AndroidPackageSummary { PackageName = AndroidPackageName.Create("com.samsung.android.bixby.agent"), IsSystemApp = true },
        ];

        var registry = new StaticDeviceRegistry([online1, online2, unauthorized]);
        var service = new FleetExecutionService(
            pkgClient,
            registry,
            undoRepo,
            new OemCatalogService(),
            NullLogger<FleetExecutionService>.Instance);

        var profile = new DeviceProfile
        {
            SchemaVersion = 1,
            Name = "Fleet Telemetry Cleanup",
            DisablePackages = ["com.google.android.feedback", "com.samsung.android.bixby.agent"],
            GrantPermissions = [new ProfilePermissionRule("com.example.app", "android.permission.CAMERA")],
        };

        var runResult = await service.ExecuteProfileAsync(profile, [online1, online2, unauthorized], maskSerialsInReport: true);
        Assert.True(runResult.IsSuccess);
        var report = runResult.Value;
        Assert.Equal(3, report.Devices.Count);
        Assert.Equal(2, report.SucceededDevices);
        Assert.Equal(1, report.FailedOrBlockedDevices);

        Assert.Contains(("PIX8A", "com.google.android.feedback", false), pkgClient.EnabledCalls);
        Assert.Contains(("SAM24", "com.samsung.android.bixby.agent", false), pkgClient.EnabledCalls);
        Assert.Contains(("PIX8A", "com.example.app", "android.permission.CAMERA", true), pkgClient.PermissionCalls);

        var json = service.ExportReportJson(report);
        Assert.DoesNotContain("PIX8A", json);
        Assert.Equal(SerialMasker.Mask("PIX8A"), report.Devices[0].Serial);
        Assert.Equal(SerialMasker.Mask("PIX8A"), report.Devices[0].MaskedSerial);

        var csv = service.ExportReportCsv(report);
        Assert.Contains("BatchId,ProfileName,StartedAtUtc", csv);
        Assert.Contains("\"2 applied, 1 skipped, 0 failed\"", csv);
        Assert.DoesNotContain("PIX8A", csv);

        var undoEntries = await service.GetRecentUndoRecordsAsync();
        Assert.Equal(3, undoEntries.Count);

        var disablePixEntry = undoEntries.First(u => u.DeviceSerial == "PIX8A" && u.ActionKind == UndoActionKind.DisablePackage);
        var rollbackRes = await service.RollbackUndoRecordAsync(disablePixEntry.Id);
        Assert.True(rollbackRes.IsSuccess);

        Assert.Contains(("PIX8A", "com.google.android.feedback", true), pkgClient.EnabledCalls);
        var reloaded = await undoRepo.GetAsync(disablePixEntry.Id);
        Assert.True(reloaded!.IsRolledBack);

        // Verify UninstallSystemPackage undo record rolls back cleanly via RestoreSystemPackageAsync
        var sysUninstallRecord = new UndoRecord
        {
            Id = Guid.NewGuid(),
            DeviceIdentity = "id-pix8a",
            DeviceSerial = "PIX8A",
            ActionKind = UndoActionKind.UninstallSystemPackage,
            Target = "com.google.android.feedback",
            PreviousState = "Installed (User 0)",
            AppliedState = "Uninstalled (User 0)",
            RecordedAt = DateTimeOffset.UtcNow,
        };
        await undoRepo.RecordAsync(sysUninstallRecord);
        var restoreRollback = await service.RollbackUndoRecordAsync(sysUninstallRecord.Id);
        Assert.True(restoreRollback.IsSuccess);
        Assert.Contains(("PIX8A", "com.google.android.feedback"), pkgClient.RestoredPackages);
        Assert.True((await undoRepo.GetAsync(sysUninstallRecord.Id))!.IsRolledBack);
    }

    private sealed class InMemoryUndoJournalRepository : IUndoJournalRepository
    {
        private readonly List<UndoRecord> _records = [];

        public Task RecordAsync(UndoRecord record, CancellationToken cancellationToken = default)
        {
            _records.Insert(0, record);
            return Task.CompletedTask;
        }

        public Task MarkRolledBackAsync(Guid id, DateTimeOffset rolledBackAt, CancellationToken cancellationToken = default)
        {
            var idx = _records.FindIndex(r => r.Id == id);
            if (idx >= 0)
            {
                _records[idx] = _records[idx] with { RolledBackAt = rolledBackAt };
            }

            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<UndoRecord>> GetRecentAsync(string? deviceIdentity = null, int limit = 100, CancellationToken cancellationToken = default)
        {
            IEnumerable<UndoRecord> q = _records;
            if (!string.IsNullOrWhiteSpace(deviceIdentity))
            {
                q = q.Where(r => r.DeviceIdentity == deviceIdentity);
            }

            return Task.FromResult<IReadOnlyList<UndoRecord>>(q.Take(limit).ToArray());
        }

        public Task<UndoRecord?> GetAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(_records.FirstOrDefault(r => r.Id == id));
    }

    private sealed class RecordingPackageClient : IAdbPackageClient
    {
        public Dictionary<string, IReadOnlyList<AndroidPackageSummary>> InstalledBySerial { get; } = new(StringComparer.Ordinal);
        public List<(string Serial, string Package, bool Enabled)> EnabledCalls { get; } = [];
        public List<(string Serial, string Package, string Permission, bool Granted)> PermissionCalls { get; } = [];
        public List<(string Serial, string Package)> RestoredPackages { get; } = [];

        public Task<Result<IReadOnlyList<AndroidPackageSummary>>> ListPackagesAsync(DeviceSerial serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(InstalledBySerial.TryGetValue(serial.Value, out var list)
                ? Result<IReadOnlyList<AndroidPackageSummary>>.Success(list)
                : Result<IReadOnlyList<AndroidPackageSummary>>.Success([]));

        public Task<Result<AndroidPackageDetails>> GetPackageDetailsAsync(DeviceSerial serial, AndroidPackageName packageName, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<string>> InstallApkAsync(DeviceSerial serial, string localApkPath, ApkInstallOptions options, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<string>> InstallSplitApksAsync(DeviceSerial serial, IReadOnlyList<string> localApkPaths, ApkInstallOptions options, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result> UninstallPackageAsync(DeviceSerial serial, AndroidPackageName packageName, bool keepData = false, bool forCurrentUserOnly = false, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result> SetPackageEnabledAsync(DeviceSerial serial, AndroidPackageName packageName, bool enabled, CancellationToken cancellationToken = default)
        {
            EnabledCalls.Add((serial.Value, packageName.Value, enabled));
            return Task.FromResult(Result.Success());
        }

        public Task<Result> ForceStopPackageAsync(DeviceSerial serial, AndroidPackageName packageName, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());

        public Task<Result> GrantPermissionAsync(DeviceSerial serial, AndroidPackageName packageName, string permissionName, CancellationToken cancellationToken = default)
        {
            PermissionCalls.Add((serial.Value, packageName.Value, permissionName, true));
            return Task.FromResult(Result.Success());
        }

        public Task<Result> RevokePermissionAsync(DeviceSerial serial, AndroidPackageName packageName, string permissionName, CancellationToken cancellationToken = default)
        {
            PermissionCalls.Add((serial.Value, packageName.Value, permissionName, false));
            return Task.FromResult(Result.Success());
        }

        public Task<Result> RestoreSystemPackageAsync(DeviceSerial serial, AndroidPackageName packageName, CancellationToken cancellationToken = default)
        {
            RestoredPackages.Add((serial.Value, packageName.Value));
            return Task.FromResult(Result.Success());
        }
    }

    private sealed class StaticDeviceRegistry(IReadOnlyList<AndroidDevice> devices) : IDeviceRegistry
    {
        public IReadOnlyList<AndroidDevice> Devices => devices;
        public AndroidDevice? SelectedDevice => devices.FirstOrDefault();
        public ConnectionState ConnectionState => new();
        public IReadOnlyList<DeviceSession> Sessions => [];
        public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices => [];
        public event EventHandler? StateChanged { add { } remove { } }
        public void SelectDevice(string? serial) { }
        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AndroidDevice>>.Success(devices));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
    }
}
