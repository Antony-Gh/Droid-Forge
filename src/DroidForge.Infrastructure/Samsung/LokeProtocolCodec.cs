using System.Buffers.Binary;
using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using DroidForge.Core.Results;

namespace DroidForge.Infrastructure.Samsung;

/// <summary>Bidirectional bulk-USB endpoint abstraction used by the pure-C# Samsung Loke/Odin protocol client.</summary>
public interface ILokeUsbChannel : IAsyncDisposable
{
    string DevicePath { get; }

    Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default);

    Task<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default);
}

/// <summary>Discovers and opens a WinUSB/USB bulk channel to a Samsung device in Download Mode.</summary>
public interface ILokeUsbChannelFactory
{
    string? ProbeDownloadDeviceId();

    Task<Result<ILokeUsbChannel>> TryOpenChannelAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Pure-C# wire-protocol codec and session orchestrator for Samsung Download Mode (<c>ODIN</c> / <c>LOKE</c>)
/// bulk packets (handshake, session control, <c>0x12349876</c> PIT dump, and partition streaming).
/// Strictly limited to legitimate stock/user firmware flashing — contains zero FRP or lock bypass logic.
/// </summary>
public static class LokeProtocolCodec
{
    public const int ControlPacketSize = 1024;
    public const int ResponsePacketSize = 8;
    public const int PitTransferChunkBytes = 500;
    public const int DefaultFilePartBytes = 131_072; // 128 KiB standard Loke transfer block
    public const long DefaultMaxSequenceBytes = 30L * 1024 * 1024; // 30 MiB (240 × 128 KiB) sequence boundary per Loke v3 spec

    public const int CommandSession = 100;      // 0x64
    public const int CommandPitTransfer = 101;  // 0x65
    public const int CommandFileTransfer = 102; // 0x66
    public const int CommandEndSession = 103;   // 0x67

    public const int SessionBegin = 0;
    public const int SessionTotalBytes = 2;
    public const int SessionFilePartSize = 5;

    public const int PitDump = 0;
    public const int PitPart = 1;
    public const int PitEnd = 2;

    public const int FileFlash = 0;
    public const int FilePart = 2;
    public const int FileEnd = 3;

    public const int EndSessionOnly = 0;
    public const int EndSessionReboot = 1;

    public static ReadOnlySpan<byte> HandshakeRequest => "ODIN"u8;
    public static ReadOnlySpan<byte> HandshakeAck => "LOKE"u8;

    public static bool IsHandshakeAck(ReadOnlySpan<byte> response) =>
        response.Length >= 4 && response[..4].SequenceEqual(HandshakeAck);

    public static byte[] BuildSessionPacket(int requestType, long arg0 = 0, int arg1 = 0)
    {
        var packet = new byte[ControlPacketSize];
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(0, 4), CommandSession);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(4, 4), requestType);
        if (requestType == SessionTotalBytes)
        {
            BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(8, 8), arg0);
        }
        else if (arg0 != 0 || arg1 != 0)
        {
            BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(8, 4), (int)arg0);
            BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(12, 4), arg1);
        }

        return packet;
    }

    public static byte[] BuildPitTransferPacket(int requestType, int partIndex = 0)
    {
        var packet = new byte[ControlPacketSize];
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(0, 4), CommandPitTransfer);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(4, 4), requestType);
        if (requestType == PitPart)
        {
            BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(8, 4), partIndex);
        }

        return packet;
    }

    public static byte[] BuildFileFlashStartPacket()
    {
        var packet = new byte[ControlPacketSize];
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(0, 4), CommandFileTransfer);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(4, 4), FileFlash);
        return packet;
    }

    public static byte[] BuildFilePartPacket(int sequenceByteCount)
    {
        var packet = new byte[ControlPacketSize];
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(0, 4), CommandFileTransfer);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(4, 4), FilePart);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(8, 4), sequenceByteCount);
        return packet;
    }

    public static byte[] BuildFileEndPacket(
        int destination,
        uint sequenceByteCount,
        int deviceType,
        int identifier,
        bool endOfFile)
    {
        var packet = new byte[ControlPacketSize];
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(0, 4), CommandFileTransfer);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(4, 4), FileEnd);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(8, 4), destination);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(12, 4), sequenceByteCount);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(16, 4), 0); // unknown/flags
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(20, 4), deviceType);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(24, 4), identifier);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(28, 4), endOfFile ? 1 : 0);
        return packet;
    }

    public static byte[] BuildEndSessionPacket(bool reboot)
    {
        var packet = new byte[ControlPacketSize];
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(0, 4), CommandEndSession);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(4, 4), reboot ? EndSessionReboot : EndSessionOnly);
        return packet;
    }

    public static bool TryParseResponse(ReadOnlySpan<byte> buffer, out int commandId, out int arg)
    {
        if (buffer.Length < ResponsePacketSize)
        {
            commandId = 0;
            arg = 0;
            return false;
        }

        commandId = BinaryPrimitives.ReadInt32LittleEndian(buffer[..4]);
        arg = BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(4, 4));
        return true;
    }
}

