using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using DroidForge.Core.Models;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Infrastructure.Adb.Sync;

/// <summary>
/// Pure binary wire codec for the AOSP ADB Sync protocol (<c>packages/modules/adb/file_sync_protocol.h</c>).
/// Implements little-endian framing for <c>STAT</c>, <c>STA2</c>, <c>LST2</c>, <c>LIST</c> (<c>DENT</c>),
/// <c>LIS2</c> (<c>DNT2</c>), <c>SEND</c> (<c>DATA</c>/<c>DONE</c>), <c>RECV</c>, <c>FAIL</c>, and <c>QUIT</c>.
/// Completely decoupled from sockets, device registries, and UI.
/// </summary>
public static class AdbSyncProtocol
{
    // 4-byte ASCII protocol packet identifiers (little-endian uint32 equivalents in AOSP MKID macro).
    public const string IdStatV1 = "STAT";
    public const string IdStatV2 = "STA2";
    public const string IdLstatV2 = "LST2";
    public const string IdListV1 = "LIST";
    public const string IdListV2 = "LIS2";
    public const string IdDentV1 = "DENT";
    public const string IdDentV2 = "DNT2";
    public const string IdSend = "SEND";
    public const string IdRecv = "RECV";
    public const string IdData = "DATA";
    public const string IdDone = "DONE";
    public const string IdOkay = "OKAY";
    public const string IdFail = "FAIL";
    public const string IdQuit = "QUIT";

    /// <summary>Maximum payload bytes in a single ADB Sync <c>DATA</c> packet (<c>SYNC_DATA_MAX</c>).</summary>
    public const int MaxSyncDataChunkSize = 64 * 1024;

    /// <summary>AOSP <c>sync_stat_v1</c> payload size after the 4-byte ID: mode(4) + size(4) + mtime(4) = 12 bytes.</summary>
    public const int StatV1PayloadSize = 12;

    /// <summary>
    /// AOSP <c>sync_stat_v2</c> payload size after the 4-byte ID:
    /// error(4) + dev(8) + ino(8) + mode(4) + nlink(4) + uid(4) + gid(4) + size(8) + atime(8) + mtime(8) + ctime(8) = 68 bytes.
    /// </summary>
    public const int StatV2PayloadSize = 68;

    /// <summary>AOSP <c>sync_dent_v1</c> fixed header size after the 4-byte ID: mode(4) + size(4) + mtime(4) + namelen(4) = 16 bytes.</summary>
    public const int DentV1HeaderSize = 16;

    /// <summary>AOSP <c>sync_dent_v2</c> fixed header size after the 4-byte ID: stat_v2(68) + namelen(4) = 72 bytes.</summary>
    public const int DentV2HeaderSize = 72;

    // Exact byte offsets inside the 68-byte sync_stat_v2 payload (immediately following the 4-byte packet ID).
    public const int StatV2OffsetError = 0;   // uint32 (4 bytes)
    public const int StatV2OffsetDev = 4;     // uint64 (8 bytes)
    public const int StatV2OffsetIno = 12;    // uint64 (8 bytes)
    public const int StatV2OffsetMode = 20;   // uint32 (4 bytes)
    public const int StatV2OffsetNlink = 24;  // uint32 (4 bytes)
    public const int StatV2OffsetUid = 28;    // uint32 (4 bytes)
    public const int StatV2OffsetGid = 32;    // uint32 (4 bytes)
    public const int StatV2OffsetSize = 36;   // uint64 (8 bytes)
    public const int StatV2OffsetAtime = 44;  // int64  (8 bytes)
    public const int StatV2OffsetMtime = 52;  // int64  (8 bytes)
    public const int StatV2OffsetCtime = 60;  // int64  (8 bytes)

    /// <summary>Maximum UTF-8 filename length accepted in a single <c>DENT</c>/<c>DNT2</c> packet.</summary>
    public const int MaxEntryNameBytes = 4096;

    /// <summary>Maximum UTF-8 error message length accepted in a <c>FAIL</c> packet.</summary>
    public const int MaxFailMessageBytes = 4096;

