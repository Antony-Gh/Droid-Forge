using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DroidForge.Application.Tests;

public sealed class RemoteFilePreviewServiceTests : IDisposable
{
    private readonly string _cacheRoot;

    public RemoteFilePreviewServiceTests()
    {
        _cacheRoot = Path.Combine(Path.GetTempPath(), "droidforge-preview-tests-" + Guid.NewGuid().ToString("N"));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_cacheRoot))
            {
                Directory.Delete(_cacheRoot, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup locks.
        }
    }

    [Fact]
    public async Task StageFileForOpenAsync_DownloadsAtomically_ReusesFreshCache_AndRejectsInvalidTargets()
    {
        var sync = new StubPreviewSyncClient();
        var registry = new StubPreviewDeviceRegistry("DEV001");
        var service = new RemoteFilePreviewService(sync, registry, NullLogger<RemoteFilePreviewService>.Instance, _cacheRoot);

        var filePath = RemotePath.Create("/storage/emulated/0/Download/report.pdf");
        var mtime = new DateTimeOffset(2026, 6, 15, 10, 30, 0, TimeSpan.Zero);
        sync.Files[filePath.Value] = ("PDF-BINARY-PAYLOAD"u8.ToArray(), mtime);

        // 1. First open downloads over ADB sync into local preview cache atomically (no leftover .part)
        var first = await service.StageFileForOpenAsync("DEV001", filePath);
        Assert.True(first.IsSuccess);
        Assert.True(File.Exists(first.Value));
        Assert.Equal("PDF-BINARY-PAYLOAD"u8.ToArray(), await File.ReadAllBytesAsync(first.Value));
        Assert.Equal(1, sync.ReceiveCalls);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(first.Value)!, "*.droidforge.part"));

        // 2. Second open with unchanged size/mtime reuses cached copy without re-transferring
        var second = await service.StageFileForOpenAsync("DEV001", filePath);
        Assert.True(second.IsSuccess);
        Assert.Equal(first.Value, second.Value);
        Assert.Equal(1, sync.ReceiveCalls);

        // 3. Directory cannot be opened as regular file
        var dirPath = RemotePath.Create("/storage/emulated/0/Download");
        sync.Directories.Add(dirPath.Value);
        var dirRes = await service.StageFileForOpenAsync("DEV001", dirPath);
        Assert.False(dirRes.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, dirRes.Error.Code);

        // 4. Oversized (>256 MiB) file is rejected with actionable error
        var hugePath = RemotePath.Create("/storage/emulated/0/Download/huge.iso");
        sync.ReportedSizes[hugePath.Value] = RemoteFilePreviewService.MaxOpenFileBytes + 1;
        var hugeRes = await service.StageFileForOpenAsync("DEV001", hugePath);
        Assert.False(hugeRes.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, hugeRes.Error.Code);
    }

    [Fact]
    public async Task GetImageThumbnailBytesAsync_CachesBytes_AndEnforcesSizeLimit()
    {
        var sync = new StubPreviewSyncClient();
        var registry = new StubPreviewDeviceRegistry("DEV001");
        var service = new RemoteFilePreviewService(sync, registry, NullLogger<RemoteFilePreviewService>.Instance, _cacheRoot);

        var imgPath = RemotePath.Create("/storage/emulated/0/DCIM/photo.jpg");
        var payload = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x01, 0x02, 0x03, 0x04 };
        var mtime = new DateTimeOffset(2026, 6, 15, 11, 0, 0, TimeSpan.Zero);
        sync.Files[imgPath.Value] = (payload, mtime);

        var first = await service.GetImageThumbnailBytesAsync("DEV001", imgPath, payload.Length, mtime);
        Assert.True(first.IsSuccess);
        Assert.Equal(payload, first.Value);
        Assert.Equal(1, sync.ReceiveCalls);

        // Second call hits in-memory cache
        var second = await service.GetImageThumbnailBytesAsync("DEV001", imgPath, payload.Length, mtime);
        Assert.True(second.IsSuccess);
        Assert.Equal(payload, second.Value);
        Assert.Equal(1, sync.ReceiveCalls);

        // Oversized (>16 MiB) thumbnail is rejected without calling sync
        var hugeImg = RemotePath.Create("/storage/emulated/0/DCIM/raw_pano.png");
        var oversized = await service.GetImageThumbnailBytesAsync(
            "DEV001",
            hugeImg,
            RemoteFilePreviewService.MaxThumbnailSourceBytes + 1024,
            mtime);
        Assert.False(oversized.IsSuccess);
        Assert.Equal(1, sync.ReceiveCalls);
    }

    [Fact]
    public async Task StageVideoForThumbnailAsync_DownloadsAtomicallyAndReusesCache()
    {
        var sync = new StubPreviewSyncClient();
        var registry = new StubPreviewDeviceRegistry("DEV001");
        var service = new RemoteFilePreviewService(sync, registry, NullLogger<RemoteFilePreviewService>.Instance, _cacheRoot);

        var videoPath = RemotePath.Create("/storage/emulated/0/Movies/clip.mp4");
        var payload = "FAKE-MP4-VIDEO-BYTES"u8.ToArray();
        var mtime = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        sync.Files[videoPath.Value] = (payload, mtime);

        var first = await service.StageVideoForThumbnailAsync("DEV001", videoPath, payload.Length, mtime);
        Assert.True(first.IsSuccess);
        Assert.True(File.Exists(first.Value));
        Assert.Equal(1, sync.ReceiveCalls);

        // Second call reuses cached video file
        var second = await service.StageVideoForThumbnailAsync("DEV001", videoPath, payload.Length, mtime);
        Assert.True(second.IsSuccess);
        Assert.Equal(first.Value, second.Value);
        Assert.Equal(1, sync.ReceiveCalls);

        // Oversized (>64 MiB) video is rejected without sync
        var hugeVid = RemotePath.Create("/storage/emulated/0/Movies/movie_4k.mkv");
        var tooBig = await service.StageVideoForThumbnailAsync(
            "DEV001",
            hugeVid,
            RemoteFilePreviewService.MaxVideoThumbnailSourceBytes + 1024,
            mtime);
        Assert.False(tooBig.IsSuccess);
        Assert.Equal(1, sync.ReceiveCalls);
    }

    [Fact]
    public async Task PreviewDiskCache_EnforcesMaxSizeWithLruEviction()
    {
        var sync = new StubPreviewSyncClient();
        var registry = new StubPreviewDeviceRegistry("DEV001");
        // Cap disk budget at 400 bytes so staging two 300-byte files evicts the oldest one.
        var service = new RemoteFilePreviewService(sync, registry, NullLogger<RemoteFilePreviewService>.Instance, _cacheRoot, maxDiskCacheBytes: 400);

        var p1 = RemotePath.Create("/storage/emulated/0/Download/old.bin");
        var p2 = RemotePath.Create("/storage/emulated/0/Download/new.bin");
        var mtime = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        sync.Files[p1.Value] = (new byte[300], mtime);
        sync.Files[p2.Value] = (new byte[300], mtime);

        var res1 = await service.StageFileForOpenAsync("DEV001", p1);
        Assert.True(res1.IsSuccess);
        File.SetLastAccessTimeUtc(res1.Value, DateTime.UtcNow.AddMinutes(-10));

        var res2 = await service.StageFileForOpenAsync("DEV001", p2);
        Assert.True(res2.IsSuccess);

        Assert.False(File.Exists(res1.Value));
        Assert.True(File.Exists(res2.Value));
    }

    private sealed class StubPreviewSyncClient : IAdbSyncClient
    {
        public Dictionary<string, (byte[] Data, DateTimeOffset ModifiedAt)> Files { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Directories { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, long> ReportedSizes { get; } = new(StringComparer.Ordinal);
        public int ReceiveCalls { get; private set; }

        public Task<Result<AdbSyncCapabilities>> GetCapabilitiesAsync(DeviceSerial serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AdbSyncCapabilities>.Success(new AdbSyncCapabilities(true, true, false, new HashSet<string>(["stat_v2", "ls_v2"]))));

        public Task<Result<AdbSyncEntry>> StatAsync(DeviceSerial serial, RemotePath remotePath, bool followSymlinks = false, CancellationToken cancellationToken = default)
        {
            if (Directories.Contains(remotePath.Value))
            {
                return Task.FromResult(Result<AdbSyncEntry>.Success(new AdbSyncEntry
                {
                    Name = remotePath.FileName,
                    FullPath = remotePath.Value,
                    Mode = AdbSyncEntry.DirectoryMode | 0x1EDu,
                    Size = 4096,
                    IsProtocolV2 = true,
                }));
            }

            if (ReportedSizes.TryGetValue(remotePath.Value, out var reportedSize))
            {
                return Task.FromResult(Result<AdbSyncEntry>.Success(new AdbSyncEntry
                {
                    Name = remotePath.FileName,
                    FullPath = remotePath.Value,
                    Mode = AdbSyncEntry.RegularFileMode | 0x1A4u,
                    Size = reportedSize,
                    IsProtocolV2 = true,
                }));
            }

            if (Files.TryGetValue(remotePath.Value, out var file))
            {
                return Task.FromResult(Result<AdbSyncEntry>.Success(new AdbSyncEntry
                {
                    Name = remotePath.FileName,
                    FullPath = remotePath.Value,
                    Mode = AdbSyncEntry.RegularFileMode | 0x1A4u,
                    Size = file.Data.Length,
                    ModifiedAt = file.ModifiedAt,
                    IsProtocolV2 = true,
                }));
            }

            return Task.FromResult(Result<AdbSyncEntry>.Success(new AdbSyncEntry
            {
                Name = remotePath.FileName,
                FullPath = remotePath.Value,
                Mode = 0,
                Errno = 2,
                IsProtocolV2 = true,
            }));
        }

        public Task<Result<IReadOnlyList<AdbSyncEntry>>> ListDirectoryAsync(DeviceSerial serial, RemotePath remoteDirectory, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AdbSyncEntry>>.Success([]));

        public async Task<Result<long>> ReceiveFileAsync(
            DeviceSerial serial,
            RemotePath remoteSourcePath,
            Stream localDestination,
            long? expectedTotalBytes = null,
            IProgress<TransferProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            ReceiveCalls++;
            if (!Files.TryGetValue(remoteSourcePath.Value, out var file))
            {
                return Result<long>.Failure(ErrorCode.CommandFailed, "Not found");
            }

            await localDestination.WriteAsync(file.Data, cancellationToken).ConfigureAwait(false);
            return Result<long>.Success(file.Data.Length);
        }

        public Task<Result<long>> SendFileAsync(
            DeviceSerial serial,
            Stream localSource,
            long? totalBytes,
            RemotePath remoteDestinationPath,
            uint unixMode = 0x81A4,
            DateTimeOffset? modifiedAt = null,
            IProgress<TransferProgress>? progress = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<long>.Failure(ErrorCode.ValidationFailed, "Unused"));
    }

    private sealed class StubPreviewDeviceRegistry : IDeviceRegistry
    {
        private readonly AndroidDevice _device;

        public StubPreviewDeviceRegistry(string serial)
        {
            _device = new AndroidDevice
            {
                Serial = serial,
                Engine = DeviceEngine.Adb,
                Status = DeviceStatus.Online,
                Mode = DeviceMode.System,
                ConnectionType = ConnectionType.Usb,
            };
        }

        public ConnectionState ConnectionState { get; } = new()
        {
            AdbTool = ToolInfo.NotChecked(ToolKind.Adb),
            FastbootTool = ToolInfo.NotChecked(ToolKind.Fastboot),
        };

        public IReadOnlyList<AndroidDevice> Devices => [_device];
        public AndroidDevice? SelectedDevice => _device;
        public IReadOnlyList<DeviceSession> Sessions => [];
        public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices => [];
        public event EventHandler? StateChanged { add { } remove { } }
        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AndroidDevice>>.Success(Devices));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
        public void SelectDevice(string? serial) { }
    }
}