/// <summary>Executes high-level Samsung Loke/Odin handshake, PIT query, and partition flash flows over an <see cref="ILokeUsbChannel"/>.</summary>
public static class LokeNativeSessionRunner
{
    public static async Task<Result<int>> PerformHandshakeAndBeginSessionAsync(
        ILokeUsbChannel channel,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(channel);
        await channel.WriteAsync(LokeProtocolCodec.HandshakeRequest.ToArray(), cancellationToken).ConfigureAwait(false);

        var ackBuf = new byte[64];
        var read = await channel.ReadAsync(ackBuf, cancellationToken).ConfigureAwait(false);
        if (!LokeProtocolCodec.IsHandshakeAck(ackBuf.AsSpan(0, read)))
        {
            return Result<int>.Failure(ErrorCode.MalformedOutput, "Samsung bootloader did not reply with expected LOKE handshake signature.");
        }

        var resp = await SendControlAndReadResponseAsync(
            channel,
            LokeProtocolCodec.BuildSessionPacket(LokeProtocolCodec.SessionBegin),
            LokeProtocolCodec.CommandSession,
            cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccess)
        {
            return resp;
        }

        var partSizeResp = await SendControlAndReadResponseAsync(
            channel,
            LokeProtocolCodec.BuildSessionPacket(LokeProtocolCodec.SessionFilePartSize, LokeProtocolCodec.DefaultFilePartBytes),
            LokeProtocolCodec.CommandSession,
            cancellationToken).ConfigureAwait(false);
        return partSizeResp.IsSuccess
            ? Result<int>.Success(LokeProtocolCodec.DefaultFilePartBytes)
            : partSizeResp;
    }

