using System.IO.Compression;
using System.Text;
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

public sealed class FirmwareCenterServiceTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "droidforge-fw-tests-" + Guid.NewGuid().ToString("N"));

    public FirmwareCenterServiceTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task ImportValidateAndFlash_SucceedsOnMatchingUnlockedFastbootDevice_InAdvancedMode()
    {
        var zipPath = CreateFastbootZip("shiba-update.zip", "require board=shiba\nrequire version-bootloader=ripcurrent-14.0\n", "boot.img");
        var repo = new InMemoryFirmwareRepo();
        var flasher = new FakeFlashClient();
        var device = CreateFastbootDevice("FB001", product: "shiba", lockState: BootloaderLockState.Unlocked);
        var service = CreateService(repo, flasher, device, confirmAll: true);

        var imported = await service.ImportPackageAsync(new FirmwareImportRequest(zipPath, "Google", "shiba", null, "GLOBAL", "AP2A.240805.005"));
        Assert.True(imported.IsSuccess);
        Assert.Equal("shiba", imported.Value.Inspection.DetectedBoard);
        Assert.Equal(FirmwareArchiveKind.FastbootUpdateZip, imported.Value.Inspection.Kind);

        var compat = await service.ValidateCompatibilityAsync("FB001", imported.Value.Record.Id);
        Assert.True(compat.IsSuccess);
        Assert.Equal(11, compat.Value.Checks.Count);
        Assert.True(compat.Value.CanFlash);
        Assert.Equal(0, compat.Value.BlockCount);

        // Normal mode must be blocked
        var blockedNormal = await service.FlashVerifiedPackageAsync("FB001", imported.Value.Record.Id, isAdvancedMode: false);
        Assert.False(blockedNormal.IsSuccess);
        Assert.Equal(ErrorCode.PermissionDenied, blockedNormal.Error.Code);

        // Advanced mode succeeds and records audit history
        var flashed = await service.FlashVerifiedPackageAsync("FB001", imported.Value.Record.Id, isAdvancedMode: true);
        Assert.True(flashed.IsSuccess);
        Assert.Equal(1, flasher.UpdateCalls);
        Assert.Contains(repo.History, h => h.Action == "Fastboot Flash" && h.Outcome == "Completed");
    }

    [Fact]
    public async Task ValidateCompatibilityAsync_HardBlocksCrossDeviceModelMismatchAndLockedBootloader()
    {
        var zipPath = CreateFastbootZip("husky-update.zip", "require board=husky\n", "boot.img");
        var repo = new InMemoryFirmwareRepo();
        var flasher = new FakeFlashClient();
        var device = CreateFastbootDevice("FB002", product: "shiba", lockState: BootloaderLockState.Locked);
        var service = CreateService(repo, flasher, device, confirmAll: true);

        var imported = await service.ImportPackageAsync(new FirmwareImportRequest(zipPath, "Google", "husky", null, "US", "AP2A"));
        Assert.True(imported.IsSuccess);

        var compat = await service.ValidateCompatibilityAsync("FB002", imported.Value.Record.Id);
        Assert.True(compat.IsSuccess);
        Assert.False(compat.Value.CanFlash);
        Assert.Contains(compat.Value.Checks, c => c.Name == "Exact Model / Board Match" && c.Status == FirmwareCheckStatus.Block);
        Assert.Contains(compat.Value.Checks, c => c.Name == "Bootloader & Transport State" && c.Status == FirmwareCheckStatus.Block);

        var flashAttempt = await service.FlashVerifiedPackageAsync("FB002", imported.Value.Record.Id, isAdvancedMode: true);
        Assert.False(flashAttempt.IsSuccess);
        Assert.Equal(0, flasher.UpdateCalls);
    }

    [Fact]
    public async Task ValidateAndFlash_BlocksSpoofedImportModelWhenAndroidInfoBoardContradictsDevice()
    {
        var zipPath = CreateFastbootZip("husky-spoofed.zip", "require board=husky\n", "boot.img");
        var repo = new InMemoryFirmwareRepo();
        var flasher = new FakeFlashClient();
        var device = CreateFastbootDevice("FB_SPOOF", product: "shiba", lockState: BootloaderLockState.Unlocked);
        var service = CreateService(repo, flasher, device, confirmAll: true);

        // User enters wrong model matching connected 'shiba' device, contradicting android-info.txt 'husky'
        var imported = await service.ImportPackageAsync(new FirmwareImportRequest(zipPath, "Google", "shiba", null, "US", "AP2A"));
        Assert.True(imported.IsSuccess);
        Assert.Equal("husky", imported.Value.Inspection.DetectedBoard);

        var compat = await service.ValidateCompatibilityAsync("FB_SPOOF", imported.Value.Record.Id);
        Assert.True(compat.IsSuccess);
        Assert.False(compat.Value.CanFlash);
        Assert.Contains(compat.Value.Checks, c => c.Name == "Exact Model / Board Match" && c.Status == FirmwareCheckStatus.Block);

        var flashAttempt = await service.FlashVerifiedPackageAsync("FB_SPOOF", imported.Value.Record.Id, isAdvancedMode: true);
        Assert.False(flashAttempt.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, flashAttempt.Error.Code);
        Assert.Equal(0, flasher.UpdateCalls);
    }

    [Fact]
    public async Task ImportPackageAsync_RejectsMismatchedExpectedSha256()
    {
        var zipPath = CreateFastbootZip("bad-sha.zip", "require board=shiba\n", "boot.img");
        var service = CreateService(new InMemoryFirmwareRepo(), new FakeFlashClient(), CreateFastbootDevice("FB003", "shiba", BootloaderLockState.Unlocked), confirmAll: true);

        var res = await service.ImportPackageAsync(new FirmwareImportRequest(
            zipPath, "Google", "shiba", null, null, "B1", ExpectedSha256: new string('0', 64)));

        Assert.False(res.IsSuccess);
        Assert.Equal(ErrorCode.VerificationFailed, res.Error.Code);
    }

    private string CreateFastbootZip(string fileName, string androidInfo, string partitionImg)
    {
        var path = Path.Combine(_tempDir, fileName);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        var infoEntry = zip.CreateEntry("android-info.txt");
        using (var s = infoEntry.Open()) { s.Write(Encoding.UTF8.GetBytes(androidInfo)); }
        var imgEntry = zip.CreateEntry(partitionImg);
        using (var s = imgEntry.Open()) { s.Write("FAKE-BOOT-IMG"u8.ToArray()); }
        return path;
    }

    private static AndroidDevice CreateFastbootDevice(string serial, string product, BootloaderLockState lockState) => new()
    {
        Serial = serial,
        Engine = DeviceEngine.Fastboot,
        Status = DeviceStatus.Online,
        Mode = DeviceMode.Bootloader,
        ConnectionType = ConnectionType.Usb,
        FastbootInfo = new FastbootDeviceInfo
        {
            Product = product,
            LockState = lockState,
            BootloaderVersion = "ripcurrent-14.0",
        },
    };

    private static FirmwareCenterService CreateService(InMemoryFirmwareRepo repo, IFastbootFlashClient flashClient, AndroidDevice device, bool confirmAll)
    {
        var engine = new OperationEngine(
            new InMemoryOpRepo(),
            new AutoConfirm(confirmAll),
            new DeviceLockManager(),
            NullLogger<OperationEngine>.Instance,
            TimeProvider.System);

        return new FirmwareCenterService(
            repo,
            new StubFastbootClient(device.FastbootInfo),
            flashClient,
            new SingleDeviceRegistry(device),
            engine,
            TimeProvider.System,
            NullLogger<FirmwareCenterService>.Instance);
    }

    private sealed class StubFastbootClient(FastbootDeviceInfo? info) : IFastbootClient
    {
        public Task<Result<IReadOnlyList<FastbootDeviceEntry>>> ListDevicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<FastbootDeviceEntry>>.Success([]));

        public Task<Result<FastbootDeviceInfo>> GetBootloaderInfoAsync(DeviceSerial serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(info is not null
                ? Result<FastbootDeviceInfo>.Success(info)
                : Result<FastbootDeviceInfo>.Failure(ErrorCode.CommandFailed, "Unavailable"));

        public Task<Result> RebootAsync(DeviceSerial serial, RebootMode mode, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());
    }

    private sealed class FakeFlashClient : IFastbootFlashClient
    {
        public int PartitionCalls { get; private set; }
        public int UpdateCalls { get; private set; }

        public Task<Result<string>> FlashPartitionAsync(DeviceSerial serial, string partitionName, string localImagePath, CancellationToken cancellationToken = default)
        {
            PartitionCalls++;
            return Task.FromResult(Result<string>.Success("OKAY"));
        }

        public Task<Result<string>> FlashUpdateZipAsync(DeviceSerial serial, string localZipPath, CancellationToken cancellationToken = default)
        {
            UpdateCalls++;
            return Task.FromResult(Result<string>.Success("OKAY"));
        }
    }

    private sealed class InMemoryFirmwareRepo : IFirmwareRepository
    {
        private readonly Dictionary<string, FirmwarePackageRecord> _pkgs = new(StringComparer.Ordinal);
        public List<FirmwareHistoryEntry> History { get; } = [];
        public Task<IReadOnlyList<FirmwarePackageRecord>> GetAllPackagesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<FirmwarePackageRecord>>(_pkgs.Values.ToList());
        public Task<FirmwarePackageRecord?> GetPackageByIdAsync(string packageId, CancellationToken cancellationToken = default) => Task.FromResult(_pkgs.TryGetValue(packageId, out var p) ? p : null);
        public Task UpsertPackageAsync(FirmwarePackageRecord package, CancellationToken cancellationToken = default) { _pkgs[package.Id] = package; return Task.CompletedTask; }
        public Task DeletePackageAsync(string packageId, CancellationToken cancellationToken = default) { _pkgs.Remove(packageId); return Task.CompletedTask; }
        public Task<IReadOnlyList<FirmwareHistoryEntry>> GetHistoryAsync(string? packageId = null, int limit = 100, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<FirmwareHistoryEntry>>(History.Where(h => packageId is null || h.PackageId == packageId).Take(limit).ToList());
        public Task RecordHistoryAsync(FirmwareHistoryEntry entry, CancellationToken cancellationToken = default) { History.Insert(0, entry); return Task.CompletedTask; }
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

    private sealed class SingleDeviceRegistry(AndroidDevice device) : IDeviceRegistry
    {
        public IReadOnlyList<AndroidDevice> Devices => [device];
        public AndroidDevice? SelectedDevice => device;
        public ConnectionState ConnectionState { get; } = new() { AdbTool = ToolInfo.NotChecked(ToolKind.Adb), FastbootTool = ToolInfo.NotChecked(ToolKind.Fastboot) };
        public IReadOnlyList<DeviceSession> Sessions => [];
        public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices => [];
        public event EventHandler? StateChanged { add { } remove { } }
        public void SelectDevice(string? serial1) { }
        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<AndroidDevice>>.Success(Devices));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
    }
}