    /// <summary>Hard upper bound on entries returned by a single directory listing to prevent unbounded memory growth.</summary>
    public const int MaxDirectoryEntries = 200_000;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly TimeSpan ProgressReportInterval = TimeSpan.FromMilliseconds(75);

    /// <summary>Executes ADB Sync v1 <c>STAT</c>.</summary>
    public static async Task<AdbSyncEntry> StatV1Async(
        Stream stream,
        RemotePath path,
        CancellationToken cancellationToken = default)
    {
        await WriteRequestAsync(stream, IdStatV1, path.Value, cancellationToken).ConfigureAwait(false);

        var id = await ReadPacketIdAsync(stream, cancellationToken).ConfigureAwait(false);
        if (id == IdFail)
        {
            throw new AdbDaemonFailureException(await ReadFailMessageAsync(stream, cancellationToken).ConfigureAwait(false));
        }

        if (id != IdStatV1)
        {
            throw new AdbSyncProtocolException($"Expected '{IdStatV1}' response for v1 stat, received '{SanitizeId(id)}'.");
        }

        var payload = new byte[StatV1PayloadSize];
        await ReadExactlyAsync(stream, payload, cancellationToken).ConfigureAwait(false);
        return DecodeStatV1(payload, path.FileName, path.Value);
    }

    /// <summary>Executes ADB Sync v2 <c>STA2</c> (follows symlinks) or <c>LST2</c> (lstat).</summary>
    public static async Task<AdbSyncEntry> StatV2Async(
        Stream stream,
        RemotePath path,
        bool followSymlinks,
        CancellationToken cancellationToken = default)
    {
        var reqId = followSymlinks ? IdStatV2 : IdLstatV2;
        await WriteRequestAsync(stream, reqId, path.Value, cancellationToken).ConfigureAwait(false);

        var id = await ReadPacketIdAsync(stream, cancellationToken).ConfigureAwait(false);
        if (id == IdFail)
        {
            throw new AdbDaemonFailureException(await ReadFailMessageAsync(stream, cancellationToken).ConfigureAwait(false));
        }

        if (id != reqId)
        {
            throw new AdbSyncProtocolException($"Expected '{reqId}' response for v2 stat, received '{SanitizeId(id)}'.");
        }

        var payload = new byte[StatV2PayloadSize];
        await ReadExactlyAsync(stream, payload, cancellationToken).ConfigureAwait(false);
        return DecodeStatV2(payload, path.FileName, path.Value);
    }

    /// <summary>Executes ADB Sync v1 <c>LIST</c>, reading <c>DENT</c> packets until <c>DONE</c>.</summary>
    public static async Task<IReadOnlyList<AdbSyncEntry>> ListV1Async(
        Stream stream,
        RemotePath directoryPath,
        CancellationToken cancellationToken = default) =>
        (await ListV1WithMetadataAsync(stream, directoryPath, cancellationToken).ConfigureAwait(false)).Entries;

