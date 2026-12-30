using System.Buffers.Binary;
using System.Text;
using DroidForge.Core.Enums;
using DroidForge.Core.Results;

namespace DroidForge.Core.Protocols;

/// <summary>Canonical constants for the DroidForge Companion &amp; Clean-Room Mirroring Protocol (DFCP v1).</summary>
public static class CompanionProtocolConstants
{
    public const string ProtocolVersion = "DFCP/1";
    public const string DefaultCompanionPackageId = "com.droidforge.companion";
    public const string CompanionSocketName = "droidforge_companion";
    public const string MirrorSocketName = "droidforge_mirror";
    public const string MirrorServerEntrypointClass = "com.droidforge.companion.mirror.MirrorServerMain";

    public const int MaxControlFrameBytes = 16 * 1024 * 1024;
    public const int MaxBinaryChunkBytes = 4 * 1024 * 1024;
    public const int MaxMediaPacketBytes = 64 * 1024 * 1024;
    public const int MaxControlTextBytes = 64 * 1024;

    public const ushort MirrorPacketMagic = 0x4446; // "DF"
    public const int MirrorMediaHeaderSize = 16;
}

public enum CompanionFrameType : byte
{
    HelloChallenge = 0x01,
    AuthProof = 0x02,
    AuthAck = 0x03,
    RpcRequest = 0x10,
    RpcResponse = 0x11,
    RpcEvent = 0x12,
    BinaryChunk = 0x20,
    Close = 0xFF,
}

/// <summary>Allowlisted RPC verb catalog enforced by DFCP v1 (excludes generic shell/exec operations).</summary>
public enum CompanionRpcMethod
{
    CompanionPing = 1,
    CompanionCapabilities = 2,
    PimContactsExport = 3,
    PimCallLogExport = 4,
    PimSmsExport = 5,
    BackupRoots = 6,
    BackupStream = 7,
    MirrorStart = 8,
    MirrorStop = 9,
    CompanionLogs = 10,
    CompanionTelemetry = 11,
    ClipboardGet = 12,
    ClipboardSet = 13,
}

public static class CompanionRpcMethodCatalog
{
    private static readonly IReadOnlyDictionary<string, CompanionRpcMethod> WireToMethod =
        new Dictionary<string, CompanionRpcMethod>(StringComparer.Ordinal)
        {
            ["companion.ping"] = CompanionRpcMethod.CompanionPing,
            ["companion.capabilities"] = CompanionRpcMethod.CompanionCapabilities,
            ["pim.contacts.export"] = CompanionRpcMethod.PimContactsExport,
            ["pim.calllog.export"] = CompanionRpcMethod.PimCallLogExport,
            ["pim.sms.export"] = CompanionRpcMethod.PimSmsExport,
            ["backup.roots"] = CompanionRpcMethod.BackupRoots,
            ["backup.stream"] = CompanionRpcMethod.BackupStream,
            ["mirror.start"] = CompanionRpcMethod.MirrorStart,
            ["mirror.stop"] = CompanionRpcMethod.MirrorStop,
            ["companion.logs"] = CompanionRpcMethod.CompanionLogs,
            ["companion.telemetry"] = CompanionRpcMethod.CompanionTelemetry,
            ["clipboard.get"] = CompanionRpcMethod.ClipboardGet,
            ["clipboard.set"] = CompanionRpcMethod.ClipboardSet,
        };

    private static readonly IReadOnlyDictionary<CompanionRpcMethod, string> MethodToWire =
        WireToMethod.ToDictionary(kv => kv.Value, kv => kv.Key);

    public static bool TryParse(string? wireName, out CompanionRpcMethod method)
    {
        if (string.IsNullOrWhiteSpace(wireName))
        {
            method = default;
            return false;
        }

        return WireToMethod.TryGetValue(wireName, out method);
    }

