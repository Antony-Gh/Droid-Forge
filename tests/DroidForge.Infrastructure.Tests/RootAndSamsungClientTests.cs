using System.Buffers.Binary;
using System.Text;
using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using DroidForge.Infrastructure.Adb;
using DroidForge.Infrastructure.Samsung;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DroidForge.Infrastructure.Tests;

public sealed class RootAndSamsungClientTests : IDisposable
{
    private readonly string _tempDir;

    public RootAndSamsungClientTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "df-root-samsung-infra-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public void RootMaintenanceClient_ValidatesModuleIdsSuPathsAndParsesModulesAndLs()
    {
        Assert.True(RootMaintenanceClient.ValidateModuleId("zygisk_lsposed", out var id, out _));
        Assert.Equal("zygisk_lsposed", id);
        Assert.False(RootMaintenanceClient.ValidateModuleId("../evil", out _, out _));
        Assert.False(RootMaintenanceClient.ValidateModuleId("mod;rm -rf /", out _, out _));

        Assert.True(RootMaintenanceClient.TryNormalizeSuBinary("/debug_ramdisk/su", out var su));
        Assert.Equal("/debug_ramdisk/su", su);
        Assert.False(RootMaintenanceClient.TryNormalizeSuBinary("/bin/sh", out _));

        var rawMods = """
            __MOD_BEGIN__
            __ID=playintegrityfix
            __DISABLED=1
            __REMOVE=0
            __UPDATE=0
            name=Play Integrity Fix
            version=v17.9
            author=chiteroman
            __MOD_END__
            """;
        var modules = RootMaintenanceClient.ParseModulesOutput(rawMods);
        var mod = Assert.Single(modules);
        Assert.Equal("playintegrityfix", mod.Id);
        Assert.Equal("Play Integrity Fix", mod.Name);
        Assert.False(mod.IsEnabled);
        Assert.Equal("Disabled", mod.StatusBadge);

        var rawLs = """
            total 12
            drwxr-xr-x 4 0 0 4096 2026-12-20 10:15 data
            -rw-r--r-- 1 0 0 2048 2026-12-20 10:16 init.rc
            lrw-r--r-- 1 0 0 11 2026-12-20 10:16 sdcard -> /storage/self/primary
            """;
        var entries = RootMaintenanceClient.ParseUnixLsOutput(RemotePath.Root, rawLs);
        Assert.Equal(3, entries.Count);
        Assert.Contains(entries, e => e.Name == "data" && e.IsDirectory && e.FullPath == "/data");
        Assert.Contains(entries, e => e.Name == "init.rc" && e.IsRegularFile && e.Size == 2048);
        Assert.Contains(entries, e => e.Name == "sdcard" && e.IsSymlink);
    }

    [Fact]
    public void AdbParsers_ParseHeimdallVersion_HandlesCommonBanners()
    {
        Assert.Equal("1.4.2", AdbParsers.ParseHeimdallVersion("v1.4.2\n"));
        Assert.Equal("2.1.0", AdbParsers.ParseHeimdallVersion("Heimdall v2.1.0"));
        Assert.Null(AdbParsers.ParseHeimdallVersion("unexpected error"));
    }

    [Fact]
    public async Task SamsungDownloadFlashClient_ReadsPropertiesAndRejectsInvalidPartitionNames()
    {
        var bootImg = Path.Combine(_tempDir, "boot.img");
        await File.WriteAllBytesAsync(bootImg, [1, 2, 3, 4]);

        var runner = new CapturingProcessRunner();
        var client = new SamsungDownloadFlashClient(
            new FakeSamsungAdbClient(),
            new ReadyHeimdallRegistry(),
            runner,
            new StubSettingsService(),
            TimeProvider.System);

        var diag = await client.ReadSamsungAdbDiagnosticsAsync(DeviceSerial.Create("SAMTEST1"));
        Assert.True(diag.IsSuccess);
        Assert.Equal("SM-S928B", diag.Value.Model);
        Assert.Equal("EUX", diag.Value.SalesCodeCsc);
        Assert.Equal(0, diag.Value.KnoxWarrantyBit);

        var badFlash = await client.FlashOdinPartitionsAsync(new Dictionary<string, string> { ["BOOT;EVIL"] = bootImg });
        Assert.False(badFlash.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, badFlash.Error.Code);

        var okFlash = await client.FlashOdinPartitionsAsync(new Dictionary<string, string> { ["boot"] = bootImg }, noReboot: true);
        Assert.True(okFlash.IsSuccess);
        Assert.Contains("--BOOT", runner.LastArgs);
        Assert.Contains("--no-reboot", runner.LastArgs);
    }

