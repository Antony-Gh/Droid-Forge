using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using DroidForge.Core.Enums;
using DroidForge.Core.Protocols;
using DroidForge.Core.ValueObjects;
using Xunit;

namespace DroidForge.Core.Tests;

public sealed class CompanionProtocolTests
{
    [Fact]
    public void CompanionToken_GeneratesValidHex_RedactsToString_AndVerifiesHmacProofs()
    {
        var token = CompanionToken.Generate();
        Assert.Equal("••••••", token.ToString());
        Assert.Equal(CompanionToken.HexLength, token.ExposeSecret().Length);
        Assert.True(CompanionToken.TryCreate(token.ExposeSecret().ToLowerInvariant(), out var parsed));
        Assert.Equal(token.ExposeSecret(), parsed!.Value.ExposeSecret());

        Assert.False(CompanionToken.TryCreate(null, out _));
        Assert.False(CompanionToken.TryCreate("abcd", out _));
        Assert.False(CompanionToken.TryCreate(new string('Z', CompanionToken.HexLength), out _));

        var serverNonce = RandomNumberGenerator.GetBytes(32);
        var clientNonce = RandomNumberGenerator.GetBytes(32);
        var proof = token.ComputeAuthProof(serverNonce, clientNonce, "companion");

        Assert.True(token.VerifyAuthProof(serverNonce, clientNonce, "companion", proof));
        Assert.False(token.VerifyAuthProof(serverNonce, clientNonce, "mirror", proof));

        proof[0] ^= 0xFF;
        Assert.False(token.VerifyAuthProof(serverNonce, clientNonce, "companion", proof));
        Assert.False(token.VerifyAuthProof(serverNonce, clientNonce, "companion", [1, 2, 3]));
    }

    [Fact]
    public void CompanionRpcMethodCatalog_AllowsOnlyAllowlistedVerbsAndMapsLockModes()
    {
        Assert.True(CompanionRpcMethodCatalog.TryParse("companion.ping", out var ping));
        Assert.Equal(CompanionRpcMethod.CompanionPing, ping);
        Assert.Equal("companion.ping", CompanionRpcMethodCatalog.ToWireName(ping));
        Assert.Equal(DeviceLockMode.Shared, CompanionRpcMethodCatalog.GetRequiredLockMode(ping));

        Assert.True(CompanionRpcMethodCatalog.TryParse("pim.contacts.export", out var contacts));
        Assert.Equal(DeviceLockMode.Shared, CompanionRpcMethodCatalog.GetRequiredLockMode(contacts));

        Assert.True(CompanionRpcMethodCatalog.TryParse("backup.stream", out var backup));
        Assert.Equal(DeviceLockMode.Exclusive, CompanionRpcMethodCatalog.GetRequiredLockMode(backup));

        Assert.True(CompanionRpcMethodCatalog.TryParse("mirror.start", out var mirror));
        Assert.Equal(DeviceLockMode.Exclusive, CompanionRpcMethodCatalog.GetRequiredLockMode(mirror));

        Assert.False(CompanionRpcMethodCatalog.TryParse(null, out _));
        Assert.False(CompanionRpcMethodCatalog.TryParse("shell.exec", out _));
        Assert.False(CompanionRpcMethodCatalog.TryParse("adb.shell", out _));
        Assert.False(CompanionRpcMethodCatalog.TryParse("COMPANION.PING", out _));
    }

