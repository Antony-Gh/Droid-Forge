using System.Globalization;
using System.Text;
using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using DroidForge.Infrastructure.Adb;
using DroidForge.Infrastructure.Adb.Sync;
using DroidForge.Infrastructure.Database;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DroidForge.Infrastructure.Tests;

[Collection("SqliteSerialCollection")]
public sealed class AdbTrackerAndSessionTests : IDisposable
{
    private readonly string _tempDir;

    public AdbTrackerAndSessionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "droidforge-tracker-tests-" + Guid.NewGuid().ToString("N"));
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
        }
    }

    [Fact]
    public void ParseTrackDevicesPayload_HandlesEmptyAndMultiLineUpdates()
    {
        var emptyResult = AdbParsers.ParseTrackDevicesPayload(string.Empty);
        Assert.True(emptyResult.IsSuccess);
        Assert.Empty(emptyResult.Value);

        var payload = "emulator-5554          device product:sdk model:Pixel_8 device:shiba transport_id:4\n192.168.1.50:5555      unauthorized transport_id:5\n";
        var parsed = AdbParsers.ParseTrackDevicesPayload(payload);
        Assert.True(parsed.IsSuccess);
        Assert.Equal(2, parsed.Value.Count);
        Assert.Equal("emulator-5554", parsed.Value[0].Serial);
        Assert.Equal("device", parsed.Value[0].RawState);
        Assert.Equal("192.168.1.50:5555", parsed.Value[1].Serial);
        Assert.Equal("unauthorized", parsed.Value[1].RawState);
    }

    [Fact]
    public async Task AdbDeviceTracker_ReadsTrackDevicesStreamAndFiresEventsImmediately()
    {
        var frame1 = EncodeHostFrame("ABC123\tdevice usb:1-1 product:cheetah model:Pixel_7_Pro device:cheetah transport_id:1\n");
        var frame2 = EncodeHostFrame("");
        var serverBytes = Concat(Encoding.ASCII.GetBytes("OKAY"), frame1, frame1, frame2);

        var writtenByClient = new MemoryStream();
        var serverReadStream = new MemoryStream(serverBytes);
        var stream = new SplitStream(serverReadStream, writtenByClient);
        var socketFactory = new SingleStreamSocketFactory(stream);
        var transport = new AdbDaemonTransport(socketFactory);
        var tracker = new AdbDeviceTracker(transport, new FakeToolRegistry(true), NullLogger<AdbDeviceTracker>.Instance);

        var receivedUpdates = new List<IReadOnlyList<DeviceListEntry>>();
        var trackingStates = new List<bool>();
        tracker.DevicesChanged += (_, entries) => receivedUpdates.Add(entries);
        tracker.TrackingStateChanged += (_, active) => trackingStates.Add(active);

        await Assert.ThrowsAsync<AdbSyncProtocolException>(() => tracker.TrackOnceAsync());

        var sentCommand = Encoding.ASCII.GetString(writtenByClient.ToArray());
        Assert.Equal("0014host:track-devices-l", sentCommand);

        Assert.Equal([true, false], trackingStates);
        Assert.False(tracker.IsTrackingActive);

        // Identical duplicate frame1 should be deduplicated into 2 updates: [1 device], [0 devices]
        Assert.Equal(2, receivedUpdates.Count);
        Assert.Single(receivedUpdates[0]);
        Assert.Equal("ABC123", receivedUpdates[0][0].Serial);
        Assert.Empty(receivedUpdates[1]);
    }

    [Fact]
    public async Task SqliteDeviceRepository_PersistsAndQueriesDeviceSessionsAcrossLifecycle()
    {
        var dbPath = Path.Combine(_tempDir, "sessions.db");
        var factory = new SqliteConnectionFactory(dbPath);
        var migrator = new DatabaseMigrator(factory, NullLogger<DatabaseMigrator>.Instance);
        await migrator.MigrateAsync();

        var repo = new SqliteDeviceRepository(factory);
        var sessionId = Guid.NewGuid();
        var t0 = new DateTimeOffset(2026, 12, 7, 1, 0, 0, TimeSpan.Zero);
        var t1 = t0.AddMinutes(10);

        var session = new DeviceSession
        {
            Id = sessionId,
            Serial = "PIX8PRO1234",
            ConnectedAt = t0,
            LastStatus = DeviceStatus.Unauthorized,
            LastMode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
        };

        await repo.RecordSessionStartAsync(session);
        await repo.UpdateSessionStateAsync(session with { LastStatus = DeviceStatus.Online, ConnectionType = ConnectionType.WirelessTls });
        await repo.RecordSessionEndAsync(sessionId, t1, DeviceStatus.Disconnected);

        var loaded = await repo.GetRecentSessionsAsync(10);
        var match = Assert.Single(loaded);
        Assert.Equal(sessionId, match.Id);
        Assert.Equal("PIX8PRO1234", match.Serial);
        Assert.Equal(DeviceStatus.Disconnected, match.LastStatus);
        Assert.Equal(ConnectionType.WirelessTls, match.ConnectionType);
        Assert.Equal(t0, match.ConnectedAt);
        Assert.Equal(t1, match.DisconnectedAt);
        Assert.False(match.IsActive);
    }

    [Fact]
    public async Task DeviceRegistryService_PersistsSessionsToSqliteOnConnectAndDisconnect()
    {
        var dbPath = Path.Combine(_tempDir, "registry-sessions.db");
        var factory = new SqliteConnectionFactory(dbPath);
        await new DatabaseMigrator(factory, NullLogger<DatabaseMigrator>.Instance).MigrateAsync();
        var repo = new SqliteDeviceRepository(factory);
        var adb = new MutableAdbClient();
        var registry = new DeviceRegistryService(
            adb,
            new FakeToolRegistry(true),
            repo,
            NullLogger<DeviceRegistryService>.Instance);

        adb.Devices =
        [
            new DeviceListEntry
            {
                Serial = "SER999",
                RawState = "device",
                Status = DeviceStatus.Online,
                Mode = DeviceMode.System,
            },
        ];
        var first = await registry.RefreshAsync();
        Assert.True(first.IsSuccess);

        var activeSessions = await registry.GetRecentSessionsAsync();
        Assert.Single(activeSessions);
        Assert.True(activeSessions[0].IsActive);
        Assert.Equal(DeviceStatus.Online, activeSessions[0].LastStatus);

        adb.Devices = [];
        var second = await registry.RefreshAsync();
        Assert.True(second.IsSuccess);

        var completedSessions = await registry.GetRecentSessionsAsync();
        Assert.Single(completedSessions);
        Assert.False(completedSessions[0].IsActive);
        Assert.Equal(DeviceStatus.Disconnected, completedSessions[0].LastStatus);
    }

    [Fact]
    public async Task AutoRefreshCoordinator_TriggersImmediateRefreshOnDaemonDevicesChanged()
    {
        var registry = new TrackingFakeRegistry();
        var settings = new FakeSettingsService();
        var tracker = new FakeAdbDeviceTracker();
        await using var coordinator = new AutoRefreshCoordinator(
            registry,
            settings,
            NullLogger<AutoRefreshCoordinator>.Instance,
            usbMonitor: null,
            adbDeviceTracker: tracker);

        coordinator.Start();
        Assert.True(tracker.Started);

        tracker.RaiseDevicesChanged(
        [
            new DeviceListEntry
            {
                Serial = "DEV1",
                RawState = "device",
                Status = DeviceStatus.Online,
                Mode = DeviceMode.System,
            },
        ]);
        for (var i = 0; i < 150 && registry.RefreshCount < 1; i++)
        {
            await Task.Delay(20);
        }

        Assert.True(registry.RefreshCount >= 1);
    }

    private static byte[] EncodeHostFrame(string payload)
    {
        var body = Encoding.UTF8.GetBytes(payload);
        var header = Encoding.ASCII.GetBytes(body.Length.ToString("x4", CultureInfo.InvariantCulture));
        return Concat(header, body);
    }

    private static byte[] Concat(params byte[][] chunks)
    {
        var total = chunks.Sum(c => c.Length);
        var result = new byte[total];
        var offset = 0;
        foreach (var chunk in chunks)
        {
            Buffer.BlockCopy(chunk, 0, result, offset, chunk.Length);
            offset += chunk.Length;
        }

        return result;
    }

    private sealed class SingleStreamSocketFactory(Stream stream) : IAdbSocketFactory
    {
        public Task<IAdbStreamConnection> ConnectAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IAdbStreamConnection>(new StreamWrapper(stream));

        private sealed class StreamWrapper(Stream s) : IAdbStreamConnection
        {
            public Stream Stream => s;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class SplitStream(Stream readStream, Stream writeStream) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => writeStream.Flush();
        public override int Read(byte[] buffer, int offset, int count) => readStream.Read(buffer, offset, count);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            readStream.ReadAsync(buffer, offset, count, cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            readStream.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => writeStream.Write(buffer, offset, count);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            writeStream.WriteAsync(buffer, offset, count, cancellationToken);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            writeStream.WriteAsync(buffer, cancellationToken);
    }

    private sealed class FakeToolRegistry(bool adbAvailable) : IToolRegistry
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

    private sealed class FakeAdbDeviceTracker : IAdbDeviceTracker
    {
        public bool Started { get; private set; }
        public bool IsTrackingActive => Started;
        public string MechanismDescription => "Fake";
        public event EventHandler<IReadOnlyList<DeviceListEntry>>? DevicesChanged;
        public event EventHandler<bool>? TrackingStateChanged { add { } remove { } }
        public void Start() => Started = true;
        public Task StopAsync() { Started = false; return Task.CompletedTask; }
        public void RaiseDevicesChanged(IReadOnlyList<DeviceListEntry> entries) => DevicesChanged?.Invoke(this, entries);
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TrackingFakeRegistry : IDeviceRegistry
    {
        private int _refreshCount;
        public int RefreshCount => Volatile.Read(ref _refreshCount);
        public IReadOnlyList<AndroidDevice> Devices => [];
        public AndroidDevice? SelectedDevice => null;
        public ConnectionState ConnectionState => new()
        {
            AdbTool = new ToolInfo { Kind = ToolKind.Adb, Status = ToolStatus.Available },
        };
        public IReadOnlyList<DeviceSession> Sessions => [];
        public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices => [];
        public event EventHandler? StateChanged { add { } remove { } }
        public void SelectDevice(string? serial) { }
        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _refreshCount);
            return Task.FromResult(Result<IReadOnlyList<AndroidDevice>>.Success([]));
        }
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
    }

    private sealed class FakeSettingsService : ISettingsService
    {
        public AppSettings Current { get; } = new() { AutoRefreshEnabled = true, AutoRefreshIntervalSeconds = 60 };
        public event EventHandler<AppSettings>? SettingsChanged { add { } remove { } }
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<Result> UpdateAsync(AppSettings updated, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());
    }

    private sealed class MutableAdbClient : IAdbClient
    {
        public IReadOnlyList<DeviceListEntry> Devices { get; set; } = [];
        public Task<Result<IReadOnlyList<DeviceListEntry>>> ListDevicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<DeviceListEntry>>.Success(Devices));
        public Task<Result<IReadOnlyList<DeviceProperty>>> GetPropertiesAsync(DeviceSerial serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<DeviceProperty>>.Success([new DeviceProperty("ro.product.model", "Pixel")]));
        public Task<Result<BatteryInfo>> GetBatteryAsync(DeviceSerial serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<BatteryInfo>.Success(new BatteryInfo { Level = 90, Scale = 100 }));
        public Task<Result<StorageInfo>> GetStorageAsync(DeviceSerial serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<StorageInfo>.Failure(ErrorCode.CommandFailed, "N/A"));
        public Task<Result<StorageInfo>> GetSharedStorageAsync(DeviceSerial serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<StorageInfo>.Failure(ErrorCode.CommandFailed, "N/A"));
        public Task<Result<string?>> GetUserDeviceNameAsync(DeviceSerial serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<string?>.Success(null));
        public Task<Result<string?>> GetKernelVersionAsync(DeviceSerial serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<string?>.Success("6.1"));
        public Task<Result<TimeSpan>> GetUptimeAsync(DeviceSerial serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<TimeSpan>.Success(TimeSpan.FromMinutes(1)));
        public Task<Result> RebootAsync(DeviceSerial serial, RebootMode mode, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());
        public Task<Result<string>> CheckMdnsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<string>.Success("mdns ok"));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> ListMdnsServicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
        public Task<Result<string>> PairWirelessAsync(NetworkEndpoint endpoint, PairingCode code, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<string>.Success("paired"));
        public Task<Result<string>> ConnectWirelessAsync(NetworkEndpoint endpoint, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<string>.Success("connected"));
        public Task<Result<string>> DisconnectWirelessAsync(NetworkEndpoint endpoint, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<string>.Success("disconnected"));
        public Task<Result> StartServerAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
        public Task<Result> KillServerAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
    }
}
