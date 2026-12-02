using System.IO.Compression;
using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DroidForge.Application.Tests;

public sealed class AppIconServiceTests : IDisposable
{
    private readonly string _cacheDir;

    public AppIconServiceTests()
    {
        _cacheDir = Path.Combine(Path.GetTempPath(), "droidforge-appicon-tests-" + Guid.NewGuid().ToString("N"));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_cacheDir))
            {
                Directory.Delete(_cacheDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public async Task GetPackageIconBytesAsync_ExtractsHighestDensityLauncherIconAndCachesToDisk()
    {
        var mdpiBytes = "MDPI-PNG"u8.ToArray();
        var xxxhdpiBytes = "XXXHDPI-ROUND-PNG-PAYLOAD"u8.ToArray();

        using var apkStream = new MemoryStream();
        using (var zip = new ZipArchive(apkStream, ZipArchiveMode.Create, leaveOpen: true))
        {
            var e1 = zip.CreateEntry("res/mipmap-mdpi-v4/ic_launcher.png");
            await using (var s1 = e1.Open()) { await s1.WriteAsync(mdpiBytes); }

            var e2 = zip.CreateEntry("res/mipmap-xxxhdpi-v4/ic_launcher_round.png");
            await using (var s2 = e2.Open()) { await s2.WriteAsync(xxxhdpiBytes); }
        }

        var apkBytes = apkStream.ToArray();
        var sync = new FakeApkSyncClient("/data/app/com.example.app/base.apk", apkBytes);
        var registry = new OnlineAdbRegistry("DEV001");
        var service = new AppIconService(sync, registry, NullLogger<AppIconService>.Instance, _cacheDir);

        var pkg = AndroidPackageName.Create("com.example.app");

        // 1. First call pulls APK, extracts highest-density launcher icon, caches to disk, and deletes temp .apk.part
        var first = await service.GetPackageIconBytesAsync("DEV001", pkg, "/data/app/com.example.app/base.apk");
        Assert.True(first.IsSuccess);
        Assert.Equal(xxxhdpiBytes, first.Value);
        Assert.Equal(1, sync.ReceiveCalls);
        Assert.Empty(Directory.GetFiles(_cacheDir, "*.apk.part"));

        // 2. Fresh AppIconService instance hits disk cache without calling ADB Sync again!
        var secondService = new AppIconService(sync, registry, NullLogger<AppIconService>.Instance, _cacheDir);
        var second = await secondService.GetPackageIconBytesAsync("DEV001", pkg, "/data/app/com.example.app/base.apk");
        Assert.True(second.IsSuccess);
        Assert.Equal(xxxhdpiBytes, second.Value);
        Assert.Equal(1, sync.ReceiveCalls);
    }

    private sealed class FakeApkSyncClient(string remotePath, byte[] apkBytes) : IAdbSyncClient
    {
        public int ReceiveCalls { get; private set; }

        public Task<Result<AdbSyncCapabilities>> GetCapabilitiesAsync(DeviceSerial serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AdbSyncCapabilities>.Success(new AdbSyncCapabilities(true, true, false, new HashSet<string>())));

        public Task<Result<AdbSyncEntry>> StatAsync(DeviceSerial serial, RemotePath path, bool followSymlinks = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(string.Equals(path.Value, remotePath, StringComparison.Ordinal)
                ? Result<AdbSyncEntry>.Success(new AdbSyncEntry { Name = "base.apk", FullPath = remotePath, Mode = AdbSyncEntry.RegularFileMode | 0x1A4u, Size = apkBytes.Length, IsProtocolV2 = true })
                : Result<AdbSyncEntry>.Success(new AdbSyncEntry { Name = path.FileName, FullPath = path.Value, Mode = 0, Errno = 2 }));

        public Task<Result<IReadOnlyList<AdbSyncEntry>>> ListDirectoryAsync(DeviceSerial serial, RemotePath path, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AdbSyncEntry>>.Success([]));

        public Task<Result<long>> SendFileAsync(DeviceSerial serial, Stream localSource, long? totalBytes, RemotePath remoteDestination, uint unixMode = 0x81A4, DateTimeOffset? modifiedAt = null, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<long>.Failure(ErrorCode.ValidationFailed, "Unused"));

        public async Task<Result<long>> ReceiveFileAsync(DeviceSerial serial, RemotePath remoteSource, Stream localDestination, long? expectedTotalBytes = null, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            ReceiveCalls++;
            await localDestination.WriteAsync(apkBytes, cancellationToken).ConfigureAwait(false);
            return Result<long>.Success(apkBytes.Length);
        }
    }

    private sealed class OnlineAdbRegistry(string serial) : IDeviceRegistry
    {
        private readonly AndroidDevice _device = new()
        {
            Serial = serial,
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
        };
        public IReadOnlyList<AndroidDevice> Devices => [_device];
        public AndroidDevice? SelectedDevice => _device;
        public ConnectionState ConnectionState { get; } = new() { AdbTool = ToolInfo.NotChecked(ToolKind.Adb), FastbootTool = ToolInfo.NotChecked(ToolKind.Fastboot) };
        public IReadOnlyList<DeviceSession> Sessions => [];
        public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices => [];
        public event EventHandler? StateChanged { add { } remove { } }
        public void SelectDevice(string? serial1) { }
        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<AndroidDevice>>.Success(Devices));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
    }
}