    [Fact]
    public async Task PlatformLokeUsbChannelFactory_SupportsLinuxAndMacOsViaLibUsb_AndHandlesErrorsCleanly()
    {
        // 1. Missing library returns ToolNotFound with OS-specific guidance
        var missingApi = new FakeLibUsbNativeApi { IsLoaded = false };
        var linuxMissing = new PlatformLokeUsbChannelFactory(() => false, () => true, () => false, missingApi);
        Assert.Null(linuxMissing.ProbeDownloadDeviceId());
        var missingRes = await linuxMissing.TryOpenChannelAsync();
        Assert.False(missingRes.IsSuccess);
        Assert.Equal(ErrorCode.ToolNotFound, missingRes.Error.Code);
        Assert.Contains("libusb-1.0-0", missingRes.Error.Message, StringComparison.Ordinal);

        // 2. Linux probe + open + auto/explicit detach + claim + bulk OUT/IN + dispose cleanup
        var readyApi = new FakeLibUsbNativeApi
        {
            IsLoaded = true,
            LoadedLibraryName = "libusb-1.0.so.0",
            Devices = [new LibUsbDiscoveredDevice(new IntPtr(0x1111), 2, 14, 0x04E8, 0x685D)],
            BulkSelection = new LibUsbBulkInterfaceSelection(1, 0x81, 0x02),
            KernelDriverWasActive = true,
        };
        var linuxFactory = new PlatformLokeUsbChannelFactory(() => false, () => true, () => false, readyApi);
        var probedId = linuxFactory.ProbeDownloadDeviceId();
        Assert.Equal("libusb:bus=002,addr=014,vid=04E8,pid=685D", probedId);

        var openRes = await linuxFactory.TryOpenChannelAsync();
        Assert.True(openRes.IsSuccess);
        await using (var channel = openRes.Value)
        {
            Assert.Contains("if=1", channel.DevicePath, StringComparison.Ordinal);
            await channel.WriteAsync("ODIN"u8.ToArray());
            Assert.Equal("ODIN"u8.ToArray(), readyApi.LastWritten);
            readyApi.NextRead = "LOKE\0\0\0\0"u8.ToArray();
            var readBuf = new byte[8];
            var n = await channel.ReadAsync(readBuf);
            Assert.Equal(8, n);
            Assert.Equal("LOKE", Encoding.ASCII.GetString(readBuf, 0, 4));
        }

        Assert.True(readyApi.DetachedKernelDriver);
        Assert.True(readyApi.ReleasedInterface);
        Assert.True(readyApi.ClosedDevice);
        Assert.True(readyApi.ExitedContext);

        // 3. macOS permission denied on libusb_open surfaces PermissionDenied with guidance
        var deniedApi = new FakeLibUsbNativeApi
        {
            IsLoaded = true,
            LoadedLibraryName = "libusb-1.0.0.dylib",
            Devices = [new LibUsbDiscoveredDevice(new IntPtr(0x2222), 1, 5, 0x04E8, 0x685D)],
            BulkSelection = new LibUsbBulkInterfaceSelection(1, 0x81, 0x02),
            OpenReturnCode = -3,
        };
        var macFactory = new PlatformLokeUsbChannelFactory(() => false, () => false, () => true, deniedApi);
        var deniedRes = await macFactory.TryOpenChannelAsync();
        Assert.False(deniedRes.IsSuccess);
        Assert.Equal(ErrorCode.PermissionDenied, deniedRes.Error.Code);
        Assert.Contains("libusb-1.0", deniedRes.Error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RootAppPrivateDataParser_ReadsRealSqlite3EngineHeaderWalAndSchemaTables()
    {
        var dbPath = Path.Combine(_tempDir, "app_state.db");
        await using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA user_version = 42;
                CREATE TABLE notes (id INTEGER PRIMARY KEY AUTOINCREMENT, title TEXT NOT NULL, updated_at INTEGER);
                CREATE INDEX idx_notes_title ON notes(title);
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        // Checkpoint WAL to rollback so standalone db header + page 1 contains full schema, while preserving user_version
        await using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            await cmd.ExecuteNonQueryAsync();
        }

        var dbBytes = await File.ReadAllBytesAsync(dbPath);
        var preview = RootAppPrivateDataParser.InspectSqliteHeaderAndSchema("/data/user/0/com.example.app/databases/app_state.db", dbBytes);

        Assert.Equal("app_state.db", preview.FileName);
        Assert.True(preview.PageSize >= 512);
        Assert.Equal("UTF-8", preview.Encoding);
        Assert.True(preview.IsWalMode);
        Assert.Equal(42, preview.UserVersion);
        Assert.Contains(preview.SchemaObjects, o => o.ObjectType == "table" && o.Name == "notes" && (o.CreateSql?.Contains("title TEXT", StringComparison.Ordinal) ?? false));
        Assert.Contains(preview.SchemaObjects, o => o.ObjectType == "index" && o.Name == "idx_notes_title");
    }

    [Fact]
    public async Task LokeProtocolCodec_AndSamsungDownloadFlashClient_PerformNativeHandshakePitDumpAndPartitionFlash()
    {
        var pitBytes = new byte[28 + 132];
        BinaryPrimitives.WriteUInt32LittleEndian(pitBytes.AsSpan(0, 4), SamsungBinaryPitParser.PitMagic);
        BinaryPrimitives.WriteInt32LittleEndian(pitBytes.AsSpan(4, 4), 1);
        var entry = pitBytes.AsSpan(28, 132);
        BinaryPrimitives.WriteInt32LittleEndian(entry.Slice(8, 4), 12);
        BinaryPrimitives.WriteUInt32LittleEndian(entry.Slice(24, 4), 65536u);
        Encoding.ASCII.GetBytes("BOOT").CopyTo(entry.Slice(36, 32));
        Encoding.ASCII.GetBytes("boot.img").CopyTo(entry.Slice(68, 32));

        var bootPayload = Encoding.ASCII.GetBytes("ANDROID!NATIVE-LOKE-BOOT-TEST-PAYLOAD");
        var bootPath = Path.Combine(_tempDir, "boot.img");
        await File.WriteAllBytesAsync(bootPath, bootPayload);

        var channelFactory = new FakeLokeUsbChannelFactory(pitBytes);
        var client = new SamsungDownloadFlashClient(
            new FakeSamsungAdbClient(),
            new ReadyHeimdallRegistry(),
            new CapturingProcessRunner(),
            new StubSettingsService(),
            TimeProvider.System,
            channelFactory);

        var detect = await client.DetectDownloadModeDeviceAsync(SamsungOdinTransportMode.NativeLokeUsb);
        Assert.True(detect.IsSuccess);
        Assert.True(detect.Value.IsDownloadDeviceDetected);
        Assert.Contains("Native Loke USB", detect.Value.DetectionMethod, StringComparison.Ordinal);

        var savedPitPath = Path.Combine(_tempDir, "dumped.pit");
        var pitOut = await client.ReadPitAsync(savedPitPath, SamsungOdinTransportMode.NativeLokeUsb);
        Assert.True(pitOut.IsSuccess);
        Assert.Contains("Partition Name: BOOT", pitOut.Value, StringComparison.Ordinal);
        Assert.Equal(pitBytes, await File.ReadAllBytesAsync(savedPitPath));

        var progressReports = new List<SamsungFlashProgress>();
        var syncProgress = new SynchronousProgress<SamsungFlashProgress>(p => progressReports.Add(p));
        var flash = await client.FlashOdinPartitionsAsync(
            new Dictionary<string, string> { ["BOOT"] = bootPath },
            pitPath: null,
            noReboot: true,
            SamsungOdinTransportMode.NativeLokeUsb,
            syncProgress);
        Assert.True(flash.IsSuccess);
        Assert.Contains("Native Loke USB protocol", flash.Value, StringComparison.Ordinal);
        Assert.Equal(bootPayload, channelFactory.LastFlashedPayload);
        Assert.False(channelFactory.RebootRequested);
        Assert.NotEmpty(progressReports);
        Assert.Equal("BOOT", progressReports[^1].PartitionName);
        Assert.Equal(bootPayload.Length, progressReports[^1].TotalBytes);
        Assert.Equal(bootPayload.Length, progressReports[^1].BytesSent);
        Assert.Equal(100.0, progressReports[^1].Percent, 1);

        // Multi-chunk transfer emits strictly monotonic per-chunk progress updates
        var largeBootPath = Path.Combine(_tempDir, "large_boot.img");
        var largePayload = new byte[450_000];
        Random.Shared.NextBytes(largePayload);
        await File.WriteAllBytesAsync(largeBootPath, largePayload);

        var multiReports = new List<SamsungFlashProgress>();
        var multiFlash = await client.FlashOdinPartitionsAsync(
            new Dictionary<string, string> { ["BOOT"] = largeBootPath },
            pitPath: null,
            noReboot: true,
            SamsungOdinTransportMode.NativeLokeUsb,
            new SynchronousProgress<SamsungFlashProgress>(p => multiReports.Add(p)));
        Assert.True(multiFlash.IsSuccess);
        Assert.True(multiReports.Count >= 3, $"Expected >=3 chunk updates, got {multiReports.Count}");
        for (var i = 1; i < multiReports.Count; i++)
        {
            Assert.True(multiReports[i].BytesSent > multiReports[i - 1].BytesSent);
            Assert.True(multiReports[i].Percent >= multiReports[i - 1].Percent);
        }
        Assert.Equal(largePayload.Length, multiReports[^1].BytesSent);
        Assert.Equal(100.0, multiReports[^1].Percent, 1);
    }

    private sealed class SynchronousProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    private sealed class FakeLokeUsbChannelFactory(byte[] pitBytes) : ILokeUsbChannelFactory
    {
        public byte[] LastFlashedPayload { get; private set; } = [];
        public bool RebootRequested { get; private set; }

        public string? ProbeDownloadDeviceId() => "USB\\VID_04E8&PID_685D";

        public Task<Result<ILokeUsbChannel>> TryOpenChannelAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<ILokeUsbChannel>.Success(new ScriptedLokeChannel(
                pitBytes,
                payload => LastFlashedPayload = payload,
                reboot => RebootRequested = reboot)));

        private sealed class ScriptedLokeChannel(
            byte[] pitBytes,
            Action<byte[]> onPayload,
            Action<bool> onEndSession) : ILokeUsbChannel
        {
            private readonly Queue<byte[]> _responses = new();
            private readonly MemoryStream _receivedFile = new();
            private int _expectedDataChunkBytes;

            public string DevicePath => "USB\\VID_04E8&PID_685D";

            public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
            {
                var span = data.Span;
                if (_expectedDataChunkBytes > 0)
                {
                    _receivedFile.Write(span);
                    _expectedDataChunkBytes = 0;
                    _responses.Enqueue(MakeResponse(LokeProtocolCodec.CommandFileTransfer, 0));
                    return Task.CompletedTask;
                }

                if (span.Length == 4 && span.SequenceEqual(LokeProtocolCodec.HandshakeRequest))
                {
                    _responses.Enqueue("LOKE"u8.ToArray());
                    return Task.CompletedTask;
                }

                var cmd = BinaryPrimitives.ReadInt32LittleEndian(span[..4]);
                var req = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(4, 4));
                switch (cmd)
                {
                    case LokeProtocolCodec.CommandSession:
                        _responses.Enqueue(MakeResponse(cmd, req == LokeProtocolCodec.SessionBegin ? 0x00030000 : 0));
                        break;
                    case LokeProtocolCodec.CommandPitTransfer:
                        if (req == LokeProtocolCodec.PitDump) _responses.Enqueue(MakeResponse(cmd, pitBytes.Length));
                        else if (req == LokeProtocolCodec.PitPart)
                        {
                            var idx = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(8, 4));
                            var offset = idx * LokeProtocolCodec.PitTransferChunkBytes;
                            var len = Math.Max(0, Math.Min(LokeProtocolCodec.PitTransferChunkBytes, pitBytes.Length - offset));
                            _responses.Enqueue(pitBytes.AsSpan(offset, len).ToArray());
                        }
                        else _responses.Enqueue(MakeResponse(cmd, 0));
                        break;
                    case LokeProtocolCodec.CommandFileTransfer:
                        if (req == LokeProtocolCodec.FilePart)
                        {
                            _expectedDataChunkBytes = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(8, 4));
                        }
                        else if (req == LokeProtocolCodec.FileEnd)
                        {
                            onPayload(_receivedFile.ToArray());
                        }
                        _responses.Enqueue(MakeResponse(cmd, 0));
                        break;
                    case LokeProtocolCodec.CommandEndSession:
                        onEndSession(req == LokeProtocolCodec.EndSessionReboot);
                        _responses.Enqueue(MakeResponse(cmd, 0));
                        break;
                }