    public static async Task<Result<IReadOnlyList<SamsungPitPartitionEntry>>> ReadAndParsePitAsync(
        ILokeUsbChannel channel,
        string? outputPitPath,
        CancellationToken cancellationToken)
    {
        var sessionRes = await PerformHandshakeAndBeginSessionAsync(channel, cancellationToken).ConfigureAwait(false);
        if (!sessionRes.IsSuccess)
        {
            return Result<IReadOnlyList<SamsungPitPartitionEntry>>.Failure(sessionRes.Error);
        }

        try
        {
            return await ReadPitEntriesInActiveSessionAsync(channel, outputPitPath, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await SendBestEffortEndSessionAsync(channel, reboot: false).ConfigureAwait(false);
        }
    }

    private static async Task<Result<IReadOnlyList<SamsungPitPartitionEntry>>> ReadPitEntriesInActiveSessionAsync(
        ILokeUsbChannel channel,
        string? outputPitPath,
        CancellationToken cancellationToken)
    {
        var pitSizeRes = await SendControlAndReadResponseAsync(
            channel,
            LokeProtocolCodec.BuildPitTransferPacket(LokeProtocolCodec.PitDump),
            LokeProtocolCodec.CommandPitTransfer,
            cancellationToken).ConfigureAwait(false);
        if (!pitSizeRes.IsSuccess)
        {
            return Result<IReadOnlyList<SamsungPitPartitionEntry>>.Failure(pitSizeRes.Error);
        }

        var totalPitBytes = pitSizeRes.Value;
        if (totalPitBytes <= 0 || totalPitBytes > 4 * 1024 * 1024)
        {
            return Result<IReadOnlyList<SamsungPitPartitionEntry>>.Failure(
                ErrorCode.MalformedOutput,
                $"Unexpected PIT transfer size reported by bootloader: {totalPitBytes} bytes.");
        }

        using var ms = new MemoryStream(totalPitBytes);
        var chunkBuf = new byte[LokeProtocolCodec.PitTransferChunkBytes];
        var partIndex = 0;
        while (ms.Length < totalPitBytes)
        {
            await channel.WriteAsync(LokeProtocolCodec.BuildPitTransferPacket(LokeProtocolCodec.PitPart, partIndex++), cancellationToken)
                .ConfigureAwait(false);
            var n = await channel.ReadAsync(chunkBuf, cancellationToken).ConfigureAwait(false);
            if (n <= 0)
            {
                return Result<IReadOnlyList<SamsungPitPartitionEntry>>.Failure(
                    ErrorCode.MalformedOutput,
                    "Unexpected EOF while receiving PIT chunk from Samsung bootloader.");
            }

            var toCopy = (int)Math.Min(n, totalPitBytes - ms.Length);
            ms.Write(chunkBuf, 0, toCopy);
        }

        var pitEndRes = await SendControlAndReadResponseAsync(
            channel,
            LokeProtocolCodec.BuildPitTransferPacket(LokeProtocolCodec.PitEnd),
            LokeProtocolCodec.CommandPitTransfer,
            cancellationToken).ConfigureAwait(false);
        if (!pitEndRes.IsSuccess)
        {
            return Result<IReadOnlyList<SamsungPitPartitionEntry>>.Failure(pitEndRes.Error);
        }

        var rawPit = ms.ToArray();
        if (!string.IsNullOrWhiteSpace(outputPitPath))
        {
            var dir = Path.GetDirectoryName(outputPitPath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            await File.WriteAllBytesAsync(outputPitPath, rawPit, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            var parsed = SamsungBinaryPitParser.Parse(rawPit);
            return Result<IReadOnlyList<SamsungPitPartitionEntry>>.Success(parsed);
        }
        catch (InvalidDataException ex)
        {
            return Result<IReadOnlyList<SamsungPitPartitionEntry>>.Failure(ErrorCode.MalformedOutput, ex.Message);
        }
    }

    public static Task<Result<string>> FlashPartitionsAsync(
        ILokeUsbChannel channel,
        IReadOnlyDictionary<string, string> partitionImagePaths,
        string? pitPath,
        bool noReboot,
        CancellationToken cancellationToken) =>
        FlashPartitionsAsync(channel, partitionImagePaths, pitPath, noReboot, progress: null, cancellationToken);

    public static Task<Result<string>> FlashPartitionsAsync(
        ILokeUsbChannel channel,
        IReadOnlyDictionary<string, string> partitionImagePaths,
        string? pitPath,
        bool noReboot,
        IProgress<SamsungFlashProgress>? progress,
        CancellationToken cancellationToken) =>
        FlashPartitionsAsync(
            channel,
            partitionImagePaths,
            pitPath,
            noReboot,
            progress,
            LokeProtocolCodec.DefaultMaxSequenceBytes,
            cancellationToken);

    internal static async Task<Result<string>> FlashPartitionsAsync(
        ILokeUsbChannel channel,
        IReadOnlyDictionary<string, string> partitionImagePaths,
        string? pitPath,
        bool noReboot,
        IProgress<SamsungFlashProgress>? progress,
        long maxSequenceBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(partitionImagePaths);
        if (partitionImagePaths.Count == 0)
        {
            return Result<string>.Failure(ErrorCode.ValidationFailed, "No partition images provided for Native Loke USB flash.");
        }

        var effectiveMaxSequence = maxSequenceBytes > 0
            ? Math.Min(maxSequenceBytes, 1024L * 1024 * 1024)
            : LokeProtocolCodec.DefaultMaxSequenceBytes;

        IReadOnlyList<SamsungPitPartitionEntry>? offlinePitEntries = null;
        if (!string.IsNullOrWhiteSpace(pitPath) && File.Exists(pitPath))
        {
            try
            {
                offlinePitEntries = SamsungBinaryPitParser.Parse(await File.ReadAllBytesAsync(pitPath, cancellationToken).ConfigureAwait(false));
            }
            catch (InvalidDataException ex)
            {
                return Result<string>.Failure(ErrorCode.ValidationFailed, $"Invalid PIT file '{Path.GetFileName(pitPath)}': {ex.Message}");
            }
        }

        // Validate partition image presence & non-zero size before beginning a Loke USB flash session
        var orderedInputs = partitionImagePaths.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var (part, filePath) in orderedInputs)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                return Result<string>.Failure(ErrorCode.ValidationFailed, $"Partition image file not found on disk: '{filePath}'.");
            }

            if (new FileInfo(filePath).Length <= 0)
            {
                return Result<string>.Failure(ErrorCode.ValidationFailed, $"Partition image '{part}' is empty (0 bytes).");
            }
        }

        var partSizeRes = await PerformHandshakeAndBeginSessionAsync(channel, cancellationToken).ConfigureAwait(false);
        if (!partSizeRes.IsSuccess)
        {
            return Result<string>.Failure(partSizeRes.Error);
        }

        var endSessionSent = false;
        try
        {
            IReadOnlyList<SamsungPitPartitionEntry> pitEntries;
            if (offlinePitEntries is not null)
            {
                pitEntries = offlinePitEntries;
            }
            else
            {
                var pitRes = await ReadPitEntriesInActiveSessionAsync(channel, outputPitPath: null, cancellationToken).ConfigureAwait(false);
                if (!pitRes.IsSuccess)
                {
                    return Result<string>.Failure(pitRes.Error);
                }

                pitEntries = pitRes.Value;
            }

            // Resolve partition IDs within this active session before total-bytes negotiation
            long totalPayloadBytes = 0;
            var plan = new List<(string PartName, int PartitionId, int Destination, string FilePath, long Length)>();
            foreach (var (part, filePath) in orderedInputs)
            {
                var entry = pitEntries.FirstOrDefault(p => string.Equals(p.PartitionName, part, StringComparison.OrdinalIgnoreCase));
                if (entry?.Identifier is null)
                {
                    return Result<string>.Failure(
                        ErrorCode.ValidationFailed,
                        $"Partition '{part}' was not found with a numeric Identifier in the device PIT table.");
                }

                var len = new FileInfo(filePath).Length;
                totalPayloadBytes += len;
                var destination = part.Equals("MODEM", StringComparison.OrdinalIgnoreCase) ||
                                  part.Equals("CP_DEBUG", StringComparison.OrdinalIgnoreCase)
                    ? 1 // CP
                    : 0; // AP
                plan.Add((part.ToUpperInvariant(), entry.Identifier.Value, destination, filePath, len));
            }

            var partBytes = partSizeRes.Value > 0 ? partSizeRes.Value : LokeProtocolCodec.DefaultFilePartBytes;
            var totalAck = await SendControlAndReadResponseAsync(
                channel,
                LokeProtocolCodec.BuildSessionPacket(LokeProtocolCodec.SessionTotalBytes, totalPayloadBytes),
                LokeProtocolCodec.CommandSession,
                cancellationToken).ConfigureAwait(false);
            if (!totalAck.IsSuccess)
            {
                return Result<string>.Failure(totalAck.Error);
            }

            var sendBuffer = new byte[partBytes];
            long totalSent = 0;
            foreach (var item in plan)
            {
                await using var fs = new FileStream(item.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024, useAsync: true);
                long remaining = item.Length;
                while (remaining > 0)
                {
                    var fileStart = await SendControlAndReadResponseAsync(
                        channel,
                        LokeProtocolCodec.BuildFileFlashStartPacket(),
                        LokeProtocolCodec.CommandFileTransfer,
                        cancellationToken).ConfigureAwait(false);
                    if (!fileStart.IsSuccess)
                    {
                        return Result<string>.Failure(fileStart.Error);
                    }

                    long seqRemaining = Math.Min(remaining, effectiveMaxSequence);
                    uint sequenceBytesSent = 0;
                    while (seqRemaining > 0)
                    {
                        var toRead = (int)Math.Min(sendBuffer.Length, seqRemaining);
                        var read = await fs.ReadAsync(sendBuffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
                        if (read <= 0)
                        {
                            return Result<string>.Failure(
                                ErrorCode.MalformedOutput,
                                $"Unexpected EOF reading local image for partition '{item.PartName}'.");
                        }

                        var partAck = await SendControlAndReadResponseAsync(
                            channel,
                            LokeProtocolCodec.BuildFilePartPacket(read),
                            LokeProtocolCodec.CommandFileTransfer,
                            cancellationToken).ConfigureAwait(false);
                        if (!partAck.IsSuccess)
                        {
                            return Result<string>.Failure(partAck.Error);
                        }

                        await channel.WriteAsync(sendBuffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        var chunkConfirm = new byte[LokeProtocolCodec.ResponsePacketSize];
                        var cr = await channel.ReadAsync(chunkConfirm, cancellationToken).ConfigureAwait(false);
                        if (!LokeProtocolCodec.TryParseResponse(chunkConfirm.AsSpan(0, cr), out var cCmd, out var cArg) ||
                            cCmd != LokeProtocolCodec.CommandFileTransfer ||
                            cArg < 0)
                        {
                            return Result<string>.Failure(ErrorCode.CommandFailed, $"Loke rejected chunk while writing partition '{item.PartName}'.");
                        }

                        remaining -= read;
                        seqRemaining -= read;
                        sequenceBytesSent += (uint)read;
                        totalSent += read;
                        var pct = totalPayloadBytes > 0 ? Math.Clamp((double)totalSent / totalPayloadBytes * 100.0, 0.0, 100.0) : 100.0;
                        progress?.Report(new SamsungFlashProgress(
                            totalSent,
                            totalPayloadBytes,
                            item.PartName,
                            pct,
                            $"Flashing {item.PartName} via Native Loke ({pct:0.0}% • {totalSent:N0} / {totalPayloadBytes:N0} B)..."));
                    }

                    var endAck = await SendControlAndReadResponseAsync(
                        channel,
                        LokeProtocolCodec.BuildFileEndPacket(
                            destination: item.Destination,
                            sequenceByteCount: sequenceBytesSent,
                            deviceType: 2,
                            identifier: item.PartitionId,
                            endOfFile: remaining == 0),
                        LokeProtocolCodec.CommandFileTransfer,
                        cancellationToken).ConfigureAwait(false);
                    if (!endAck.IsSuccess)
                    {
                        return Result<string>.Failure(endAck.Error);
                    }
                }
            }

            endSessionSent = true;
            _ = await SendControlAndReadResponseAsync(
                channel,
                LokeProtocolCodec.BuildEndSessionPacket(reboot: !noReboot),
                LokeProtocolCodec.CommandEndSession,
                cancellationToken).ConfigureAwait(false);

            return Result<string>.Success($"Flashed {plan.Count} partition(s) via Native Loke USB protocol ({totalPayloadBytes:N0} bytes).");
        }
        finally
        {
            if (!endSessionSent)
            {
                await SendBestEffortEndSessionAsync(channel, reboot: false).ConfigureAwait(false);
            }
        }
    }

    private static async Task SendBestEffortEndSessionAsync(ILokeUsbChannel channel, bool reboot)
    {
        using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            _ = await SendControlAndReadResponseAsync(
                channel,
                LokeProtocolCodec.BuildEndSessionPacket(reboot),
                LokeProtocolCodec.CommandEndSession,
                closeCts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort bootloader session termination after abort/disconnect.
        }
    }

    private static async Task<Result<int>> SendControlAndReadResponseAsync(
        ILokeUsbChannel channel,
        byte[] packet,
        int expectedCommandId,
        CancellationToken cancellationToken)
    {
        await channel.WriteAsync(packet, cancellationToken).ConfigureAwait(false);
        var respBuf = new byte[64];
        var read = await channel.ReadAsync(respBuf, cancellationToken).ConfigureAwait(false);
        if (!LokeProtocolCodec.TryParseResponse(respBuf.AsSpan(0, read), out var cmd, out var arg))
        {
            return Result<int>.Failure(ErrorCode.MalformedOutput, $"Malformed Loke control response ({read} byte(s)).");
        }

        if (cmd != expectedCommandId || arg < 0)
        {
            return Result<int>.Failure(ErrorCode.CommandFailed, $"Loke protocol returned error response cmd={cmd}, status={arg}.");
        }

        return Result<int>.Success(arg);
    }
}