    public static string ToWireName(CompanionRpcMethod method) =>
        MethodToWire.TryGetValue(method, out var name)
            ? name
            : throw new ArgumentOutOfRangeException(nameof(method), method, "Unsupported companion RPC method.");

    public static DeviceLockMode GetRequiredLockMode(CompanionRpcMethod method) => method switch
    {
        CompanionRpcMethod.CompanionPing
            or CompanionRpcMethod.CompanionCapabilities
            or CompanionRpcMethod.CompanionLogs
            or CompanionRpcMethod.CompanionTelemetry
            or CompanionRpcMethod.ClipboardGet
            or CompanionRpcMethod.PimContactsExport
            or CompanionRpcMethod.PimCallLogExport
            or CompanionRpcMethod.PimSmsExport
            or CompanionRpcMethod.BackupRoots => DeviceLockMode.Shared,
        CompanionRpcMethod.BackupStream
            or CompanionRpcMethod.MirrorStart
            or CompanionRpcMethod.MirrorStop
            or CompanionRpcMethod.ClipboardSet => DeviceLockMode.Exclusive,
        _ => throw new ArgumentOutOfRangeException(nameof(method), method, "Unsupported companion RPC method."),
    };
}

public sealed record CompanionFrame(CompanionFrameType Type, ReadOnlyMemory<byte> Payload);

/// <summary>Big-endian 4-byte-length + 1-byte-type codec for DFCP v1 control frames.</summary>
public static class CompanionFrameCodec
{
    public static Result<byte[]> Encode(CompanionFrame frame)
    {
        if (!Enum.IsDefined(frame.Type))
        {
            return Result<byte[]>.Failure(ErrorCode.InvalidArgument, $"Unknown companion frame type 0x{(byte)frame.Type:X2}.");
        }

        var payloadLen = frame.Payload.Length;
        var maxPayload = frame.Type == CompanionFrameType.BinaryChunk
            ? CompanionProtocolConstants.MaxBinaryChunkBytes
            : CompanionProtocolConstants.MaxControlFrameBytes - 1;

        if (payloadLen > maxPayload)
        {
            return Result<byte[]>.Failure(
                ErrorCode.ValidationFailed,
                $"Companion frame payload ({payloadLen} bytes) exceeds limit ({maxPayload} bytes).");
        }

        var totalFrameLen = 1 + payloadLen;
        var buffer = new byte[4 + totalFrameLen];
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(0, 4), totalFrameLen);
        buffer[4] = (byte)frame.Type;
        frame.Payload.Span.CopyTo(buffer.AsSpan(5));
        return Result<byte[]>.Success(buffer);
    }

    public static Result<bool> TryDecode(ReadOnlySpan<byte> buffer, out CompanionFrame? frame, out int bytesConsumed)
    {
        frame = null;
        bytesConsumed = 0;

        if (buffer.Length < 4)
        {
            return Result<bool>.Success(false);
        }

        var frameLen = BinaryPrimitives.ReadInt32BigEndian(buffer[..4]);
        if (frameLen < 1 || frameLen > CompanionProtocolConstants.MaxControlFrameBytes)
        {
            return Result<bool>.Failure(
                ErrorCode.MalformedOutput,
                $"Companion frame length {frameLen} is outside valid bounds [1, {CompanionProtocolConstants.MaxControlFrameBytes}].");
        }

        var frameType = (CompanionFrameType)buffer[4];
        if (!Enum.IsDefined(frameType))
        {
            return Result<bool>.Failure(
                ErrorCode.MalformedOutput,
                $"Unknown companion frame type 0x{buffer[4]:X2}.");
        }

        var payloadLen = frameLen - 1;
        if (frameType == CompanionFrameType.BinaryChunk && payloadLen > CompanionProtocolConstants.MaxBinaryChunkBytes)
        {
            return Result<bool>.Failure(
                ErrorCode.MalformedOutput,
                $"BinaryChunk payload ({payloadLen} bytes) exceeds limit ({CompanionProtocolConstants.MaxBinaryChunkBytes} bytes).");
        }

        if (buffer.Length < 4 + frameLen)
        {
            return Result<bool>.Success(false);
        }

        var payload = buffer.Slice(5, payloadLen).ToArray();
        frame = new CompanionFrame(frameType, payload);
        bytesConsumed = 4 + frameLen;
        return Result<bool>.Success(true);
    }
}

