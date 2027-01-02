using System.Buffers.Binary;
using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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

        var capturedEnds = new List<(uint SeqBytes, bool EndOfFile)>();
        var seqFactory = new FakeLokeUsbChannelFactory(pitBytes) { OnFileEnd = (seq, eof) => capturedEnds.Add((seq, eof)) };
        var multiSeqResult = await LokeNativeSessionRunner.FlashPartitionsAsync(
            (await seqFactory.TryOpenChannelAsync()).Value,
            new Dictionary<string, string> { ["BOOT"] = largeBootPath },
            pitPath: null,
            noReboot: true,
            progress: null,
            maxSequenceBytes: 200_000,
            CancellationToken.None);
        Assert.True(multiSeqResult.IsSuccess, multiSeqResult.IsSuccess ? "" : multiSeqResult.Error.Message);
        Assert.Equal(3, capturedEnds.Count); // 200_000 + 200_000 + 50_000
        Assert.Equal((200_000u, false), capturedEnds[0]);
        Assert.Equal((200_000u, false), capturedEnds[1]);
        Assert.Equal((50_000u, true), capturedEnds[2]);
        Assert.Equal(largePayload, seqFactory.LastFlashedPayload);
        Assert.Equal(1, seqFactory.HandshakeCount); // Single session reused across PIT query & flash

        // 0-byte partition images are rejected cleanly before opening a session
        var emptyPath = Path.Combine(_tempDir, "empty.img");
        await File.WriteAllBytesAsync(emptyPath, []);
        var emptyFactory = new FakeLokeUsbChannelFactory(pitBytes);
        var emptyRes = await LokeNativeSessionRunner.FlashPartitionsAsync(
            (await emptyFactory.TryOpenChannelAsync()).Value,
            new Dictionary<string, string> { ["BOOT"] = emptyPath },
            pitPath: null,
            noReboot: true,
            progress: null,
            CancellationToken.None);
        Assert.False(emptyRes.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, emptyRes.Error.Code);
        Assert.Equal(0, emptyFactory.HandshakeCount);

        // Mid-transfer failure automatically triggers CommandEndSession(reboot: false) cleanup in finally
        var errLokeFactory = new FakeLokeUsbChannelFactory(pitBytes) { FailOnFileDataChunk = true };
        var errLokeRes = await LokeNativeSessionRunner.FlashPartitionsAsync(
            (await errLokeFactory.TryOpenChannelAsync()).Value,
            new Dictionary<string, string> { ["BOOT"] = largeBootPath },
            pitPath: null,
            noReboot: false,
            progress: null,
            CancellationToken.None);
        Assert.False(errLokeRes.IsSuccess);
        Assert.Equal(ErrorCode.CommandFailed, errLokeRes.Error.Code);
        Assert.Equal(1, errLokeFactory.EndSessionCalls);
        Assert.False(errLokeFactory.RebootRequested);

        // Present non-WinUSB device in ProbeDownloadDeviceId must NOT report IsDownloadDeviceDetected = true when open fails
        var nonReadyWinFactory = new FakeNonOpenableProbeLokeFactory("USB\\VID_04E8&PID_685D");
        var probeOnlyClient = new SamsungDownloadFlashClient(
            new FakeSamsungAdbClient(),
            new UnavailableHeimdallRegistry(),
            new CapturingProcessRunner(),
            new StubSettingsService(),
            TimeProvider.System,
            nonReadyWinFactory);
        var probeDetect = await probeOnlyClient.DetectDownloadModeDeviceAsync(SamsungOdinTransportMode.Auto);
        Assert.True(probeDetect.IsSuccess);
        Assert.False(probeDetect.Value.IsDownloadDeviceDetected);

        // Non-zero exit code without unknown-command message fails FastbootUnlockClient.QueryUnlockAbilityAsync
        var errFb = new DroidForge.Infrastructure.Fastboot.FastbootUnlockClient(
            new UnavailableHeimdallRegistry(),
            new CapturingProcessRunner
            {
                Handler = _ => new ProcessResult { ExitCode = 1, StandardError = "FAILED (status read failed)" },
            },
            new StubSettingsService());
        var abilityFail = await errFb.QueryUnlockAbilityAsync(DeviceSerial.Create("FBTEST01"));
        Assert.False(abilityFail.IsSuccess);
        Assert.Equal(ErrorCode.CommandFailed, abilityFail.Error.Code);
    }

    private sealed class UnavailableHeimdallRegistry : IToolRegistry
    {
        public event EventHandler? ToolsChanged { add { } remove { } }
        public ToolInfo Get(ToolKind kind) => kind == ToolKind.Fastboot
            ? new() { Kind = ToolKind.Fastboot, Status = ToolStatus.Available, Path = OperatingSystem.IsWindows() ? @"C:\tools\fastboot.exe" : "/usr/bin/fastboot" }
            : new() { Kind = kind, Status = ToolStatus.NotFound };
        public Task<IReadOnlyList<ToolInfo>> DetectAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ToolInfo>>([]);
    }

    private sealed class FakeNonOpenableProbeLokeFactory(string probeId) : ILokeUsbChannelFactory
    {
        public string? ProbeDownloadDeviceId() => probeId;
        public Task<Result<ILokeUsbChannel>> TryOpenChannelAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<ILokeUsbChannel>.Failure(ErrorCode.DeviceOffline, "WinUSB not bound."));
    }

    private sealed class SynchronousProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    private sealed class FakeLokeUsbChannelFactory(byte[] pitBytes) : ILokeUsbChannelFactory
    {
        public byte[] LastFlashedPayload { get; private set; } = [];
        public bool RebootRequested { get; private set; }
        public int HandshakeCount { get; private set; }
        public int EndSessionCalls { get; private set; }
        public bool FailOnFileDataChunk { get; init; }
        public Action<uint, bool>? OnFileEnd { get; init; }

        public string? ProbeDownloadDeviceId() => "USB\\VID_04E8&PID_685D";

        public Task<Result<ILokeUsbChannel>> TryOpenChannelAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<ILokeUsbChannel>.Success(new ScriptedLokeChannel(
                pitBytes,
                payload => LastFlashedPayload = payload,
                reboot =>
                {
                    EndSessionCalls++;
                    RebootRequested = reboot;
                },
                () => HandshakeCount++,
                FailOnFileDataChunk,
                OnFileEnd)));

        private sealed class ScriptedLokeChannel(
            byte[] pitBytes,
            Action<byte[]> onPayload,
            Action<bool> onEndSession,
            Action onHandshake,
            bool failOnFileDataChunk,
            Action<uint, bool>? onFileEnd) : ILokeUsbChannel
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
                    _responses.Enqueue(MakeResponse(LokeProtocolCodec.CommandFileTransfer, failOnFileDataChunk ? -1 : 0));
                    return Task.CompletedTask;
                }

                if (span.Length == 4 && span.SequenceEqual(LokeProtocolCodec.HandshakeRequest))
                {
                    onHandshake();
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
                            var seqCount = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(12, 4));
                            var eof = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(28, 4)) != 0;
                            onFileEnd?.Invoke(seqCount, eof);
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
        public string StdOutOverride { get; init; } = "OK";
        public Func<ProcessRequest, ProcessResult>? Handler { get; init; }
        public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
        {
            LastArgs = [.. request.Arguments];
            if (Handler is not null)
            {
                return Task.FromResult(Handler(request));
            }
            return Task.FromResult(new ProcessResult { ExitCode = 0, StandardOutput = StdOutOverride, Duration = TimeSpan.FromMilliseconds(5) });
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

    [Fact]
    public async Task RemotePath_ProtectedRoots_BlocksSensitiveRootDirectoriesFromDeletion()
    {
        var runner = new CapturingProcessRunner();
        var client = new RootMaintenanceClient(
            new ReadyAdbRegistry(),
            runner,
            new StubSettingsService(),
            new NoOpSyncClient(),
            new NoOpPackageClient(),
            TimeProvider.System);

        foreach (var raw in new[] { "/data/user", "/data/user/0", "/data/adb", "/data/adb/modules", "/data/system", "/system/bin" })
        {
            var p = RemotePath.Create(raw);
            Assert.True(p.IsProtectedRootTarget, $"Expected {raw} to be protected.");
            var res = await client.RootDeleteAsync(DeviceSerial.Create("ROOT01"), p, recursive: true, suBinaryPath: "/system/bin/su");
            Assert.False(res.IsSuccess);
            Assert.Equal(ErrorCode.ValidationFailed, res.Error.Code);
        }

        Assert.False(RemotePath.Create("/data/user/0/com.example.app").IsProtectedSystemRoot);
        Assert.Empty(runner.LastArgs);
    }

    [Fact]
    public async Task RootMaintenanceClient_DetectsAPatchSuAndDowngradesRevokedGrant()
    {
        string? probeCmdSeen = null;
        var runner = new CapturingProcessRunner
        {
            Handler = req =>
            {
                var shellArg = req.Arguments.LastOrDefault() ?? string.Empty;
                if (shellArg.Contains("which su", StringComparison.Ordinal))
                {
                    probeCmdSeen = shellArg;
                    return new ProcessResult
                    {
                        ExitCode = 0,
                        StandardOutput = "/data/adb/ap/bin/su\n__DF_SEP__\nEnforcing\n__DF_SEP__\n__DF_APATCH\n",
                        Duration = TimeSpan.FromMilliseconds(2),
                    };
                }

                return new ProcessResult
                {
                    ExitCode = 1,
                    StandardError = "Access denied",
                    Duration = TimeSpan.FromMilliseconds(2),
                };
            },
        };

        var client = new RootMaintenanceClient(
            new ReadyAdbRegistry(),
            runner,
            new StubSettingsService(),
            new NoOpSyncClient(),
            new NoOpPackageClient(),
            TimeProvider.System);

        var serial = DeviceSerial.Create("APATCH01");
        var probe = await client.ProbeNonIntrusiveAsync(serial);
        Assert.True(probe.IsSuccess);
        Assert.Contains("/data/adb/ap/bin/su", probeCmdSeen ?? string.Empty, StringComparison.Ordinal);
        Assert.True(probe.Value.IsSuBinaryPresent);
        Assert.Equal("/data/adb/ap/bin/su", probe.Value.SuBinaryPath);
        Assert.Equal(RootProvider.APatch, probe.Value.Provider);

        var verify = await client.VerifySuIdAsync(serial);
        Assert.True(verify.IsSuccess);
        Assert.False(verify.Value.IsRootGranted);
    }

    [Fact]
    public async Task RootMaintenanceClient_RestoreAppAndPrivateData_ValidatesContainmentAndTarEntries()
    {
        var runner = new CapturingProcessRunner { StdOutOverride = "__DF_RESTORE_UID=10250\n__DF_RESTORECON=\n" };
        var sync = new NoOpSyncClient();
        var client = new RootMaintenanceClient(
            new ReadyAdbRegistry(),
            runner,
            new StubSettingsService(),
            sync,
            new NoOpPackageClient(),
            TimeProvider.System);
        var serial = DeviceSerial.Create("ROOT01");

        // 1. Valid archive succeeds
        var okDir = Path.Combine(_tempDir, "ok-restore");
        Directory.CreateDirectory(okDir);
        var okTar = Path.Combine(okDir, "data.tar");
        await WriteTestTarAsync(okTar, writer =>
        {
            writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "com.example.app/"));
            var fileEntry = new PaxTarEntry(TarEntryType.RegularFile, "com.example.app/shared_prefs/prefs.xml")
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes("<map/>")),
            };
            writer.WriteEntry(fileEntry);
        });
        await WriteRootManifestAsync(okDir, "com.example.app", "data.tar", okTar);

        var okRes = await client.RestoreAppAndPrivateDataAsync(serial, okDir, restoreApk: false, "/system/bin/su");
        Assert.True(okRes.IsSuccess, okRes.IsSuccess ? "" : okRes.Error.Message);
        Assert.Equal(1, sync.SendCalls);

        // 2. Manifest filename traversal is rejected before reading external files
        var badManifestDir = Path.Combine(_tempDir, "bad-manifest");
        Directory.CreateDirectory(badManifestDir);
        await WriteRootManifestAsync(badManifestDir, "com.example.app", "../ok-restore/data.tar", okTar);
        var manRes = await client.RestoreAppAndPrivateDataAsync(serial, badManifestDir, restoreApk: false, "/system/bin/su");
        Assert.False(manRes.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, manRes.Error.Code);

        // 3. Traversal, absolute, cross-package, and symlink tar entries are rejected BEFORE upload/su
        var hostileCases = new (string Name, Action<TarWriter> Populate)[]
        {
            ("traversal", w => w.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "../etc/hosts") { DataStream = new MemoryStream([1]) })),
            ("absolute", w => w.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "/data/local/tmp/x") { DataStream = new MemoryStream([1]) })),
            ("cross-pkg", w => w.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "com.other.app/secret") { DataStream = new MemoryStream([1]) })),
            ("symlink", w => w.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "com.example.app/link") { LinkName = "/etc/passwd" })),
        };

        foreach (var (caseName, populate) in hostileCases)
        {
            var caseDir = Path.Combine(_tempDir, "hostile-" + caseName);
            Directory.CreateDirectory(caseDir);
            var tarPath = Path.Combine(caseDir, "data.tar");
            await WriteTestTarAsync(tarPath, populate);
            await WriteRootManifestAsync(caseDir, "com.example.app", "data.tar", tarPath);

            var beforeSend = sync.SendCalls;
            var res = await client.RestoreAppAndPrivateDataAsync(serial, caseDir, restoreApk: false, "/system/bin/su");
            Assert.False(res.IsSuccess, $"Hostile tar '{caseName}' should be blocked.");
            Assert.Equal(ErrorCode.ValidationFailed, res.Error.Code);
            Assert.Equal(beforeSend, sync.SendCalls);
        }
    }

    [Fact]
    public async Task RootMaintenanceClient_ListRootDirectory_ParsesDeviceNodesAndBusyBoxDates()
    {
        var runner = new CapturingProcessRunner
        {
            StdOutOverride = string.Join('\n',
                "total 4",
                "crw-rw-rw- 1 root root 1, 3 2026-12-01 10:15 null",
                "-rw-r--r-- 1 root root 512 Dec  1 14:30 busybox.conf",
                "drwxr-xr-x 2 root shell 4096 2026-12-01 10:15 subdir"),
        };
        var client = new RootMaintenanceClient(
            new ReadyAdbRegistry(),
            runner,
            new StubSettingsService(),
            new NoOpSyncClient(),
            new NoOpPackageClient(),
            TimeProvider.System);

        var res = await client.ListRootDirectoryAsync(DeviceSerial.Create("ROOT01"), RemotePath.Create("/dev"), "/system/bin/su");
        Assert.True(res.IsSuccess);
        Assert.Equal(3, res.Value.Count);
        Assert.Contains(res.Value, e => e.Name == "null" && e.Size == 0);
        Assert.Contains(res.Value, e => e.Name == "busybox.conf" && e.Size == 512 && e.ModifiedAt.HasValue);
        Assert.Contains(res.Value, e => e.Name == "subdir" && e.IsDirectory);
    }

    [Fact]
    public async Task AdbDiagnosticsClient_CapturePerfettoTraceAsync_UsesAllowlistedArgsAndAlwaysCleansUpRemoteFile()
    {
        var invocations = new List<IReadOnlyList<string>>();
        var outPath = Path.Combine(_tempDir, "out.perfetto-trace");
        var runner = new CapturingProcessRunner
        {
            Handler = req =>
            {
                invocations.Add([.. req.Arguments]);
                if (req.Arguments.Contains("pull", StringComparer.Ordinal))
                {
                    File.WriteAllBytes(outPath, [1, 2, 3, 4, 5, 6]);
                }

                return new ProcessResult { ExitCode = 0, Duration = TimeSpan.FromMilliseconds(2) };
            },
        };

        var diagClient = new AdbDiagnosticsClient(new ReadyAdbRegistry(), runner, new StubSettingsService());
        var ok = await diagClient.CapturePerfettoTraceAsync(
            DeviceSerial.Create("PERF01"),
            PerfettoTracePreset.UiRendering,
            durationSeconds: 99, // clamped to 30
            bufferSizeMb: 2,     // clamped to 4
            outPath);

        Assert.True(ok.IsSuccess);
        Assert.Equal(30, ok.Value.DurationSeconds);
        Assert.Equal(4, ok.Value.BufferSizeMb);
        Assert.Equal(6L, ok.Value.FileSizeBytes);
        Assert.Contains(invocations, args => args.Contains("perfetto") && args.Contains("30s") && args.Contains("4mb") && args.Contains("gfx"));
        Assert.Contains(invocations, args => args.Contains("rm") && args.Contains("-f") && args.Any(a => a.StartsWith("/data/misc/perfetto-traces/droidforge_", StringComparison.Ordinal)));

        // Even when perfetto fails, remote cleanup rm -f still runs in finally
        invocations.Clear();
        var failingRunner = new CapturingProcessRunner
        {
            Handler = req =>
            {
                invocations.Add([.. req.Arguments]);
                return new ProcessResult
                {
                    ExitCode = req.Arguments.Contains("perfetto") ? 1 : 0,
                    StandardError = "selinux denied",
                    Duration = TimeSpan.FromMilliseconds(2),
                };
            },
        };
        var failClient = new AdbDiagnosticsClient(new ReadyAdbRegistry(), failingRunner, new StubSettingsService());
        var failRes = await failClient.CapturePerfettoTraceAsync(DeviceSerial.Create("PERF01"), PerfettoTracePreset.CpuScheduling, 10, 16, outPath);
        Assert.False(failRes.IsSuccess);
        Assert.Contains(invocations, args => args.Contains("rm") && args.Contains("-f"));
    }

    private static async Task WriteTestTarAsync(string tarPath, Action<TarWriter> populate)
    {
        await using var fs = new FileStream(tarPath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var writer = new TarWriter(fs, TarEntryFormat.Pax, leaveOpen: false);
        populate(writer);
    }

    private static async Task WriteRootManifestAsync(string dir, string packageName, string tarFileName, string actualTarPathForHash)
    {
        var tarBytes = await File.ReadAllBytesAsync(actualTarPathForHash);
        var hash = Convert.ToHexStringLower(SHA256.HashData(tarBytes));
        var json = JsonSerializer.Serialize(new
        {
            formatVersion = 1,
            deviceSerial = "ROOT01",
            packageName,
            sourceUid = 10250,
            createdAt = DateTimeOffset.UtcNow,
            dataTarFileName = tarFileName,
            dataTarSha256 = hash,
            totalBytes = tarBytes.LongLength,
        });
        await File.WriteAllTextAsync(Path.Combine(dir, "root-app-manifest.json"), json, Encoding.UTF8);
    }

    private sealed class ReadyAdbRegistry : IToolRegistry
    {
        public event EventHandler? ToolsChanged { add { } remove { } }
        public ToolInfo Get(ToolKind kind) => new()
        {
            Kind = kind,
            Status = ToolStatus.Available,
            Path = OperatingSystem.IsWindows() ? @"C:\tools\adb.exe" : "/usr/bin/adb",
            Version = "35.0.2",
        };
        public Task<IReadOnlyList<ToolInfo>> DetectAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ToolInfo>>([Get(ToolKind.Adb)]);
    }

    private sealed class NoOpSyncClient : IAdbSyncClient
    {
        public int SendCalls { get; private set; }
        public Task<Result<AdbSyncCapabilities>> GetCapabilitiesAsync(DeviceSerial serial, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<AdbSyncEntry>>> ListDirectoryAsync(DeviceSerial serial, RemotePath path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<AdbSyncEntry>> StatAsync(DeviceSerial serial, RemotePath path, bool followSymlinks = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<long>> ReceiveFileAsync(DeviceSerial serial, RemotePath remoteSource, Stream localDestination, long? expectedTotalBytes = null, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<long>> SendFileAsync(DeviceSerial serial, Stream localSource, long? totalBytes, RemotePath remoteDestination, uint unixMode = 0x81A4, DateTimeOffset? modifiedAt = null, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            SendCalls++;
            return Task.FromResult(Result<long>.Success(totalBytes ?? 0));
        }
    }

    private sealed class NoOpPackageClient : IAdbPackageClient
    {
        public Task<Result<IReadOnlyList<AndroidPackageSummary>>> ListPackagesAsync(DeviceSerial serial, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<AndroidPackageDetails>> GetPackageDetailsAsync(DeviceSerial serial, AndroidPackageName packageName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<string>> InstallApkAsync(DeviceSerial serial, string localApkPath, ApkInstallOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<string>> InstallSplitApksAsync(DeviceSerial serial, IReadOnlyList<string> localApkPaths, ApkInstallOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result> UninstallPackageAsync(DeviceSerial serial, AndroidPackageName packageName, bool keepData = false, bool forCurrentUserOnly = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result> SetPackageEnabledAsync(DeviceSerial serial, AndroidPackageName packageName, bool enabled, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result> ForceStopPackageAsync(DeviceSerial serial, AndroidPackageName packageName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
