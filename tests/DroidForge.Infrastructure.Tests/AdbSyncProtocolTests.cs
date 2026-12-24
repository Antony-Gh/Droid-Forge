using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using DroidForge.Infrastructure.Adb.Sync;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DroidForge.Infrastructure.Tests;

public sealed class AdbSyncProtocolTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    [Fact]
    public void DecodeStatV2_MatchesExact68ByteAospFieldOffsetsIncluding64BitSizeAndTimestamps()
    {
        // Construct exact 68-byte AOSP sync_stat_v2 payload (immediately following 4-byte STA2/LST2/DNT2 ID):
        // offset 0:  error (u32) = 0
        // offset 4:  dev   (u64) = 0x1122334455667788
        // offset 12: ino   (u64) = 0x0102030405060708
        // offset 20: mode  (u32) = 0x81A4 (regular file 0100644)
        // offset 24: nlink (u32) = 3
        // offset 28: uid   (u32) = 10245
        // offset 32: gid   (u32) = 1023
        // offset 36: size  (u64) = 5_368_709_120 (5 GiB > uint32.MaxValue)
        // offset 44: atime (i64) = 1_700_000_001
        // offset 52: mtime (i64) = 1_700_000_002
        // offset 60: ctime (i64) = 1_700_000_003
        var payload = new byte[AdbSyncProtocol.StatV2PayloadSize];
        Assert.Equal(68, payload.Length);

        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0, 4), 0u);
        BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(4, 8), 0x1122334455667788UL);
        BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(12, 8), 0x0102030405060708UL);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(20, 4), 0x81A4u);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(24, 4), 3u);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(28, 4), 10245u);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(32, 4), 1023u);
        BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(36, 8), 5_368_709_120UL);
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(44, 8), 1_700_000_001L);
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(52, 8), 1_700_000_002L);
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(60, 8), 1_700_000_003L);

        var entry = AdbSyncProtocol.DecodeStatV2(payload, "archive.tar", "/storage/emulated/0/archive.tar");

        Assert.True(entry.IsProtocolV2);
        Assert.True(entry.Exists);
        Assert.True(entry.IsRegularFile);
        Assert.Equal(0u, entry.Errno);
        Assert.Equal(0x1122334455667788UL, entry.DeviceId);
        Assert.Equal(0x0102030405060708UL, entry.Inode);
        Assert.Equal(0x81A4u, entry.Mode);
        Assert.Equal(3u, entry.LinkCount);
        Assert.Equal(10245u, entry.Uid);
        Assert.Equal(1023u, entry.Gid);
        Assert.Equal(5_368_709_120L, entry.Size);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_700_000_001L), entry.AccessedAt);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_700_000_002L), entry.ModifiedAt);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_700_000_003L), entry.CreatedAt);
    }

    [Fact]
    public async Task FeatureNegotiation_IntersectsServerAndDeviceFeatures_AndFallsBackToV1WhenUnsupported()
    {
        // Case 1: Server supports stat_v2+ls_v2, device supports stat_v2 ONLY (no ls_v2) -> intersection must disable ls_v2!
        var factory = new ScriptedAdbSocketFactory(
            serverFeatures: "shell_v2,stat_v2,ls_v2,sendrecv_v2",
            deviceFeaturesBySerial: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["DEV_PARTIAL"] = "shell_v2,stat_v2",
                ["DEV_V1"] = "shell_v2,cmd",
            },
            syncHandler: null);

        var client = CreateClient(factory);

        var partialCaps = await client.GetCapabilitiesAsync(DeviceSerial.Create("DEV_PARTIAL"));
        Assert.True(partialCaps.IsSuccess);
        Assert.True(partialCaps.Value.SupportsStatV2);
        Assert.False(partialCaps.Value.SupportsListV2);
        Assert.False(partialCaps.Value.SupportsSendRecvV2);

        var v1Caps = await client.GetCapabilitiesAsync(DeviceSerial.Create("DEV_V1"));
        Assert.True(v1Caps.IsSuccess);
        Assert.False(v1Caps.Value.SupportsStatV2);
        Assert.False(v1Caps.Value.SupportsListV2);

        // Case 2: Legacy ADB server failing host:features -> degrades gracefully to V1Only.
        var legacyFactory = new ScriptedAdbSocketFactory(
            serverFeatures: null, // signals FAIL on host:features
            deviceFeaturesBySerial: new Dictionary<string, string>(StringComparer.Ordinal),
            syncHandler: null);
        var legacyClient = CreateClient(legacyFactory);

        var legacyCaps = await legacyClient.GetCapabilitiesAsync(DeviceSerial.Create("DEV_LEGACY"));
        Assert.True(legacyCaps.IsSuccess);
        Assert.Equal(AdbSyncCapabilities.V1Only, legacyCaps.Value);

        // Case 3: Reverse asymmetry — server lacks stat_v2/ls_v2 even though device advertises them -> intersection MUST be V1Only.
        var oldServerFactory = new ScriptedAdbSocketFactory(
            serverFeatures: "shell_v2,cmd",
            deviceFeaturesBySerial: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["DEV_MODERN"] = "shell_v2,stat_v2,ls_v2,sendrecv_v2",
            },
            syncHandler: null);
        var oldServerCaps = await CreateClient(oldServerFactory).GetCapabilitiesAsync(DeviceSerial.Create("DEV_MODERN"));
        Assert.True(oldServerCaps.IsSuccess);
        Assert.False(oldServerCaps.Value.SupportsStatV2);
        Assert.False(oldServerCaps.Value.SupportsListV2);
        Assert.False(oldServerCaps.Value.SupportsSendRecvV2);
    }

    [Fact]
    public async Task StatAndList_WorkOver1ByteFragmentedStreams_ForBothV2AndV1_WithEmptyDirsAndUnicodeNames()
    {
        var seenSyncCommands = new ConcurrentBag<string>();

        var factory = new ScriptedAdbSocketFactory(
            serverFeatures: "stat_v2,ls_v2",
            deviceFeaturesBySerial: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["DEV_V2"] = "stat_v2,ls_v2",
                ["DEV_V1"] = "shell_v2",
            },
            syncHandler: (serial, reqId, reqArg, _, resp) =>
            {
                seenSyncCommands.Add($"{serial}:{reqId}:{reqArg}");

                if (reqId is AdbSyncProtocol.IdStatV2 or AdbSyncProtocol.IdLstatV2)
                {
                    var mode = reqId == AdbSyncProtocol.IdStatV2 ? AdbSyncEntry.DirectoryMode | 0x1FFu : AdbSyncEntry.SymlinkMode | 0x1FFu;
                    WriteStatV2Response(resp, reqId, error: 0, mode: mode, size: 4096, mtime: 1_750_000_000L);
                }
                else if (reqId == AdbSyncProtocol.IdStatV1)
                {
                    WriteStatV1Response(resp, mode: AdbSyncEntry.RegularFileMode | 0x1A4u, size: 12345, mtime: 1_750_000_100u);
                }
                else if (reqId == AdbSyncProtocol.IdListV2)
                {
                    if (reqArg == "/storage/emulated/0/Empty")
                    {
                        WriteDoneV2(resp);
                    }
                    else
                    {
                        WriteDentV2(resp, ".", AdbSyncEntry.DirectoryMode | 0x1EDu, 4096, 1_750_000_000L);
                        WriteDentV2(resp, "..", AdbSyncEntry.DirectoryMode | 0x1EDu, 4096, 1_750_000_000L);
                        WriteDentV2(resp, "DCIM", AdbSyncEntry.DirectoryMode | 0x1FDu, 4096, 1_750_000_010L);
                        WriteDentV2(resp, "测试_🚀_café '26.txt", AdbSyncEntry.RegularFileMode | 0x1A4u, 9876543210L, 1_750_000_020L);
                        WriteDoneV2(resp);
                    }
                }
                else if (reqId == AdbSyncProtocol.IdListV1)
                {
                    WriteDentV1(resp, ".", AdbSyncEntry.DirectoryMode | 0x1EDu, 0, 1_750_000_000u);
                    WriteDentV1(resp, "..", AdbSyncEntry.DirectoryMode | 0x1EDu, 0, 1_750_000_000u);
                    WriteDentV1(resp, "legacy_doc.pdf", AdbSyncEntry.RegularFileMode | 0x1A4u, 654321u, 1_750_000_050u);
                    WriteDoneV1(resp);
                }
            },
            maxReadChunkBytes: 1); // Force 1-byte TCP fragmentation on EVERY read!

        var client = CreateClient(factory);
        var v2Serial = DeviceSerial.Create("DEV_V2");
        var v1Serial = DeviceSerial.Create("DEV_V1");

        // 1. STA2 (followSymlinks: true) vs LST2 (followSymlinks: false)
        var sta2 = await client.StatAsync(v2Serial, RemotePath.Create("/sdcard"), followSymlinks: true);
        Assert.True(sta2.IsSuccess);
        Assert.True(sta2.Value.IsProtocolV2);
        Assert.True(sta2.Value.IsDirectory);

        var lst2 = await client.StatAsync(v2Serial, RemotePath.Create("/sdcard"), followSymlinks: false);
        Assert.True(lst2.IsSuccess);
        Assert.True(lst2.Value.IsSymlink);

        // 2. V1 STAT automatic fallback
        var statV1 = await client.StatAsync(v1Serial, RemotePath.Create("/sdcard/a.bin"));
        Assert.True(statV1.IsSuccess);
        Assert.False(statV1.Value.IsProtocolV2);
        Assert.Equal(12345L, statV1.Value.Size);

        // 3. LIS2 with Unicode filename, 64-bit size, and '.'/'..' filtering
        var listV2 = await client.ListDirectoryAsync(v2Serial, RemotePath.Create("/storage/emulated/0"));
        Assert.True(listV2.IsSuccess);
        Assert.Equal(2, listV2.Value.Count);
        Assert.Contains(listV2.Value, e => e.Name == "DCIM" && e.IsDirectory && e.FullPath == "/storage/emulated/0/DCIM");
        Assert.Contains(listV2.Value, e => e.Name == "测试_🚀_café '26.txt" && e.IsRegularFile && e.Size == 9876543210L);

        // 4. Empty directory
        var empty = await client.ListDirectoryAsync(v2Serial, RemotePath.Create("/storage/emulated/0/Empty"));
        Assert.True(empty.IsSuccess);
        Assert.Empty(empty.Value);

        // 5. V1 LIST automatic fallback
        var listV1 = await client.ListDirectoryAsync(v1Serial, RemotePath.Create("/sdcard"));
        Assert.True(listV1.IsSuccess);
        var only = Assert.Single(listV1.Value);
        Assert.False(only.IsProtocolV2);
        Assert.Equal("legacy_doc.pdf", only.Name);
        Assert.Equal(654321L, only.Size);

        Assert.Contains("DEV_V2:STA2:/sdcard", seenSyncCommands);
        Assert.Contains("DEV_V2:LST2:/sdcard", seenSyncCommands);
        Assert.Contains("DEV_V1:STAT:/sdcard/a.bin", seenSyncCommands);
        Assert.Contains("DEV_V2:LIS2:/storage/emulated/0", seenSyncCommands);
        Assert.Contains("DEV_V1:LIST:/sdcard", seenSyncCommands);
    }

    [Fact]
    public async Task SendAndReceive_MultiChunkBinaryTransfer_PreservesExactSha256OverFragmentedStream()
    {
        // 192 KiB + 777 bytes -> forces 4 separate ADB Sync DATA packets (64K + 64K + 64K + 777)
        var originalBytes = new byte[192 * 1024 + 777];
        new Random(20261201).NextBytes(originalBytes);
        var expectedSha256 = Convert.ToHexString(SHA256.HashData(originalBytes));

        byte[]? uploadedBytes = null;
        var uploadedSpec = string.Empty;

        var factory = new ScriptedAdbSocketFactory(
            serverFeatures: "stat_v2,ls_v2",
            deviceFeaturesBySerial: new Dictionary<string, string>(StringComparer.Ordinal) { ["DEV_IO"] = "stat_v2,ls_v2" },
            syncHandler: (_, reqId, reqArg, reqBody, resp) =>
            {
                if (reqId == AdbSyncProtocol.IdSend)
                {
                    uploadedSpec = reqArg;
                    uploadedBytes = reqBody;
                    WriteOkayReply(resp);
                }
                else if (reqId == AdbSyncProtocol.IdRecv)
                {
                    Assert.NotNull(uploadedBytes);
                    WriteRecvStream(resp, uploadedBytes!, chunkSize: 32768);
                }
            },
            maxReadChunkBytes: 17); // Odd-sized TCP fragmentation

        var client = CreateClient(factory);
        var serial = DeviceSerial.Create("DEV_IO");
        var remote = RemotePath.Create("/storage/emulated/0/Download/payload.bin");

        var sendReports = new List<TransferProgress>();
        var sendProgress = new InlineProgress(p => sendReports.Add(p));
        using var uploadStream = new MemoryStream(originalBytes);
        var sendRes = await client.SendFileAsync(serial, uploadStream, originalBytes.Length, remote, progress: sendProgress);

        Assert.True(sendRes.IsSuccess);
        Assert.Equal(originalBytes.Length, sendRes.Value);
        Assert.Equal("/storage/emulated/0/Download/payload.bin,33188", uploadedSpec);
        Assert.NotNull(uploadedBytes);
        Assert.Equal(expectedSha256, Convert.ToHexString(SHA256.HashData(uploadedBytes!)));
        Assert.NotEmpty(sendReports);
        Assert.Equal(originalBytes.Length, sendReports[^1].BytesTransferred);

        var recvReports = new List<TransferProgress>();
        var recvProgress = new InlineProgress(p => recvReports.Add(p));
        using var downloadStream = new MemoryStream();
        var recvRes = await client.ReceiveFileAsync(serial, remote, downloadStream, originalBytes.Length, recvProgress);

        Assert.True(recvRes.IsSuccess);
        Assert.Equal(originalBytes.Length, recvRes.Value);
        Assert.Equal(expectedSha256, Convert.ToHexString(SHA256.HashData(downloadStream.ToArray())));
        Assert.NotEmpty(recvReports);
        Assert.Equal(originalBytes.Length, recvReports[^1].BytesTransferred);

        // Verify SEND fails cleanly if device closes stream after receiving all DATA + DONE before sending OKAY!
        var dropBeforeOkayFactory = new ScriptedAdbSocketFactory(
            serverFeatures: "stat_v2,ls_v2",
            deviceFeaturesBySerial: new Dictionary<string, string>(StringComparer.Ordinal) { ["DEV_IO"] = "stat_v2,ls_v2" },
            syncHandler: (_, _, _, _, _) => { /* intentionally write nothing -> EOF before OKAY */ });
        using var uploadDropStream = new MemoryStream(originalBytes);
        var dropRes = await CreateClient(dropBeforeOkayFactory).SendFileAsync(serial, uploadDropStream, originalBytes.Length, remote);
        Assert.False(dropRes.IsSuccess);
        Assert.Equal(ErrorCode.MalformedOutput, dropRes.Error.Code);
    }

    [Fact]
    public async Task ProtocolErrors_MalformedPacketsOversizedChunksTruncatedEofAndFailMessages_AreClassifiedSafely()
    {
        // 1. Invalid 4-byte packet ID
        var badIdFactory = new ScriptedAdbSocketFactory(
            "stat_v2,ls_v2",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["DEV"] = "stat_v2,ls_v2" },
            (_, _, _, _, resp) => resp.Write(Encoding.ASCII.GetBytes("XXXX0000")));
        var badIdRes = await CreateClient(badIdFactory).StatAsync(DeviceSerial.Create("DEV"), RemotePath.Create("/sdcard"));
        Assert.False(badIdRes.IsSuccess);
        Assert.Equal(ErrorCode.MalformedOutput, badIdRes.Error.Code);

        // 2. Oversized RECV DATA chunk (> 64 KiB) rejected before allocation/copy
        var oversizedFactory = new ScriptedAdbSocketFactory(
            "stat_v2,ls_v2",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["DEV"] = "stat_v2,ls_v2" },
            (_, _, _, _, resp) =>
            {
                resp.Write(Encoding.ASCII.GetBytes("DATA"));
                Span<byte> len = stackalloc byte[4];
                BinaryPrimitives.WriteUInt32LittleEndian(len, AdbSyncProtocol.MaxSyncDataChunkSize + 1);
                resp.Write(len);
            });
        using var sink = new MemoryStream();
        var oversizedRes = await CreateClient(oversizedFactory).ReceiveFileAsync(DeviceSerial.Create("DEV"), RemotePath.Create("/sdcard/a"), sink);
        Assert.False(oversizedRes.IsSuccess);
        Assert.Equal(ErrorCode.MalformedOutput, oversizedRes.Error.Code);
        Assert.Equal(0, sink.Length);

        // 3. Truncated EOF mid-68-byte STA2 packet
        var truncFactory = new ScriptedAdbSocketFactory(
            "stat_v2,ls_v2",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["DEV"] = "stat_v2,ls_v2" },
            (_, _, _, _, resp) =>
            {
                resp.Write(Encoding.ASCII.GetBytes("STA2"));
                resp.Write(new byte[20]); // truncated 48 bytes short!
            });
        var truncRes = await CreateClient(truncFactory).StatAsync(DeviceSerial.Create("DEV"), RemotePath.Create("/sdcard"), followSymlinks: true);
        Assert.False(truncRes.IsSuccess);
        Assert.Equal(ErrorCode.MalformedOutput, truncRes.Error.Code);

        // 4. Device FAIL packet -> PermissionDenied
        var permFactory = new ScriptedAdbSocketFactory(
            "stat_v2,ls_v2",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["DEV"] = "stat_v2,ls_v2" },
            (_, _, _, _, resp) => WriteSyncFail(resp, "Permission denied"));
        var permRes = await CreateClient(permFactory).ListDirectoryAsync(DeviceSerial.Create("DEV"), RemotePath.Create("/data/data"));
        Assert.False(permRes.IsSuccess);
        Assert.Equal(ErrorCode.PermissionDenied, permRes.Error.Code);
    }

    [Fact]
    public async Task CancellationAndIsolation_MalformedSessionOnDeviceA_NeverCorruptsDeviceB()
    {
        // 1. Mid-transfer cancellation aborts cleanly and disposes socket.
        var stalledFactory = new BlockingSocketFactory();
        using var cancelCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(120));
        var cancelRes = await CreateClient(stalledFactory).GetCapabilitiesAsync(DeviceSerial.Create("DEV_HANG"), cancelCts.Token);
        Assert.False(cancelRes.IsSuccess);
        Assert.Equal(ErrorCode.Cancelled, cancelRes.Error.Code);
        Assert.True(stalledFactory.DisposedCount >= 1);

        // 2. Concurrent multi-device isolation: Device A gets corrupt wire data while Device B completes intact!
        var payloadB = Encoding.UTF8.GetBytes("Device B intact payload ✓");
        var expectedShaB = Convert.ToHexString(SHA256.HashData(payloadB));

        var multiFactory = new ScriptedAdbSocketFactory(
            "stat_v2,ls_v2",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["DEV_A"] = "stat_v2,ls_v2",
                ["DEV_B"] = "stat_v2,ls_v2",
            },
            syncHandler: (serial, reqId, _, _, resp) =>
            {
                if (serial == "DEV_A")
                {
                    // Emit corrupt garbage ID and truncated payload for Device A.
                    resp.Write(Encoding.ASCII.GetBytes("NOPE"));
                    return;
                }

                if (reqId == AdbSyncProtocol.IdListV2)
                {
                    WriteDentV2(resp, "ok.txt", AdbSyncEntry.RegularFileMode | 0x1A4u, payloadB.Length, 1_750_000_000L);
                    WriteDoneV2(resp);
                }
                else if (reqId == AdbSyncProtocol.IdRecv)
                {
                    WriteRecvStream(resp, payloadB, chunkSize: 8);
                }
            },
            maxReadChunkBytes: 3);

        var client = CreateClient(multiFactory);
        using var outB = new MemoryStream();

        var taskA = client.ListDirectoryAsync(DeviceSerial.Create("DEV_A"), RemotePath.Create("/sdcard"));
        var taskBList = client.ListDirectoryAsync(DeviceSerial.Create("DEV_B"), RemotePath.Create("/sdcard"));
        var taskBRecv = client.ReceiveFileAsync(DeviceSerial.Create("DEV_B"), RemotePath.Create("/sdcard/ok.txt"), outB);

        var resA = await taskA;
        var resBList = await taskBList;
        var resBRecv = await taskBRecv;

        Assert.False(resA.IsSuccess);
        Assert.Equal(ErrorCode.MalformedOutput, resA.Error.Code);

        Assert.True(resBList.IsSuccess);
        Assert.Single(resBList.Value);
        Assert.True(resBRecv.IsSuccess);
        Assert.Equal(expectedShaB, Convert.ToHexString(SHA256.HashData(outB.ToArray())));
    }

    [Fact]
    public async Task LoopbackSocketFactory_CommunicatesOverRealLocalTcpListener()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            var req = new byte[16];
            await AdbSyncProtocol.ReadExactlyAsync(stream, req, CancellationToken.None);
            Assert.Equal("000Chost:version", Encoding.ASCII.GetString(req));

            // Reply OKAY + 0004 + "0029" (ADB protocol version 41 = 0x0029)
            await stream.WriteAsync(Encoding.ASCII.GetBytes("OKAY00040029"));
            await stream.FlushAsync();
        });

        var transport = new AdbDaemonTransport(new LoopbackAdbSocketFactory(port));
        var version = await transport.QueryServerVersionAsync();
        await serverTask;

        Assert.Equal("0029", version);
    }

    [Fact]
    public async Task SendAndReceive_PartialTransfersAndFinalFailReply_NeverReportSuccess()
    {
        var payload = new byte[4096];
        new Random(42).NextBytes(payload);
        var serial = DeviceSerial.Create("DEV");
        var remote = RemotePath.Create("/storage/emulated/0/Download/test.bin");

        // 1. SEND where device responds with FAIL after DONE ("No space left on device") -> MUST fail!
        var failSendFactory = new ScriptedAdbSocketFactory(
            "stat_v2,ls_v2",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["DEV"] = "stat_v2,ls_v2" },
            (_, reqId, _, _, resp) =>
            {
                if (reqId == AdbSyncProtocol.IdSend)
                {
                    WriteSyncFail(resp, "No space left on device");
                }
            });
        using (var src = new MemoryStream(payload))
        {
            var res = await CreateClient(failSendFactory).SendFileAsync(serial, src, payload.Length, remote);
            Assert.False(res.IsSuccess);
            Assert.Equal(ErrorCode.CommandFailed, res.Error.Code);
        }

        // 2. SEND where socket closes EOF before final OKAY/FAIL -> MUST fail with MalformedOutput!
        var eofSendFactory = new ScriptedAdbSocketFactory(
            "stat_v2,ls_v2",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["DEV"] = "stat_v2,ls_v2" },
            (_, _, _, _, _) => { /* write nothing -> EOF */ });
        using (var src = new MemoryStream(payload))
        {
            var res = await CreateClient(eofSendFactory).SendFileAsync(serial, src, payload.Length, remote);
            Assert.False(res.IsSuccess);
            Assert.Equal(ErrorCode.MalformedOutput, res.Error.Code);
        }

        // 3. RECV where stream terminates mid-transfer (emits one DATA chunk then EOF without DONE) -> MUST fail!
        var partialRecvFactory = new ScriptedAdbSocketFactory(
            "stat_v2,ls_v2",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["DEV"] = "stat_v2,ls_v2" },
            (_, reqId, _, _, resp) =>
            {
                if (reqId == AdbSyncProtocol.IdRecv)
                {
                    var hdr = new byte[8];
                    Encoding.ASCII.GetBytes("DATA", hdr.AsSpan(0, 4));
                    BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(4, 4), 1024u);
                    resp.Write(hdr);
                    resp.Write(payload, 0, 1024);
                    // Deliberately omit DONE packet -> EOF!
                }
            });
        using (var dst = new MemoryStream())
        {
            var res = await CreateClient(partialRecvFactory).ReceiveFileAsync(serial, remote, dst, payload.Length);
            Assert.False(res.IsSuccess);
            Assert.Equal(ErrorCode.MalformedOutput, res.Error.Code);
        }
    }

    [Fact]
    public async Task ListDirectoryWithMetadata_DistinguishesEmptyDirectoryWithDotEntriesFromZeroPacketEacces()
    {
        var serial = DeviceSerial.Create("DEV");

        // 1. LIS2 with "." and ".." only (genuinely empty POSIX directory) -> SawAnyRawEntry == true, Entries == [].
        var emptyWithDotsV2 = new ScriptedAdbSocketFactory(
            "stat_v2,ls_v2",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["DEV"] = "stat_v2,ls_v2" },
            (_, reqId, _, _, resp) =>
            {
                if (reqId == AdbSyncProtocol.IdListV2)
                {
                    WriteDentV2(resp, ".", AdbSyncEntry.DirectoryMode | 0x1EDu, 0, 1700000000L);
                    WriteDentV2(resp, "..", AdbSyncEntry.DirectoryMode | 0x1EDu, 0, 1700000000L);
                    WriteDoneV2(resp);
                }
            });
        var emptyV2Res = await CreateClient(emptyWithDotsV2)
            .ListDirectoryWithMetadataAsync(serial, RemotePath.Create("/data/local/tmp/empty"));
        Assert.True(emptyV2Res.IsSuccess);
        Assert.Empty(emptyV2Res.Value.Entries);
        Assert.True(emptyV2Res.Value.SawAnyRawEntry);

        // 2. LIS2 returning immediate DONE with zero DNT2 packets (AOSP adbd EACCES/SELinux) -> SawAnyRawEntry == false.
        var silentDenyV2 = new ScriptedAdbSocketFactory(
            "stat_v2,ls_v2",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["DEV"] = "stat_v2,ls_v2" },
            (_, reqId, _, _, resp) =>
            {
                if (reqId == AdbSyncProtocol.IdListV2)
                {
                    WriteDoneV2(resp);
                }
            });
        var denyV2Res = await CreateClient(silentDenyV2)
            .ListDirectoryWithMetadataAsync(serial, RemotePath.Create("/data/system"));
        Assert.True(denyV2Res.IsSuccess);
        Assert.Empty(denyV2Res.Value.Entries);
        Assert.False(denyV2Res.Value.SawAnyRawEntry);

        // 3. v1 LIST returning immediate DONE with zero DENT packets -> SawAnyRawEntry == false.
        var silentDenyV1 = new ScriptedAdbSocketFactory(
            "shell_v2",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["DEV"] = "shell_v2" },
            (_, reqId, _, _, resp) =>
            {
                if (reqId == AdbSyncProtocol.IdListV1)
                {
                    WriteDoneV1(resp);
                }
            });
        var denyV1Res = await CreateClient(silentDenyV1)
            .ListDirectoryWithMetadataAsync(serial, RemotePath.Create("/data/system"));
        Assert.True(denyV1Res.IsSuccess);
        Assert.Empty(denyV1Res.Value.Entries);
        Assert.False(denyV1Res.Value.SawAnyRawEntry);
    }

    [Fact]
    public async Task GetCapabilitiesAsync_CachesSuccessfulResult_AndEvictsCacheOnSyncError()
    {
        var hostFeatureQueryCount = 0;
        var shouldFailStat = false;
        var factory = new TrackingCapabilityFactory(
            onHostFeatures: () => Interlocked.Increment(ref hostFeatureQueryCount),
            shouldFailStat: () => shouldFailStat);

        var client = CreateClient(factory);
        var serial = DeviceSerial.Create("DEV_CACHE");

        var first = await client.StatAsync(serial, RemotePath.Create("/sdcard/test.txt"));
        var second = await client.StatAsync(serial, RemotePath.Create("/sdcard/test2.txt"));
        Assert.True(first.IsSuccess);
        Assert.True(second.IsSuccess);
        Assert.Equal(1, hostFeatureQueryCount);

        // Simulate transport failure during StatAsync -> should evict cached capabilities.
        shouldFailStat = true;
        var failedStat = await client.StatAsync(serial, RemotePath.Create("/sdcard/test.txt"));
        Assert.False(failedStat.IsSuccess);

        shouldFailStat = false;
        var third = await client.StatAsync(serial, RemotePath.Create("/sdcard/test3.txt"));
        Assert.True(third.IsSuccess);
        Assert.Equal(2, hostFeatureQueryCount);
    }

    private sealed class TrackingCapabilityFactory(
        Action onHostFeatures,
        Func<bool> shouldFailStat) : IAdbSocketFactory
    {
        public Task<IAdbStreamConnection> ConnectAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IAdbStreamConnection>(new Conn(onHostFeatures, shouldFailStat));

        private sealed class Conn(Action onHostFeatures, Func<bool> shouldFailStat) : IAdbStreamConnection
        {
            private readonly InnerStream _stream = new(onHostFeatures, shouldFailStat);
            public Stream Stream => _stream;
            public void Dispose() => _stream.Dispose();
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }

        private sealed class InnerStream(Action onHostFeatures, Func<bool> shouldFailStat) : Stream
        {
            private readonly MemoryStream _in = new();
            private readonly MemoryStream _out = new();
            private long _readPos;
            private bool _sync;

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => 0;
            public override long Position { get => 0; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override int Read(byte[] b, int o, int c) => ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
            public override void Write(byte[] b, int o, int c) => WriteAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                var avail = (int)(_out.Length - _readPos);
                if (avail <= 0)
                {
                    return ValueTask.FromResult(0);
                }

                var toRead = Math.Min(avail, buffer.Length);
                _out.Position = _readPos;
                var read = _out.Read(buffer.Span[..toRead]);
                _readPos += read;
                return ValueTask.FromResult(read);
            }

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                _in.Position = _in.Length;
                _in.Write(buffer.Span);

                var bytes = _in.ToArray();
                var consumed = 0;
                while (consumed < bytes.Length)
                {
                    if (!_sync)
                    {
                        if (bytes.Length - consumed < 4) break;
                        var len = Convert.ToInt32(Encoding.ASCII.GetString(bytes, consumed, 4), 16);
                        if (bytes.Length - consumed < 4 + len) break;
                        var cmd = Utf8NoBom.GetString(bytes, consumed + 4, len);
                        consumed += 4 + len;

                        _out.Position = _out.Length;
                        if (cmd == "host:host-features")
                        {
                            onHostFeatures();
                            var p = Utf8NoBom.GetBytes("stat_v2,ls_v2");
                            _out.Write(Encoding.ASCII.GetBytes("OKAY"));
                            _out.Write(Encoding.ASCII.GetBytes(p.Length.ToString("X4")));
                            _out.Write(p);
                        }
                        else if (cmd.StartsWith("host-serial:", StringComparison.Ordinal))
                        {
                            var p = Utf8NoBom.GetBytes("stat_v2,ls_v2");
                            _out.Write(Encoding.ASCII.GetBytes("OKAY"));
                            _out.Write(Encoding.ASCII.GetBytes(p.Length.ToString("X4")));
                            _out.Write(p);
                        }
                        else if (cmd == "sync:")
                        {
                            _sync = true;
                            _out.Write(Encoding.ASCII.GetBytes("OKAY"));
                        }
                        else
                        {
                            _out.Write(Encoding.ASCII.GetBytes("OKAY"));
                        }
                    }
                    else
                    {
                        if (bytes.Length - consumed < 8) break;
                        var id = Encoding.ASCII.GetString(bytes, consumed, 4);
                        var argLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(consumed + 4, 4));
                        if (bytes.Length - consumed < 8 + argLen) break;
                        consumed += 8 + argLen;
                        if (id == AdbSyncProtocol.IdQuit) continue;
                        if (shouldFailStat())
                        {
                            throw new IOException("Simulated sync disconnect");
                        }

                        _out.Position = _out.Length;
                        WriteStatV2Response(_out, id, 0, AdbSyncEntry.RegularFileMode | 0x1A4u, 10, 100);
                    }
                }

                if (consumed > 0)
                {
                    var rem = bytes.Length - consumed;
                    _in.SetLength(0);
                    if (rem > 0) _in.Write(bytes, consumed, rem);
                }

                return ValueTask.CompletedTask;
            }
        }
    }

    private static AdbSyncClient CreateClient(IAdbSocketFactory factory)
    {
        var transport = new AdbDaemonTransport(factory);
        return new AdbSyncClient(transport, new TestSettingsService(), NullLogger<AdbSyncClient>.Instance);
    }

    private static void WriteStatV1Response(Stream s, uint mode, uint size, uint mtime)
    {
        var buf = new byte[16];
        Encoding.ASCII.GetBytes("STAT", buf.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), mode);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), size);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12, 4), mtime);
        s.Write(buf);
    }

    private static void WriteStatV2Response(Stream s, string id, uint error, uint mode, ulong size, long mtime)
    {
        var buf = new byte[72];
        Encoding.ASCII.GetBytes(id, buf.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4 + AdbSyncProtocol.StatV2OffsetError, 4), error);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4 + AdbSyncProtocol.StatV2OffsetMode, 4), mode);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(4 + AdbSyncProtocol.StatV2OffsetSize, 8), size);
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(4 + AdbSyncProtocol.StatV2OffsetMtime, 8), mtime);
        s.Write(buf);
    }

    private static void WriteDentV1(Stream s, string name, uint mode, uint size, uint mtime)
    {
        var nameBytes = Utf8NoBom.GetBytes(name);
        var hdr = new byte[20];
        Encoding.ASCII.GetBytes("DENT", hdr.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(4, 4), mode);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(8, 4), size);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(12, 4), mtime);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(16, 4), (uint)nameBytes.Length);
        s.Write(hdr);
        s.Write(nameBytes);
    }

    private static void WriteDoneV1(Stream s)
    {
        var buf = new byte[20];
        Encoding.ASCII.GetBytes("DONE", buf.AsSpan(0, 4));
        s.Write(buf);
    }

    private static void WriteDentV2(Stream s, string name, uint mode, long size, long mtime)
    {
        var nameBytes = Utf8NoBom.GetBytes(name);
        var hdr = new byte[76];
        Encoding.ASCII.GetBytes("DNT2", hdr.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(4 + AdbSyncProtocol.StatV2OffsetMode, 4), mode);
        BinaryPrimitives.WriteUInt64LittleEndian(hdr.AsSpan(4 + AdbSyncProtocol.StatV2OffsetSize, 8), (ulong)size);
        BinaryPrimitives.WriteInt64LittleEndian(hdr.AsSpan(4 + AdbSyncProtocol.StatV2OffsetMtime, 8), mtime);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(4 + AdbSyncProtocol.StatV2PayloadSize, 4), (uint)nameBytes.Length);
        s.Write(hdr);
        s.Write(nameBytes);
    }

    private static void WriteDoneV2(Stream s)
    {
        var buf = new byte[76];
        Encoding.ASCII.GetBytes("DONE", buf.AsSpan(0, 4));
        s.Write(buf);
    }

    private static void WriteOkayReply(Stream s)
    {
        var buf = new byte[8];
        Encoding.ASCII.GetBytes("OKAY", buf.AsSpan(0, 4));
        s.Write(buf);
    }

    private static void WriteRecvStream(Stream s, byte[] data, int chunkSize)
    {
        var offset = 0;
        var hdr = new byte[8];
        Encoding.ASCII.GetBytes("DATA", hdr.AsSpan(0, 4));
        while (offset < data.Length)
        {
            var len = Math.Min(chunkSize, data.Length - offset);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(4, 4), (uint)len);
            s.Write(hdr);
            s.Write(data, offset, len);
            offset += len;
        }

        var done = new byte[8];
        Encoding.ASCII.GetBytes("DONE", done.AsSpan(0, 4));
        s.Write(done);
    }

    private static void WriteSyncFail(Stream s, string message)
    {
        var msgBytes = Utf8NoBom.GetBytes(message);
        var hdr = new byte[8];
        Encoding.ASCII.GetBytes("FAIL", hdr.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(4, 4), (uint)msgBytes.Length);
        s.Write(hdr);
        s.Write(msgBytes);
    }

    private sealed class InlineProgress(Action<TransferProgress> onReport) : IProgress<TransferProgress>
    {
        public void Report(TransferProgress value) => onReport(value);
    }

    private sealed class TestSettingsService : ISettingsService
    {
        public AppSettings Current { get; } = new() { CommandTimeoutSeconds = 5 };
        public event EventHandler<AppSettings>? SettingsChanged { add { } remove { } }
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<Result> UpdateAsync(AppSettings updated, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
    }

    private sealed class BlockingSocketFactory : IAdbSocketFactory
    {
        private int _disposed;
        public int DisposedCount => Volatile.Read(ref _disposed);

        public Task<IAdbStreamConnection> ConnectAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IAdbStreamConnection>(new BlockingConn(this));

        private sealed class BlockingConn(BlockingSocketFactory owner) : IAdbStreamConnection
        {
            public Stream Stream { get; } = new BlockingReadStream();
            public void Dispose() => Interlocked.Increment(ref owner._disposed);
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }

        private sealed class BlockingReadStream : Stream
        {
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => 0;
            public override long Position { get => 0; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                return 0;
            }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) { }
            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// In-memory stateful ADB daemon + sync server emulator supporting arbitrary read fragmentation (down to 1 byte).
    /// </summary>
    private sealed class ScriptedAdbSocketFactory(
        string? serverFeatures,
        Dictionary<string, string> deviceFeaturesBySerial,
        Action<string, string, string, byte[], Stream>? syncHandler,
        int maxReadChunkBytes = int.MaxValue) : IAdbSocketFactory
    {
        public Task<IAdbStreamConnection> ConnectAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IAdbStreamConnection>(new ScriptedConnection(serverFeatures, deviceFeaturesBySerial, syncHandler, maxReadChunkBytes));

        private sealed class ScriptedConnection(
            string? serverFeatures,
            Dictionary<string, string> deviceFeaturesBySerial,
            Action<string, string, string, byte[], Stream>? syncHandler,
            int maxReadChunkBytes) : IAdbStreamConnection
        {
            private readonly ScriptedAdbStream _stream = new(serverFeatures, deviceFeaturesBySerial, syncHandler, maxReadChunkBytes);
            public Stream Stream => _stream;
            public void Dispose() => _stream.Dispose();
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }

        private sealed class ScriptedAdbStream(
            string? serverFeatures,
            Dictionary<string, string> deviceFeaturesBySerial,
            Action<string, string, string, byte[], Stream>? syncHandler,
            int maxReadChunkBytes) : Stream
        {
            private readonly MemoryStream _inBuf = new();
            private readonly MemoryStream _outBuf = new();
            private long _outReadPos;
            private bool _inSyncMode;
            private string _selectedSerial = string.Empty;
            private bool _inSendUpload;
            private string _sendArg = string.Empty;
            private readonly MemoryStream _sendData = new();

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => 0;
            public override long Position { get => 0; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();

            public override int Read(byte[] buffer, int offset, int count) =>
                ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var available = (int)(_outBuf.Length - _outReadPos);
                if (available <= 0)
                {
                    return ValueTask.FromResult(0);
                }

                var toRead = Math.Min(Math.Min(buffer.Length, available), maxReadChunkBytes);
                _outBuf.Position = _outReadPos;
                var read = _outBuf.Read(buffer.Span[..toRead]);
                _outReadPos += read;
                return ValueTask.FromResult(read);
            }

            public override void Write(byte[] buffer, int offset, int count) =>
                WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _inBuf.Position = _inBuf.Length;
                _inBuf.Write(buffer.Span);
                ProcessBufferedClientData();
                return ValueTask.CompletedTask;
            }

            private void ProcessBufferedClientData()
            {
                var bytes = _inBuf.ToArray();
                var consumed = 0;

                while (consumed < bytes.Length)
                {
                    if (!_inSyncMode)
                    {
                        if (bytes.Length - consumed < 4)
                        {
                            break;
                        }

                        var lenHex = Encoding.ASCII.GetString(bytes, consumed, 4);
                        var len = Convert.ToInt32(lenHex, 16);
                        if (bytes.Length - consumed < 4 + len)
                        {
                            break;
                        }

                        var cmd = Utf8NoBom.GetString(bytes, consumed + 4, len);
                        consumed += 4 + len;
                        HandleHostCommand(cmd);
                    }
                    else if (_inSendUpload)
                    {
                        if (bytes.Length - consumed < 8)
                        {
                            break;
                        }

                        var id = Encoding.ASCII.GetString(bytes, consumed, 4);
                        var val = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(consumed + 4, 4));
                        if (id == AdbSyncProtocol.IdData)
                        {
                            if (bytes.Length - consumed < 8 + (int)val)
                            {
                                break;
                            }

                            _sendData.Write(bytes, consumed + 8, (int)val);
                            consumed += 8 + (int)val;
                        }
                        else if (id == AdbSyncProtocol.IdDone)
                        {
                            consumed += 8;
                            _inSendUpload = false;
                            _outBuf.Position = _outBuf.Length;
                            syncHandler?.Invoke(_selectedSerial, AdbSyncProtocol.IdSend, _sendArg, _sendData.ToArray(), _outBuf);
                            _sendData.SetLength(0);
                        }
                        else
                        {
                            throw new InvalidOperationException($"Unexpected packet during SEND: {id}");
                        }
                    }
                    else
                    {
                        if (bytes.Length - consumed < 8)
                        {
                            break;
                        }

                        var id = Encoding.ASCII.GetString(bytes, consumed, 4);
                        var argLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(consumed + 4, 4));
                        if (bytes.Length - consumed < 8 + argLen)
                        {
                            break;
                        }

                        var arg = argLen > 0 ? Utf8NoBom.GetString(bytes, consumed + 8, argLen) : string.Empty;
                        consumed += 8 + argLen;

                        if (id == AdbSyncProtocol.IdQuit)
                        {
                            continue;
                        }

                        if (id == AdbSyncProtocol.IdSend)
                        {
                            _inSendUpload = true;
                            _sendArg = arg;
                            _sendData.SetLength(0);
                            continue;
                        }

                        _outBuf.Position = _outBuf.Length;
                        syncHandler?.Invoke(_selectedSerial, id, arg, [], _outBuf);
                    }
                }

                if (consumed > 0)
                {
                    var remaining = bytes.Length - consumed;
                    _inBuf.SetLength(0);
                    if (remaining > 0)
                    {
                        _inBuf.Write(bytes, consumed, remaining);
                    }
                }
            }

            private void HandleHostCommand(string cmd)
            {
                _outBuf.Position = _outBuf.Length;

                if (cmd == "host:host-features")
                {
                    if (serverFeatures is null)
                    {
                        WriteHostFail("unknown host service");
                    }
                    else
                    {
                        WriteHostOkayWithPayload(serverFeatures);
                    }

                    return;
                }

                if (cmd.StartsWith("host-serial:", StringComparison.Ordinal) && cmd.EndsWith(":features", StringComparison.Ordinal))
                {
                    var serial = cmd["host-serial:".Length..^":features".Length];
                    if (deviceFeaturesBySerial.TryGetValue(serial, out var feats))
                    {
                        WriteHostOkayWithPayload(feats);
                    }
                    else
                    {
                        WriteHostFail($"device '{serial}' not found");
                    }

                    return;
                }

                if (cmd.StartsWith("host:transport:", StringComparison.Ordinal))
                {
                    _selectedSerial = cmd["host:transport:".Length..];
                    _outBuf.Write(Encoding.ASCII.GetBytes("OKAY"));
                    return;
                }

                if (cmd == "sync:")
                {
                    _inSyncMode = true;
                    _outBuf.Write(Encoding.ASCII.GetBytes("OKAY"));
                    return;
                }

                WriteHostFail($"unsupported test command: {cmd}");
            }

            private void WriteHostOkayWithPayload(string payload)
            {
                var data = Utf8NoBom.GetBytes(payload);
                _outBuf.Write(Encoding.ASCII.GetBytes("OKAY"));
                _outBuf.Write(Encoding.ASCII.GetBytes(data.Length.ToString("X4")));
                _outBuf.Write(data);
            }

            private void WriteHostFail(string message)
            {
                var data = Utf8NoBom.GetBytes(message);
                _outBuf.Write(Encoding.ASCII.GetBytes("FAIL"));
                _outBuf.Write(Encoding.ASCII.GetBytes(data.Length.ToString("X4")));
                _outBuf.Write(data);
            }
        }
    }
}