                return Task.CompletedTask;
            }

            public Task<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                var next = _responses.Dequeue();
                var n = Math.Min(buffer.Length, next.Length);
                next.AsSpan(0, n).CopyTo(buffer.Span);
                return Task.FromResult(n);
            }

            public ValueTask DisposeAsync()
            {
                _receivedFile.Dispose();
                return ValueTask.CompletedTask;
            }

            private static byte[] MakeResponse(int cmd, int arg)
            {
                var buf = new byte[LokeProtocolCodec.ResponsePacketSize];
                BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), cmd);
                BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), arg);
                return buf;
            }
        }
    }

    private sealed class CapturingProcessRunner : IProcessRunner
    {
        public string[] LastArgs { get; private set; } = [];
        public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
        {
            LastArgs = [.. request.Arguments];
            return Task.FromResult(new ProcessResult { ExitCode = 0, StandardOutput = "OK", Duration = TimeSpan.FromMilliseconds(5) });
        }
        public Task<BinaryProcessResult> RunBinaryAsync(ProcessRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FakeSamsungAdbClient : IAdbClient
    {
        public Task<Result<IReadOnlyList<DeviceListEntry>>> ListDevicesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<DeviceProperty>>> GetPropertiesAsync(DeviceSerial serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<DeviceProperty>>.Success([
                new DeviceProperty("ro.product.model", "SM-S928B"),
                new DeviceProperty("ro.csc.sales_code", "EUX"),
                new DeviceProperty("ro.boot.bootloader", "S928BXXU1"),
                new DeviceProperty("gsm.version.baseband", "S928BXXU1MOD"),
                new DeviceProperty("ro.boot.warranty_bit", "0x0"),
            ]));
        public Task<Result<BatteryInfo>> GetBatteryAsync(DeviceSerial serial, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<StorageInfo>> GetStorageAsync(DeviceSerial serial, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<StorageInfo>> GetSharedStorageAsync(DeviceSerial serial, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<string?>> GetUserDeviceNameAsync(DeviceSerial serial, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<string?>> GetKernelVersionAsync(DeviceSerial serial, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<TimeSpan>> GetUptimeAsync(DeviceSerial serial, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result> RebootAsync(DeviceSerial serial, RebootMode mode, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<string>> CheckMdnsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> ListMdnsServicesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<string>> PairWirelessAsync(NetworkEndpoint endpoint, PairingCode code, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<string>> ConnectWirelessAsync(NetworkEndpoint endpoint, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<string>> DisconnectWirelessAsync(NetworkEndpoint endpoint, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result> StartServerAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result> KillServerAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class ReadyHeimdallRegistry : IToolRegistry
    {
        public event EventHandler? ToolsChanged { add { } remove { } }
        public ToolInfo Get(ToolKind kind) => new()
        {
            Kind = kind,
            Status = ToolStatus.Available,
            Path = OperatingSystem.IsWindows() ? @"C:\tools\heimdall.exe" : "/usr/bin/heimdall",
            Version = "2.1.0",
        };
        public Task<IReadOnlyList<ToolInfo>> DetectAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ToolInfo>>([Get(ToolKind.Heimdall)]);
    }

    private sealed class StubSettingsService : ISettingsService
    {
        public AppSettings Current => new();
        public event EventHandler<AppSettings>? SettingsChanged { add { } remove { } }
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<Result> UpdateAsync(AppSettings newSettings, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
    }

    private sealed class FakeLibUsbNativeApi : ILibUsbNativeApi
    {
        public bool IsLoaded { get; init; }
        public string LoadedLibraryName { get; init; } = "libusb-1.0.so.0";
        public IReadOnlyList<LibUsbDiscoveredDevice> Devices { get; init; } = [];
        public LibUsbBulkInterfaceSelection BulkSelection { get; init; } = new(1, 0x81, 0x02);
        public bool KernelDriverWasActive { get; init; }
        public int OpenReturnCode { get; init; }
        public byte[] LastWritten { get; private set; } = [];
        public byte[] NextRead { get; set; } = [];
        public bool DetachedKernelDriver { get; private set; }
        public bool ReleasedInterface { get; private set; }
        public bool ClosedDevice { get; private set; }
        public bool ExitedContext { get; private set; }

        public int Init(out IntPtr context)
        {
            context = new IntPtr(0xCAFE);
            return 0;
        }

        public void Exit(IntPtr context)
        {
            if (context != IntPtr.Zero) ExitedContext = true;
        }

        public IReadOnlyList<LibUsbDiscoveredDevice> EnumerateDevices(IntPtr context, out IntPtr rawDeviceListPtr)
        {
            rawDeviceListPtr = new IntPtr(0xBEEF);
            return Devices;
        }

        public void FreeDeviceList(IntPtr rawDeviceListPtr) { }

        public int Open(IntPtr devicePtr, out IntPtr deviceHandle)
        {
            deviceHandle = OpenReturnCode == 0 ? new IntPtr(0xD00D) : IntPtr.Zero;
            return OpenReturnCode;
        }

        public void Close(IntPtr deviceHandle)
        {
            if (deviceHandle != IntPtr.Zero) ClosedDevice = true;
        }

        public bool TryFindBulkInterface(IntPtr devicePtr, out LibUsbBulkInterfaceSelection selection)
        {
            selection = BulkSelection;
            return BulkSelection.InEndpoint != 0 && BulkSelection.OutEndpoint != 0;
        }

        public int SetAutoDetachKernelDriver(IntPtr deviceHandle, int enable) => 0;
        public int KernelDriverActive(IntPtr deviceHandle, int interfaceNumber) => KernelDriverWasActive ? 1 : 0;

        public int DetachKernelDriver(IntPtr deviceHandle, int interfaceNumber)
        {
            DetachedKernelDriver = true;
            return 0;
        }

        public int ClaimInterface(IntPtr deviceHandle, int interfaceNumber) => 0;

        public int ReleaseInterface(IntPtr deviceHandle, int interfaceNumber)
        {
            ReleasedInterface = true;
            return 0;
        }

        public int BulkTransfer(IntPtr deviceHandle, byte endpoint, byte[] data, int length, out int transferred, uint timeoutMs)
        {
            if ((endpoint & 0x80) == 0)
            {
                LastWritten = data[..length];
                transferred = length;
                return 0;
            }

            var copyLen = Math.Min(length, NextRead.Length);
            Array.Copy(NextRead, data, copyLen);
            transferred = copyLen;
            return 0;
        }

        public string FormatError(int errorCode) => $"LIBUSB_ERR_{errorCode}";
    }
}