    /// <summary>
    /// Executes ADB Sync v1 <c>LIST</c>, preserving whether any raw <c>DENT</c> packet (including <c>.</c> or <c>..</c>)
    /// arrived prior to <c>DONE</c>.
    /// </summary>
    public static async Task<AdbSyncDirectoryListing> ListV1WithMetadataAsync(
        Stream stream,
        RemotePath directoryPath,
        CancellationToken cancellationToken = default)
    {
        await WriteRequestAsync(stream, IdListV1, directoryPath.Value, cancellationToken).ConfigureAwait(false);

        var entries = new List<AdbSyncEntry>();
        var header = new byte[DentV1HeaderSize];
        var sawAnyRawEntry = false;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = await ReadPacketIdAsync(stream, cancellationToken).ConfigureAwait(false);

            if (id == IdDone)
            {
                await ReadExactlyAsync(stream, header, cancellationToken).ConfigureAwait(false);
                break;
            }

            if (id == IdFail)
            {
                throw new AdbDaemonFailureException(await ReadFailMessageAsync(stream, cancellationToken).ConfigureAwait(false));
            }

            if (id != IdDentV1)
            {
                throw new AdbSyncProtocolException($"Unexpected packet '{SanitizeId(id)}' during v1 LIST; expected DENT or DONE.");
            }

            await ReadExactlyAsync(stream, header, cancellationToken).ConfigureAwait(false);
            var nameLen = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12, 4));
            if (nameLen == 0 || nameLen > MaxEntryNameBytes)
            {
                throw new AdbSyncProtocolException($"Invalid DENT filename length {nameLen} (max {MaxEntryNameBytes}).");
            }

            var nameBytes = new byte[nameLen];
            await ReadExactlyAsync(stream, nameBytes, cancellationToken).ConfigureAwait(false);
            var name = Utf8NoBom.GetString(nameBytes);
            sawAnyRawEntry = true;

            if (name is "." or "..")
            {
                continue;
            }

            EnsureDirectoryEntryCap(entries.Count);
            if (!directoryPath.TryCombine(name, out var fullPath, out var pathError))
            {
                throw new AdbSyncProtocolException($"Device returned unsafe directory entry name: {pathError}");
            }

            entries.Add(DecodeStatV1(header.AsSpan(0, StatV1PayloadSize), name, fullPath.Value.Value));
        }

        return new AdbSyncDirectoryListing(entries, SawAnyRawEntry: sawAnyRawEntry);
    }

    /// <summary>Executes ADB Sync v2 <c>LIS2</c>, reading <c>DNT2</c> packets until <c>DONE</c>.</summary>
    public static async Task<IReadOnlyList<AdbSyncEntry>> ListV2Async(
        Stream stream,
        RemotePath directoryPath,
        CancellationToken cancellationToken = default) =>
        (await ListV2WithMetadataAsync(stream, directoryPath, cancellationToken).ConfigureAwait(false)).Entries;

    /// <summary>
    /// Executes ADB Sync v2 <c>LIS2</c>, preserving whether any raw <c>DNT2</c> packet (including <c>.</c> or <c>..</c>)
    /// arrived prior to <c>DONE</c>.
    /// </summary>
    public static async Task<AdbSyncDirectoryListing> ListV2WithMetadataAsync(
        Stream stream,
        RemotePath directoryPath,
        CancellationToken cancellationToken = default)
    {
        await WriteRequestAsync(stream, IdListV2, directoryPath.Value, cancellationToken).ConfigureAwait(false);

        var entries = new List<AdbSyncEntry>();
        var header = new byte[DentV2HeaderSize];
        var sawAnyRawEntry = false;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = await ReadPacketIdAsync(stream, cancellationToken).ConfigureAwait(false);

            if (id == IdDone)
            {
                await ReadExactlyAsync(stream, header, cancellationToken).ConfigureAwait(false);
                break;
            }

            if (id == IdFail)
            {
                throw new AdbDaemonFailureException(await ReadFailMessageAsync(stream, cancellationToken).ConfigureAwait(false));
            }

            if (id != IdDentV2)
            {
                throw new AdbSyncProtocolException($"Unexpected packet '{SanitizeId(id)}' during v2 LIS2; expected DNT2 or DONE.");
            }

            await ReadExactlyAsync(stream, header, cancellationToken).ConfigureAwait(false);
            var nameLen = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(StatV2PayloadSize, 4));
            if (nameLen == 0 || nameLen > MaxEntryNameBytes)
            {
                throw new AdbSyncProtocolException($"Invalid DNT2 filename length {nameLen} (max {MaxEntryNameBytes}).");
            }

            var nameBytes = new byte[nameLen];
            await ReadExactlyAsync(stream, nameBytes, cancellationToken).ConfigureAwait(false);
            var name = Utf8NoBom.GetString(nameBytes);
            sawAnyRawEntry = true;

            if (name is "." or "..")
            {
                continue;
            }

            EnsureDirectoryEntryCap(entries.Count);
            if (!directoryPath.TryCombine(name, out var fullPath, out var pathError))
            {
                throw new AdbSyncProtocolException($"Device returned unsafe directory entry name: {pathError}");
            }

            entries.Add(DecodeStatV2(header.AsSpan(0, StatV2PayloadSize), name, fullPath.Value.Value));
        }

        return new AdbSyncDirectoryListing(entries, SawAnyRawEntry: sawAnyRawEntry);
    }

    /// <summary>
    /// Streams a file to the device via ADB Sync <c>SEND</c> using chunks up to 64 KiB (<see cref="MaxSyncDataChunkSize"/>),
    /// terminates with <c>DONE</c> + Unix mtime, and verifies the device's <c>OKAY</c> reply.
    /// </summary>
    public static async Task<long> SendFileAsync(
        Stream syncStream,
        Stream localSource,
        long? totalBytes,
        RemotePath remoteDestination,
        uint unixMode,
        DateTimeOffset modifiedAt,
        IProgress<TransferProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var spec = string.Create(CultureInfo.InvariantCulture, $"{remoteDestination.Value},{unixMode}");
        await WriteRequestAsync(syncStream, IdSend, spec, cancellationToken).ConfigureAwait(false);

        var chunkBuffer = new byte[8 + MaxSyncDataChunkSize];
        Encoding.ASCII.GetBytes(IdData, chunkBuffer.AsSpan(0, 4));

        long totalSent = 0;
        var sw = Stopwatch.StartNew();
        var lastReport = TimeSpan.Zero;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = await localSource.ReadAsync(chunkBuffer.AsMemory(8, MaxSyncDataChunkSize), cancellationToken)
                .ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            BinaryPrimitives.WriteUInt32LittleEndian(chunkBuffer.AsSpan(4, 4), (uint)read);
            await syncStream.WriteAsync(chunkBuffer.AsMemory(0, 8 + read), cancellationToken).ConfigureAwait(false);

            totalSent += read;
            if (progress is not null && (sw.Elapsed - lastReport) >= ProgressReportInterval)
            {
                lastReport = sw.Elapsed;
                ReportProgress(progress, totalSent, totalBytes, sw.Elapsed, remoteDestination.FileName);
            }
        }

        // Write DONE + uint32 Unix timestamp seconds.
        var mtimeSec = modifiedAt.ToUnixTimeSeconds();
        var mtimeU32 = mtimeSec < 0 ? 0u : (mtimeSec > uint.MaxValue ? uint.MaxValue : (uint)mtimeSec);
        var donePacket = new byte[8];
        Encoding.ASCII.GetBytes(IdDone, donePacket.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(donePacket.AsSpan(4, 4), mtimeU32);

        await syncStream.WriteAsync(donePacket, cancellationToken).ConfigureAwait(false);
        await syncStream.FlushAsync(cancellationToken).ConfigureAwait(false);

        // Expect OKAY + 4 zero bytes, or FAIL + message.
        var replyId = await ReadPacketIdAsync(syncStream, cancellationToken).ConfigureAwait(false);
        if (replyId == IdFail)
        {
            throw new AdbDaemonFailureException(await ReadFailMessageAsync(syncStream, cancellationToken).ConfigureAwait(false));
        }

        if (replyId != IdOkay)
        {
            throw new AdbSyncProtocolException($"Unexpected SEND completion packet '{SanitizeId(replyId)}'; expected OKAY or FAIL.");
        }

        var trailing = new byte[4];
        await ReadExactlyAsync(syncStream, trailing, cancellationToken).ConfigureAwait(false);

        if (progress is not null)
        {
            ReportProgress(progress, totalSent, totalBytes ?? totalSent, sw.Elapsed, remoteDestination.FileName);
        }

        return totalSent;
    }

    /// <summary>
    /// Streams a file from the device via ADB Sync <c>RECV</c>, verifying every <c>DATA</c> chunk length
    /// (<c>&lt;= 64 KiB</c>) until <c>DONE</c>.
    /// </summary>
    public static async Task<long> ReceiveFileAsync(
        Stream syncStream,
        RemotePath remoteSource,
        Stream localDestination,
        long? expectedTotalBytes = null,
        IProgress<TransferProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await WriteRequestAsync(syncStream, IdRecv, remoteSource.Value, cancellationToken).ConfigureAwait(false);

        var lenBuf = new byte[4];
        var chunkBuf = new byte[MaxSyncDataChunkSize];
        long totalReceived = 0;
        var sw = Stopwatch.StartNew();
        var lastReport = TimeSpan.Zero;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = await ReadPacketIdAsync(syncStream, cancellationToken).ConfigureAwait(false);

            if (id == IdDone)
            {
                await ReadExactlyAsync(syncStream, lenBuf, cancellationToken).ConfigureAwait(false);
                break;
            }

            if (id == IdFail)
            {
                throw new AdbDaemonFailureException(await ReadFailMessageAsync(syncStream, cancellationToken).ConfigureAwait(false));
            }

            if (id != IdData)
            {
                throw new AdbSyncProtocolException($"Unexpected packet '{SanitizeId(id)}' during RECV; expected DATA, DONE, or FAIL.");
            }

            await ReadExactlyAsync(syncStream, lenBuf, cancellationToken).ConfigureAwait(false);
            var chunkLen = BinaryPrimitives.ReadUInt32LittleEndian(lenBuf);
            if (chunkLen > MaxSyncDataChunkSize)
            {
                throw new AdbSyncProtocolException(
                    $"RECV DATA chunk length {chunkLen} exceeds ADB Sync maximum of {MaxSyncDataChunkSize} bytes.");
            }

            if (chunkLen > 0)
            {
                var slice = chunkBuf.AsMemory(0, (int)chunkLen);
                await ReadExactlyAsync(syncStream, slice, cancellationToken).ConfigureAwait(false);
                await localDestination.WriteAsync(slice, cancellationToken).ConfigureAwait(false);
                totalReceived += chunkLen;

                if (progress is not null && (sw.Elapsed - lastReport) >= ProgressReportInterval)
                {
                    lastReport = sw.Elapsed;
                    ReportProgress(progress, totalReceived, expectedTotalBytes, sw.Elapsed, remoteSource.FileName);
                }
            }
        }

        if (progress is not null)
        {
            ReportProgress(progress, totalReceived, expectedTotalBytes ?? totalReceived, sw.Elapsed, remoteSource.FileName);
        }

        return totalReceived;
    }

    /// <summary>Best-effort <c>QUIT</c> packet sent before closing a healthy sync session.</summary>
    public static async Task TrySendQuitAsync(Stream syncStream)
    {
        try
        {
            var quit = new byte[8];
            Encoding.ASCII.GetBytes(IdQuit, quit.AsSpan(0, 4));
            await syncStream.WriteAsync(quit, CancellationToken.None).ConfigureAwait(false);
            await syncStream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Ignore transport shutdown failures.
        }
    }

    /// <summary>Decodes a 12-byte <c>sync_stat_v1</c> payload (immediately following the 4-byte ID).</summary>
    public static AdbSyncEntry DecodeStatV1(ReadOnlySpan<byte> payload, string name, string fullPath)
    {
        if (payload.Length < StatV1PayloadSize)
        {
            throw new AdbSyncProtocolException($"STAT v1 payload too short: {payload.Length} bytes (expected {StatV1PayloadSize}).");
        }

        var mode = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(0, 4));
        var size = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(4, 4));
        var mtime = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(8, 4));

        return new AdbSyncEntry
        {
            Name = name,
            FullPath = fullPath,
            Mode = mode,
            Size = size,
            ModifiedAt = mtime > 0 ? DateTimeOffset.FromUnixTimeSeconds(mtime) : null,
            Errno = 0,
            IsProtocolV2 = false,
        };
    }

    /// <summary>Decodes a 68-byte <c>sync_stat_v2</c> payload (immediately following the 4-byte ID).</summary>
    public static AdbSyncEntry DecodeStatV2(ReadOnlySpan<byte> payload, string name, string fullPath)
    {
        if (payload.Length < StatV2PayloadSize)
        {
            throw new AdbSyncProtocolException($"STAT v2 payload too short: {payload.Length} bytes (expected {StatV2PayloadSize}).");
        }

        var errno = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(StatV2OffsetError, 4));
        var dev = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(StatV2OffsetDev, 8));
        var ino = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(StatV2OffsetIno, 8));
        var mode = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(StatV2OffsetMode, 4));
        var nlink = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(StatV2OffsetNlink, 4));
        var uid = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(StatV2OffsetUid, 4));
        var gid = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(StatV2OffsetGid, 4));
        var rawSize = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(StatV2OffsetSize, 8));
        var atime = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(StatV2OffsetAtime, 8));
        var mtime = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(StatV2OffsetMtime, 8));
        var ctime = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(StatV2OffsetCtime, 8));

        var size = rawSize > long.MaxValue ? long.MaxValue : (long)rawSize;

        return new AdbSyncEntry
        {
            Name = name,
            FullPath = fullPath,
            Mode = mode,
            Size = size,
            ModifiedAt = SafeFromUnixSeconds(mtime),
            AccessedAt = SafeFromUnixSeconds(atime),
            CreatedAt = SafeFromUnixSeconds(ctime),
            Uid = uid,
            Gid = gid,
            DeviceId = dev,
            Inode = ino,
            LinkCount = nlink,
            Errno = errno,
            IsProtocolV2 = true,
        };
    }

    internal static async Task ReadExactlyAsync(Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer[offset..], cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                throw new AdbSyncProtocolException(
                    $"Unexpected EOF from ADB Sync stream after reading {offset} of {buffer.Length} expected byte(s).");
            }

            offset += read;
        }
    }

    private static async Task WriteRequestAsync(
        Stream stream,
        string id,
        string argument,
        CancellationToken cancellationToken)
    {
        var argBytes = Utf8NoBom.GetBytes(argument);
        if (argBytes.Length > MaxSyncDataChunkSize)
        {
            throw new AdbSyncProtocolException($"ADB Sync request argument length {argBytes.Length} exceeds protocol limit.");
        }

        var packet = new byte[8 + argBytes.Length];
        Encoding.ASCII.GetBytes(id, packet.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4, 4), (uint)argBytes.Length);
        argBytes.CopyTo(packet, 8);

        await stream.WriteAsync(packet, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string> ReadPacketIdAsync(Stream stream, CancellationToken cancellationToken)
    {
        var idBuf = new byte[4];
        await ReadExactlyAsync(stream, idBuf, cancellationToken).ConfigureAwait(false);
        return Encoding.ASCII.GetString(idBuf);
    }

    private static async Task<string> ReadFailMessageAsync(Stream stream, CancellationToken cancellationToken)
    {
        var lenBuf = new byte[4];
        await ReadExactlyAsync(stream, lenBuf, cancellationToken).ConfigureAwait(false);
        var msgLen = BinaryPrimitives.ReadUInt32LittleEndian(lenBuf);
        if (msgLen > MaxFailMessageBytes)
        {
            throw new AdbSyncProtocolException($"ADB Sync FAIL message length {msgLen} exceeds maximum {MaxFailMessageBytes} bytes.");
        }

        if (msgLen == 0)
        {
            return "ADB Sync operation failed.";
        }

        var msgBuf = new byte[msgLen];
        await ReadExactlyAsync(stream, msgBuf, cancellationToken).ConfigureAwait(false);
        return Utf8NoBom.GetString(msgBuf);
    }

    private static DateTimeOffset? SafeFromUnixSeconds(long seconds)
    {
        if (seconds <= 0)
        {
            return null;
        }

        // Guard against out-of-range sentinel timestamps (DateTimeOffset supports up to year 9999).
        if (seconds > 253402300799L)
        {
            return null;
        }

        return DateTimeOffset.FromUnixTimeSeconds(seconds);
    }

    private static void EnsureDirectoryEntryCap(int currentCount)
    {
        if (currentCount >= MaxDirectoryEntries)
        {
            throw new AdbSyncProtocolException($"Directory listing exceeded hard safety cap of {MaxDirectoryEntries} entries.");
        }
    }

    private static void ReportProgress(
        IProgress<TransferProgress> progress,
        long bytesTransferred,
        long? totalBytes,
        TimeSpan elapsed,
        string itemName)
    {
        double? pct = totalBytes is > 0
            ? Math.Clamp((double)bytesTransferred * 100.0 / totalBytes.Value, 0.0, 100.0)
            : null;
        double? bps = elapsed.TotalSeconds > 0.001
            ? bytesTransferred / elapsed.TotalSeconds
            : null;

        try
        {
            progress.Report(new TransferProgress(bytesTransferred, totalBytes, pct, bps, itemName));
        }
        catch
        {
            // Never allow progress observer errors to corrupt the binary wire stream.
        }
    }

    private static string SanitizeId(string id) =>
        new([.. id.Select(c => c is >= ' ' and <= '~' ? c : '?')]);
}