public enum MirrorMediaKind : byte
{
    Video = 0x01,
    Audio = 0x02,
}

[Flags]
public enum MirrorMediaFlags : byte
{
    None = 0,
    ConfigPacket = 0x01,
    KeyFrame = 0x02,
}

public readonly record struct MirrorMediaHeader(
    MirrorMediaKind Kind,
    MirrorMediaFlags Flags,
    long PtsMicroseconds,
    uint PayloadSize)
{
    public static Result<byte[]> Encode(MirrorMediaHeader header)
    {
        if (!Enum.IsDefined(header.Kind))
        {
            return Result<byte[]>.Failure(ErrorCode.InvalidArgument, $"Unknown mirror media kind 0x{(byte)header.Kind:X2}.");
        }

        if (((byte)header.Flags & ~0x03) != 0)
        {
            return Result<byte[]>.Failure(ErrorCode.InvalidArgument, $"Unsupported mirror media flags 0x{(byte)header.Flags:X2}.");
        }

        if (header.PtsMicroseconds < 0)
        {
            return Result<byte[]>.Failure(ErrorCode.ValidationFailed, "Media packet PTS cannot be negative.");
        }

        if (header.PayloadSize > CompanionProtocolConstants.MaxMediaPacketBytes)
        {
            return Result<byte[]>.Failure(
                ErrorCode.ValidationFailed,
                $"Media packet size ({header.PayloadSize}) exceeds maximum ({CompanionProtocolConstants.MaxMediaPacketBytes}).");
        }

        var bytes = new byte[CompanionProtocolConstants.MirrorMediaHeaderSize];
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(0, 2), CompanionProtocolConstants.MirrorPacketMagic);
        bytes[2] = (byte)header.Kind;
        bytes[3] = (byte)header.Flags;
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(4, 8), header.PtsMicroseconds);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(12, 4), header.PayloadSize);
        return Result<byte[]>.Success(bytes);
    }

    public static Result<MirrorMediaHeader> Decode(ReadOnlySpan<byte> headerBytes)
    {
        if (headerBytes.Length < CompanionProtocolConstants.MirrorMediaHeaderSize)
        {
            return Result<MirrorMediaHeader>.Failure(
                ErrorCode.MalformedOutput,
                $"Mirror media header requires {CompanionProtocolConstants.MirrorMediaHeaderSize} bytes.");
        }

        var magic = BinaryPrimitives.ReadUInt16BigEndian(headerBytes[..2]);
        if (magic != CompanionProtocolConstants.MirrorPacketMagic)
        {
            return Result<MirrorMediaHeader>.Failure(
                ErrorCode.MalformedOutput,
                $"Invalid mirror media header magic 0x{magic:X4}.");
        }

        var kind = (MirrorMediaKind)headerBytes[2];
        if (!Enum.IsDefined(kind))
        {
            return Result<MirrorMediaHeader>.Failure(
                ErrorCode.MalformedOutput,
                $"Unknown mirror media kind 0x{headerBytes[2]:X2}.");
        }

        if ((headerBytes[3] & ~0x03) != 0)
        {
            return Result<MirrorMediaHeader>.Failure(
                ErrorCode.MalformedOutput,
                $"Unsupported mirror media flags 0x{headerBytes[3]:X2}.");
        }

        var pts = BinaryPrimitives.ReadInt64BigEndian(headerBytes.Slice(4, 8));
        if (pts < 0)
        {
            return Result<MirrorMediaHeader>.Failure(ErrorCode.MalformedOutput, "Mirror media header PTS cannot be negative.");
        }

        var size = BinaryPrimitives.ReadUInt32BigEndian(headerBytes.Slice(12, 4));
        if (size > CompanionProtocolConstants.MaxMediaPacketBytes)
        {
            return Result<MirrorMediaHeader>.Failure(
                ErrorCode.MalformedOutput,
                $"Mirror media payload size {size} exceeds maximum {CompanionProtocolConstants.MaxMediaPacketBytes}.");
        }

        return Result<MirrorMediaHeader>.Success(new MirrorMediaHeader(kind, (MirrorMediaFlags)headerBytes[3], pts, size));
    }
}