    [Fact]
    public void CompanionFrameCodec_RoundTripsValidFramesAndRejectsCorruptOrOversizedInput()
    {
        var payload = Encoding.UTF8.GetBytes("""{"method":"companion.capabilities"}""");
        var encodeRes = CompanionFrameCodec.Encode(new CompanionFrame(CompanionFrameType.RpcRequest, payload));
        Assert.True(encodeRes.IsSuccess);

        // Partial prefix -> incomplete (false) without error
        var partialRes = CompanionFrameCodec.TryDecode(encodeRes.Value.AsSpan(0, 6), out var partialFrame, out var partialConsumed);
        Assert.True(partialRes.IsSuccess);
        Assert.False(partialRes.Value);
        Assert.Null(partialFrame);
        Assert.Equal(0, partialConsumed);

        var decodeRes = CompanionFrameCodec.TryDecode(encodeRes.Value, out var decoded, out var consumed);
        Assert.True(decodeRes.IsSuccess);
        Assert.True(decodeRes.Value);
        Assert.NotNull(decoded);
        Assert.Equal(CompanionFrameType.RpcRequest, decoded!.Type);
        Assert.Equal(payload, decoded.Payload.ToArray());
        Assert.Equal(encodeRes.Value.Length, consumed);

        // Zero or negative frame length -> MalformedOutput
        var badLen = new byte[8];
        BinaryPrimitives.WriteInt32BigEndian(badLen, 0);
        Assert.Equal(ErrorCode.MalformedOutput, CompanionFrameCodec.TryDecode(badLen, out _, out _).Error?.Code);

        // Unknown frame type -> MalformedOutput
        var badType = new byte[] { 0, 0, 0, 1, 0x77 };
        Assert.Equal(ErrorCode.MalformedOutput, CompanionFrameCodec.TryDecode(badType, out _, out _).Error?.Code);

        // BinaryChunk exceeding MaxBinaryChunkBytes rejected cleanly on Encode & TryDecode
        var oversizedChunk = new byte[CompanionProtocolConstants.MaxBinaryChunkBytes + 1];
        Assert.Equal(
            ErrorCode.ValidationFailed,
            CompanionFrameCodec.Encode(new CompanionFrame(CompanionFrameType.BinaryChunk, oversizedChunk)).Error?.Code);

        var oversizedWire = new byte[5];
        BinaryPrimitives.WriteInt32BigEndian(oversizedWire, CompanionProtocolConstants.MaxBinaryChunkBytes + 2);
        oversizedWire[4] = (byte)CompanionFrameType.BinaryChunk;
        Assert.Equal(ErrorCode.MalformedOutput, CompanionFrameCodec.TryDecode(oversizedWire, out _, out _).Error?.Code);
    }

    [Fact]
    public void MirrorMediaHeader_RoundTripsAndRejectsBadMagicNegativePtsOrOversizedPayloads()
    {
        var hdr = new MirrorMediaHeader(
            MirrorMediaKind.Video,
            MirrorMediaFlags.ConfigPacket | MirrorMediaFlags.KeyFrame,
            123_456_789L,
            65_536u);

        var encoded = MirrorMediaHeader.Encode(hdr);
        Assert.True(encoded.IsSuccess);
        Assert.Equal(CompanionProtocolConstants.MirrorMediaHeaderSize, encoded.Value.Length);

        var decoded = MirrorMediaHeader.Decode(encoded.Value);
        Assert.True(decoded.IsSuccess);
        Assert.Equal(hdr, decoded.Value);

        var badMagic = encoded.Value.ToArray();
        badMagic[0] = 0x00;
        Assert.Equal(ErrorCode.MalformedOutput, MirrorMediaHeader.Decode(badMagic).Error?.Code);

        Assert.Equal(
            ErrorCode.ValidationFailed,
            MirrorMediaHeader.Encode(hdr with { PtsMicroseconds = -1 }).Error?.Code);

        Assert.Equal(
            ErrorCode.ValidationFailed,
            MirrorMediaHeader.Encode(hdr with { PayloadSize = CompanionProtocolConstants.MaxMediaPacketBytes + 1 }).Error?.Code);
    }

    [Fact]
    public void MirrorControlCodec_RoundTripsAllMessagesAndRejectsMalformedOrOversizedPayloads()
    {
        MirrorControlMessage[] messages =
        [
            new MirrorTouchControlMessage(MirrorTouchAction.Down, 0L, 32768, 16384, 1080, 2400, 65535, 1),
            new MirrorKeyControlMessage(MirrorKeyAction.Down, 26, 0, 1, 0x02),
            new MirrorTextControlMessage("Hello DroidForge 🚀"),
            new MirrorSetClipboardControlMessage(true, "Copied clip"),
            new MirrorDisplayPowerControlMessage(false),
        ];

        foreach (var msg in messages)
        {
            var enc = MirrorControlCodec.Encode(msg);
            Assert.True(enc.IsSuccess);

            var dec = MirrorControlCodec.Decode(enc.Value, out var consumed);
            Assert.True(dec.IsSuccess);
            Assert.Equal(enc.Value.Length, consumed);
            Assert.Equal(msg, dec.Value);
        }

        // Zero screen dimensions rejected
        Assert.Equal(
            ErrorCode.ValidationFailed,
            MirrorControlCodec.Encode(new MirrorTouchControlMessage(MirrorTouchAction.Move, 1, 0, 0, 0, 100, 0, 0)).Error?.Code);

        // Oversized text rejected
        var huge = new string('A', CompanionProtocolConstants.MaxControlTextBytes + 1);
        Assert.Equal(ErrorCode.ValidationFailed, MirrorControlCodec.Encode(new MirrorTextControlMessage(huge)).Error?.Code);

        // Malformed power flag rejected
        Assert.Equal(ErrorCode.MalformedOutput, MirrorControlCodec.Decode([0x05, 0x09], out _).Error?.Code);
        Assert.Equal(ErrorCode.MalformedOutput, MirrorControlCodec.Decode([], out _).Error?.Code);
    }
}
