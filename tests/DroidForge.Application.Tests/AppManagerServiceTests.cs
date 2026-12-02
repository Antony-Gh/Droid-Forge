using DroidForge.Application.Operations;
using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DroidForge.Application.Tests;

public sealed class AppManagerServiceTests : IDisposable
{
    private readonly string _tempDir;

    public AppManagerServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "droidforge-appmgr-tests-" + Guid.NewGuid().ToString("N"));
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
    public async Task InstallApksAsync_RoutesSingleAndSplitBundles_AndRejectsInvalidFiles()
    {
        var (service, pkgClient, _, confirm) = BuildHarness(confirmOutcome: true);
        var baseApk = Path.Combine(_tempDir, "base.apk");
        var splitApk = Path.Combine(_tempDir, "split_arm64.apk");
        await File.WriteAllBytesAsync(baseApk, "PK-FAKE-BASE"u8.ToArray());
        await File.WriteAllBytesAsync(splitApk, "PK-FAKE-SPLIT"u8.ToArray());

        // Single APK -> InstallApkAsync
        var (_, singleRes) = await service.InstallApksAsync("DEV001", [baseApk]);
        Assert.True(singleRes.IsSuccess);
        Assert.Single(pkgClient.SingleInstalls);
        Assert.Empty(pkgClient.SplitInstalls);

        // Multiple APKs -> InstallSplitApksAsync
        var (_, splitRes) = await service.InstallApksAsync("DEV001", [baseApk, splitApk]);
        Assert.True(splitRes.IsSuccess);
        Assert.Single(pkgClient.SplitInstalls);
        Assert.Equal(2, pkgClient.SplitInstalls[0].Count);

        // Non-.apk file rejected before confirmation
        var callsBeforeBad = confirm.CallCount;
        var notApk = Path.Combine(_tempDir, "readme.txt");
        await File.WriteAllTextAsync(notApk, "hello");
        var (_, badExt) = await service.InstallApksAsync("DEV001", [notApk]);
        Assert.False(badExt.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, badExt.Error.Code);
        Assert.Equal(callsBeforeBad, confirm.CallCount);
    }

    [Fact]
    public async Task UninstallAndDisable_ProtectCriticalSystemPackages_GateSystemChangesAndRequireConfirmation()
    {
        var (service, pkgClient, _, confirm) = BuildHarness(confirmOutcome: true);

        var criticalSys = new AndroidPackageSummary { PackageName = AndroidPackageName.Create("com.android.systemui"), IsSystemApp = true };
        var optionalSys = new AndroidPackageSummary { PackageName = AndroidPackageName.Create("com.vendor.bloatware"), IsSystemApp = true };
        var userApp = new AndroidPackageSummary { PackageName = AndroidPackageName.Create("com.example.notes"), IsSystemApp = false };

        // 1. Critical OS package cannot be uninstalled or disabled even in Advanced Mode
        var (_, critUninstall) = await service.UninstallPackageAsync("DEV001", criticalSys, allowSystemUserUninstall: true);
        Assert.False(critUninstall.IsSuccess);
        Assert.Equal(ErrorCode.PermissionDenied, critUninstall.Error.Code);

        var (_, critDisable) = await service.SetPackageEnabledAsync("DEV001", criticalSys, enabled: false, allowSystemModification: true);
        Assert.False(critDisable.IsSuccess);
        Assert.Equal(ErrorCode.PermissionDenied, critDisable.Error.Code);

        // 2. Non-critical system package is blocked in Normal Mode, allowed with --user 0 + confirmation in Advanced Mode
        var (_, sysBlocked) = await service.UninstallPackageAsync("DEV001", optionalSys, allowSystemUserUninstall: false);
        Assert.False(sysBlocked.IsSuccess);
        Assert.Equal(ErrorCode.PermissionDenied, sysBlocked.Error.Code);

        var (_, sysAllowed) = await service.UninstallPackageAsync("DEV001", optionalSys, allowSystemUserUninstall: true);
        Assert.True(sysAllowed.IsSuccess);
        Assert.Contains(pkgClient.Uninstalled, u => u.Pkg == "com.vendor.bloatware" && u.ForUser0);

        // 3. Declining confirmation preserves user app
        confirm.ShouldConfirm = false;
        var (_, declined) = await service.UninstallPackageAsync("DEV001", userApp);
        Assert.False(declined.IsSuccess);
        Assert.Equal(ErrorCode.ConfirmationDeclined, declined.Error.Code);
        Assert.DoesNotContain(pkgClient.Uninstalled, u => u.Pkg == "com.example.notes");

        // 4. LaunchPackageAsync opens enabled user app and blocks disabled app
        var (_, launched) = await service.LaunchPackageAsync("DEV001", userApp);
        Assert.True(launched.IsSuccess);
        Assert.Contains("com.example.notes", pkgClient.Launched);

        var disabledApp = userApp with { IsDisabled = true };
        var (_, blockedDisabled) = await service.LaunchPackageAsync("DEV001", disabledApp);
        Assert.False(blockedDisabled.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, blockedDisabled.Error.Code);

        // Sleeping (DISABLED_UNTIL_USED) apps remain launchable and wake automatically
        var sleepingApp = userApp with { IsDisabled = false, IsSleeping = true };
        var (_, launchedSleeping) = await service.LaunchPackageAsync("DEV001", sleepingApp);
        Assert.True(launchedSleeping.IsSuccess);
    }

    [Fact]
    public async Task ExportApkAsync_PullsAtomicallyViaAdbSync_AndAvoidsOverwritingExistingFiles()
    {
        var (service, _, _, _) = BuildHarness(confirmOutcome: true);
        var pkg = new AndroidPackageSummary
        {
            PackageName = AndroidPackageName.Create("com.example.notes"),
            BaseApkPath = "/data/app/com.example.notes/base.apk",
        };

        var (_, first) = await service.ExportApkAsync("DEV001", pkg, _tempDir);
        Assert.True(first.IsSuccess);
        Assert.True(File.Exists(first.Value));
        Assert.EndsWith("com.example.notes.apk", first.Value, StringComparison.OrdinalIgnoreCase);

        // Second export allocates "com.example.notes (1).apk" rather than overwriting!
        var (_, second) = await service.ExportApkAsync("DEV001", pkg, _tempDir);
        Assert.True(second.IsSuccess);
        Assert.NotEqual(first.Value, second.Value);
        Assert.EndsWith("com.example.notes (1).apk", second.Value, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.GetFiles(_tempDir, "*.droidforge.part"));
    }

    private static (AppManagerService Service, FakePackageClient PkgClient, FakeExportSyncClient Sync, ToggleConfirm Confirm) BuildHarness(bool confirmOutcome)
    {
        var pkgClient = new FakePackageClient();
        var sync = new FakeExportSyncClient();
        var confirm = new ToggleConfirm { ShouldConfirm = confirmOutcome };
        var engine = new OperationEngine(new InMemoryOpRepo(), confirm, new DeviceLockManager(), NullLogger<OperationEngine>.Instance);
        var registry = new StaticAdbRegistry();
        var service = new AppManagerService(pkgClient, sync, registry, engine);
        return (service, pkgClient, sync, confirm);
    }

    private sealed class ToggleConfirm : IConfirmationService
    {
        public bool ShouldConfirm { get; set; } = true;
        public int CallCount { get; private set; }
        public Task<bool> ConfirmAsync(ConfirmationRequest request, CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(ShouldConfirm);
        }
    }

    private sealed class InMemoryOpRepo : IOperationRepository
    {
        public Task SaveAsync(OperationRecord record, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<OperationRecord?> GetAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<OperationRecord?>(null);
        public Task<IReadOnlyList<OperationRecord>> GetRecentAsync(int limit = 100, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<OperationRecord>>([]);
        public Task<int> MarkInterruptedAsync(DateTimeOffset recoveredAt, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<int> DeleteAllAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
    }

    private sealed class StaticAdbRegistry : IDeviceRegistry
    {
        public IReadOnlyList<AndroidDevice> Devices { get; } =
        [
            new AndroidDevice { Serial = "DEV001", Engine = DeviceEngine.Adb, Status = DeviceStatus.Online, Mode = DeviceMode.System, ConnectionType = ConnectionType.Usb },
        ];
        public AndroidDevice? SelectedDevice => Devices[0];
        public ConnectionState ConnectionState { get; } = new() { AdbTool = ToolInfo.NotChecked(ToolKind.Adb), FastbootTool = ToolInfo.NotChecked(ToolKind.Fastboot) };
        public IReadOnlyList<DeviceSession> Sessions => [];
        public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices => [];
        public event EventHandler? StateChanged { add { } remove { } }
        public void SelectDevice(string? serial) { }
        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<AndroidDevice>>.Success(Devices));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
    }

    private sealed class FakePackageClient : IAdbPackageClient
    {
        public List<string> SingleInstalls { get; } = [];
        public List<IReadOnlyList<string>> SplitInstalls { get; } = [];
        public List<(string Pkg, bool ForUser0)> Uninstalled { get; } = [];
        public List<string> Launched { get; } = [];

        public Task<Result<IReadOnlyList<AndroidPackageSummary>>> ListPackagesAsync(DeviceSerial serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AndroidPackageSummary>>.Success([]));

        public Task<Result<AndroidPackageDetails>> GetPackageDetailsAsync(DeviceSerial serial, AndroidPackageName packageName, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AndroidPackageDetails>.Success(new AndroidPackageDetails { PackageName = packageName }));

        public Task<Result<string>> InstallApkAsync(DeviceSerial serial, string localApkPath, ApkInstallOptions options, CancellationToken cancellationToken = default)
        {
            SingleInstalls.Add(localApkPath);
            return Task.FromResult(Result<string>.Success("Success"));
        }

        public Task<Result<string>> InstallSplitApksAsync(DeviceSerial serial, IReadOnlyList<string> localApkPaths, ApkInstallOptions options, CancellationToken cancellationToken = default)
        {
            SplitInstalls.Add(localApkPaths);
            return Task.FromResult(Result<string>.Success("Success"));
        }

        public Task<Result> UninstallPackageAsync(DeviceSerial serial, AndroidPackageName packageName, bool keepData = false, bool forCurrentUserOnly = false, CancellationToken cancellationToken = default)
        {
            Uninstalled.Add((packageName.Value, forCurrentUserOnly));
            return Task.FromResult(Result.Success());
        }

        public Task<Result> SetPackageEnabledAsync(DeviceSerial serial, AndroidPackageName packageName, bool enabled, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());

        public Task<Result> ForceStopPackageAsync(DeviceSerial serial, AndroidPackageName packageName, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());

        public Task<Result> LaunchPackageAsync(DeviceSerial serial, AndroidPackageName packageName, CancellationToken cancellationToken = default)
        {
            Launched.Add(packageName.Value);
            return Task.FromResult(Result.Success());
        }
    }

    private sealed class FakeExportSyncClient : IAdbSyncClient
    {
        public Task<Result<AdbSyncCapabilities>> GetCapabilitiesAsync(DeviceSerial serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AdbSyncCapabilities>.Success(new AdbSyncCapabilities(true, true, false, new HashSet<string>())));
        public Task<Result<AdbSyncEntry>> StatAsync(DeviceSerial serial, RemotePath path, bool followSymlinks = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AdbSyncEntry>.Failure(ErrorCode.ValidationFailed, "Unused"));
        public Task<Result<IReadOnlyList<AdbSyncEntry>>> ListDirectoryAsync(DeviceSerial serial, RemotePath path, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AdbSyncEntry>>.Success([]));
        public Task<Result<long>> SendFileAsync(DeviceSerial serial, Stream localSource, long? totalBytes, RemotePath remoteDestination, uint unixMode = 0x81A4, DateTimeOffset? modifiedAt = null, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<long>.Failure(ErrorCode.ValidationFailed, "Unused"));

        public async Task<Result<long>> ReceiveFileAsync(DeviceSerial serial, RemotePath remoteSource, Stream localDestination, long? expectedTotalBytes = null, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            var payload = "PK\x03\x04FAKE-APK-ARCHIVE-BYTES"u8.ToArray();
            await localDestination.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            return Result<long>.Success(payload.Length);
        }
    }
}