public enum MirrorControlMessageType : byte
{
    Touch = 0x01,
    Key = 0x02,
    Text = 0x03,
    SetClipboard = 0x04,
    SetDisplayPower = 0x05,
}

public enum MirrorTouchAction : byte
{
    Down = 0,
    Up = 1,
    Move = 2,
}

public enum MirrorKeyAction : byte
{
    Down = 0,
    Up = 1,
}

public abstract record MirrorControlMessage(MirrorControlMessageType MessageType);

public sealed record MirrorTouchControlMessage(
    MirrorTouchAction Action,
    long PointerId,
    ushort NormalizedX,
    ushort NormalizedY,
    ushort ScreenWidth,
    ushort ScreenHeight,
    ushort Pressure,
    ushort Buttons) : MirrorControlMessage(MirrorControlMessageType.Touch);

public sealed record MirrorKeyControlMessage(
    MirrorKeyAction Action,
    int AndroidKeyCode,
    ushort RepeatCount,
    int MetaState,
    byte Flags) : MirrorControlMessage(MirrorControlMessageType.Key);

public sealed record MirrorTextControlMessage(string Text) : MirrorControlMessage(MirrorControlMessageType.Text);

public sealed record MirrorSetClipboardControlMessage(bool PasteAfterSet, string Text)
    : MirrorControlMessage(MirrorControlMessageType.SetClipboard);

public sealed record MirrorDisplayPowerControlMessage(bool PowerOn)
    : MirrorControlMessage(MirrorControlMessageType.SetDisplayPower);

/// <summary>Compact big-endian binary codec for host-to-device mirroring input &amp; display control messages.</summary>
public static class MirrorControlCodec
{
    private const int TouchSize = 22;
    private const int KeySize = 13;
    private const int PowerSize = 2;

    public static Result<byte[]> Encode(MirrorControlMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        switch (message)
        {
            case MirrorTouchControlMessage touch:
            {
                if (!Enum.IsDefined(touch.Action))
                {
                    return Result<byte[]>.Failure(ErrorCode.InvalidArgument, "Invalid touch action.");
                }

                if (touch.ScreenWidth == 0 || touch.ScreenHeight == 0)
                {
                    return Result<byte[]>.Failure(ErrorCode.ValidationFailed, "Touch screen dimensions must be positive.");
                }

                var buf = new byte[TouchSize];
                buf[0] = (byte)MirrorControlMessageType.Touch;
                buf[1] = (byte)touch.Action;
                BinaryPrimitives.WriteInt64BigEndian(buf.AsSpan(2, 8), touch.PointerId);
                BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(10, 2), touch.NormalizedX);
                BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(12, 2), touch.NormalizedY);
                BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(14, 2), touch.ScreenWidth);
                BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(16, 2), touch.ScreenHeight);
                BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(18, 2), touch.Pressure);
                BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(20, 2), touch.Buttons);
                return Result<byte[]>.Success(buf);
            }

            case MirrorKeyControlMessage key:
            {
                if (!Enum.IsDefined(key.Action))
                {
                    return Result<byte[]>.Failure(ErrorCode.InvalidArgument, "Invalid key action.");
                }

                if (key.AndroidKeyCode < 0)
                {
                    return Result<byte[]>.Failure(ErrorCode.ValidationFailed, "Android keycode cannot be negative.");
                }

                var buf = new byte[KeySize];
                buf[0] = (byte)MirrorControlMessageType.Key;
                buf[1] = (byte)key.Action;
                BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(2, 4), key.AndroidKeyCode);
                BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(6, 2), key.RepeatCount);
                BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(8, 4), key.MetaState);
                buf[12] = key.Flags;
                return Result<byte[]>.Success(buf);
            }

            case MirrorTextControlMessage text:
            {
                if (!TryEncodeBoundedUtf8(text.Text, "Control", out var utf8, out var error))
                {
                    return Result<byte[]>.Failure(error!);
                }

                var buf = new byte[5 + utf8.Length];
                buf[0] = (byte)MirrorControlMessageType.Text;
                BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(1, 4), (uint)utf8.Length);
                utf8.CopyTo(buf.AsSpan(5));
                return Result<byte[]>.Success(buf);
            }

            case MirrorSetClipboardControlMessage clip:
            {
                if (!TryEncodeBoundedUtf8(clip.Text, "Clipboard", out var utf8, out var error))
                {
                    return Result<byte[]>.Failure(error!);
                }

                var buf = new byte[6 + utf8.Length];
                buf[0] = (byte)MirrorControlMessageType.SetClipboard;
                buf[1] = clip.PasteAfterSet ? (byte)1 : (byte)0;
                BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(2, 4), (uint)utf8.Length);
                utf8.CopyTo(buf.AsSpan(6));
                return Result<byte[]>.Success(buf);
            }

            case MirrorDisplayPowerControlMessage power:
                return Result<byte[]>.Success([(byte)MirrorControlMessageType.SetDisplayPower, power.PowerOn ? (byte)1 : (byte)0]);

            default:
                return Result<byte[]>.Failure(ErrorCode.InvalidArgument, "Unsupported mirror control message.");
        }
    }

    private static bool TryEncodeBoundedUtf8(string? value, string fieldLabel, out byte[] utf8, out ErrorInfo? error)
    {
        utf8 = Encoding.UTF8.GetBytes(value ?? string.Empty);
        if (utf8.Length > CompanionProtocolConstants.MaxControlTextBytes)
        {
            error = new ErrorInfo(
                ErrorCode.ValidationFailed,
                $"{fieldLabel} text length ({utf8.Length} bytes) exceeds limit ({CompanionProtocolConstants.MaxControlTextBytes} bytes).");
            return false;
        }

        error = null;
        return true;
    }

    public static Result<MirrorControlMessage> Decode(ReadOnlySpan<byte> payload, out int bytesConsumed)
    {
        bytesConsumed = 0;
        if (payload.IsEmpty)
        {
            return Result<MirrorControlMessage>.Failure(ErrorCode.MalformedOutput, "Empty mirror control payload.");
        }

        var type = (MirrorControlMessageType)payload[0];
        switch (type)
        {
            case MirrorControlMessageType.Touch:
            {
                if (payload.Length < TouchSize)
                {
                    return Result<MirrorControlMessage>.Failure(ErrorCode.MalformedOutput, "Truncated touch control message.");
                }

                var action = (MirrorTouchAction)payload[1];
                if (!Enum.IsDefined(action))
                {
                    return Result<MirrorControlMessage>.Failure(ErrorCode.MalformedOutput, $"Unknown touch action 0x{payload[1]:X2}.");
                }

                var width = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(14, 2));
                var height = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(16, 2));
                if (width == 0 || height == 0)
                {
                    return Result<MirrorControlMessage>.Failure(ErrorCode.MalformedOutput, "Touch screen dimensions must be positive.");
                }

                bytesConsumed = TouchSize;
                return Result<MirrorControlMessage>.Success(new MirrorTouchControlMessage(
                    action,
                    BinaryPrimitives.ReadInt64BigEndian(payload.Slice(2, 8)),
                    BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(10, 2)),
                    BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(12, 2)),
                    width,
                    height,
                    BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(18, 2)),
                    BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(20, 2))));
            }

            case MirrorControlMessageType.Key:
            {
                if (payload.Length < KeySize)
                {
                    return Result<MirrorControlMessage>.Failure(ErrorCode.MalformedOutput, "Truncated key control message.");
                }

                var action = (MirrorKeyAction)payload[1];
                if (!Enum.IsDefined(action))
                {
                    return Result<MirrorControlMessage>.Failure(ErrorCode.MalformedOutput, $"Unknown key action 0x{payload[1]:X2}.");
                }

                var keyCode = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(2, 4));
                if (keyCode < 0)
                {
                    return Result<MirrorControlMessage>.Failure(ErrorCode.MalformedOutput, "Android keycode cannot be negative.");
                }

                bytesConsumed = KeySize;
                return Result<MirrorControlMessage>.Success(new MirrorKeyControlMessage(
                    action,
                    keyCode,
                    BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(6, 2)),
                    BinaryPrimitives.ReadInt32BigEndian(payload.Slice(8, 4)),
                    payload[12]));
            }

            case MirrorControlMessageType.Text:
            {
                if (payload.Length < 5)
                {
                    return Result<MirrorControlMessage>.Failure(ErrorCode.MalformedOutput, "Truncated text control header.");
                }

                var len = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(1, 4));
                if (len > CompanionProtocolConstants.MaxControlTextBytes)
                {
                    return Result<MirrorControlMessage>.Failure(ErrorCode.MalformedOutput, $"Control text length {len} exceeds limit.");
                }

                if (payload.Length < 5 + (int)len)
                {
                    return Result<MirrorControlMessage>.Failure(ErrorCode.MalformedOutput, "Truncated text control payload.");
                }

                bytesConsumed = 5 + (int)len;
                return Result<MirrorControlMessage>.Success(new MirrorTextControlMessage(
                    Encoding.UTF8.GetString(payload.Slice(5, (int)len))));
            }

            case MirrorControlMessageType.SetClipboard:
            {
                if (payload.Length < 6)
                {
                    return Result<MirrorControlMessage>.Failure(ErrorCode.MalformedOutput, "Truncated clipboard control header.");
                }

                if (payload[1] > 1)
                {
                    return Result<MirrorControlMessage>.Failure(ErrorCode.MalformedOutput, $"Invalid clipboard paste flag 0x{payload[1]:X2}.");
                }

                var len = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(2, 4));
                if (len > CompanionProtocolConstants.MaxControlTextBytes)
                {
                    return Result<MirrorControlMessage>.Failure(ErrorCode.MalformedOutput, $"Clipboard text length {len} exceeds limit.");
                }

                if (payload.Length < 6 + (int)len)
                {
                    return Result<MirrorControlMessage>.Failure(ErrorCode.MalformedOutput, "Truncated clipboard control payload.");
                }

                bytesConsumed = 6 + (int)len;
                return Result<MirrorControlMessage>.Success(new MirrorSetClipboardControlMessage(
                    payload[1] == 1,
                    Encoding.UTF8.GetString(payload.Slice(6, (int)len))));
            }

            case MirrorControlMessageType.SetDisplayPower:
            {
                if (payload.Length < PowerSize || payload[1] > 1)
                {
                    return Result<MirrorControlMessage>.Failure(ErrorCode.MalformedOutput, "Invalid display power control message.");
                }

                bytesConsumed = PowerSize;
                return Result<MirrorControlMessage>.Success(new MirrorDisplayPowerControlMessage(payload[1] == 1));
            }

            default:
                return Result<MirrorControlMessage>.Failure(
                    ErrorCode.MalformedOutput,
                    $"Unknown mirror control message type 0x{payload[0]:X2}.");
        }
    }
}
