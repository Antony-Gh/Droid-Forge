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

        Assert.True(CompanionRpcMethodCatalog.TryParse("companion.logs", out var logs));
        Assert.Equal(CompanionRpcMethod.CompanionLogs, logs);
        Assert.Equal("companion.logs", CompanionRpcMethodCatalog.ToWireName(logs));
        Assert.Equal(DeviceLockMode.Shared, CompanionRpcMethodCatalog.GetRequiredLockMode(logs));

        Assert.True(CompanionRpcMethodCatalog.TryParse("companion.telemetry", out var telemetry));
        Assert.Equal(CompanionRpcMethod.CompanionTelemetry, telemetry);
        Assert.Equal("companion.telemetry", CompanionRpcMethodCatalog.ToWireName(telemetry));
        Assert.Equal(DeviceLockMode.Shared, CompanionRpcMethodCatalog.GetRequiredLockMode(telemetry));

        Assert.True(CompanionRpcMethodCatalog.TryParse("clipboard.get", out var clipGet));
        Assert.Equal(CompanionRpcMethod.ClipboardGet, clipGet);
        Assert.Equal(DeviceLockMode.Shared, CompanionRpcMethodCatalog.GetRequiredLockMode(clipGet));

        Assert.True(CompanionRpcMethodCatalog.TryParse("clipboard.set", out var clipSet));
        Assert.Equal(CompanionRpcMethod.ClipboardSet, clipSet);
        Assert.Equal(DeviceLockMode.Exclusive, CompanionRpcMethodCatalog.GetRequiredLockMode(clipSet));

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

    [Fact]
    public void AudioStreamConfig_EncodeAndDecode_RoundTripsAvailableAndUnavailablePayloads()
    {
        Assert.True(AudioCodecNames.TryParse("aac", out var parsedAac));
        Assert.Equal(AudioCodec.Aac, parsedAac);
        Assert.True(AudioCodecNames.TryParse("audio/mp4a-latm", out var parsedAacMime));
        Assert.Equal(AudioCodec.Aac, parsedAacMime);
        Assert.True(AudioCodecNames.TryParse("OPUS", out var parsedOpus));
        Assert.Equal(AudioCodec.Opus, parsedOpus);
        Assert.True(AudioCodecNames.TryParse("audio/opus", out var parsedOpusMime));
        Assert.Equal(AudioCodec.Opus, parsedOpusMime);
        Assert.False(AudioCodecNames.TryParse("mp3", out _));
        Assert.Equal("aac", AudioCodecNames.ToWireName(AudioCodec.Aac));
        Assert.Equal("opus", AudioCodecNames.ToWireName(AudioCodec.Opus));

        var available = new AudioStreamConfig(
            Available: true,
            Codec: AudioCodec.Aac,
            Framing: AudioStreamConfig.AdtsFraming,
            SampleRateHz: 48_000,
            Channels: 2,
            BitsPerSample: 16);

        var encodedAvailable = AudioStreamConfig.EncodeConfigPayload(available);
        Assert.True(encodedAvailable.IsSuccess);
        var json = Encoding.UTF8.GetString(encodedAvailable.Value);
        Assert.Contains("\"available\":true", json, StringComparison.Ordinal);
        Assert.Contains("\"codec\":\"aac\"", json, StringComparison.Ordinal);
        Assert.Contains("\"framing\":\"adts\"", json, StringComparison.Ordinal);

        var decodedAvailable = AudioStreamConfig.DecodeConfigPayload(encodedAvailable.Value);
        Assert.True(decodedAvailable.IsSuccess);
        Assert.Equal(available, decodedAvailable.Value);

        var unavailable = new AudioStreamConfig(
            Available: false,
            Codec: AudioCodec.Unknown,
            Framing: string.Empty,
            SampleRateHz: 0,
            Channels: 0,
            BitsPerSample: 0,
            Reason: "CAPTURE_AUDIO_OUTPUT denied");

        var encodedUnavailable = AudioStreamConfig.EncodeConfigPayload(unavailable);
        Assert.True(encodedUnavailable.IsSuccess);
        var decodedUnavailable = AudioStreamConfig.DecodeConfigPayload(encodedUnavailable.Value);
        Assert.True(decodedUnavailable.IsSuccess);
        Assert.False(decodedUnavailable.Value.Available);
        Assert.Equal("CAPTURE_AUDIO_OUTPUT denied", decodedUnavailable.Value.Reason);

        var minimalUnavailable = AudioStreamConfig.DecodeConfigPayload(
            Encoding.UTF8.GetBytes("""{"available":false,"reason":"CAPTURE_AUDIO_OUTPUT denied"}"""));
        Assert.True(minimalUnavailable.IsSuccess);
        Assert.False(minimalUnavailable.Value.Available);
        Assert.Equal("CAPTURE_AUDIO_OUTPUT denied", minimalUnavailable.Value.Reason);

        // Malformed JSON, missing available, or invalid format when available == true
        Assert.Equal(ErrorCode.MalformedOutput, AudioStreamConfig.DecodeConfigPayload([]).Error?.Code);
        Assert.Equal(ErrorCode.MalformedOutput, AudioStreamConfig.DecodeConfigPayload("{not-json"u8).Error?.Code);
        Assert.Equal(ErrorCode.MalformedOutput, AudioStreamConfig.DecodeConfigPayload("[]"u8).Error?.Code);
        Assert.Equal(ErrorCode.MalformedOutput, AudioStreamConfig.DecodeConfigPayload("""{"codec":"aac"}"""u8).Error?.Code);
        Assert.Equal(
            ErrorCode.MalformedOutput,
            AudioStreamConfig.DecodeConfigPayload("""{"available":true,"codec":"aac","framing":"adts","sampleRate":1000,"channels":2,"bitsPerSample":16}"""u8).Error?.Code);
        Assert.Equal(
            ErrorCode.MalformedOutput,
            AudioStreamConfig.DecodeConfigPayload("""{"available":true,"codec":"aac","framing":"adts","sampleRate":48000,"channels":0,"bitsPerSample":16}"""u8).Error?.Code);

        // MirrorMediaHeader round-trips MirrorMediaKind.Audio for config and data frames
        var audioConfigHdr = new MirrorMediaHeader(MirrorMediaKind.Audio, MirrorMediaFlags.ConfigPacket, 0L, (uint)encodedAvailable.Value.Length);
        var encAudioConfigHdr = MirrorMediaHeader.Encode(audioConfigHdr);
        Assert.True(encAudioConfigHdr.IsSuccess);
        Assert.Equal(audioConfigHdr, MirrorMediaHeader.Decode(encAudioConfigHdr.Value).Value);

        var audioDataHdr = new MirrorMediaHeader(MirrorMediaKind.Audio, MirrorMediaFlags.None, 21_333L, 327u);
        var encAudioDataHdr = MirrorMediaHeader.Encode(audioDataHdr);
        Assert.True(encAudioDataHdr.IsSuccess);
        Assert.Equal(audioDataHdr, MirrorMediaHeader.Decode(encAudioDataHdr.Value).Value);
    }

    [Fact]
    public void AdtsFrameHelper_BuildsParsesAndValidatesSevenByteHeaders()
    {
        var headerRes = AdtsFrameHelper.BuildAdtsHeader(320, sampleRateHz: 48_000, channels: 2, audioObjectType: 2);
        Assert.True(headerRes.IsSuccess);
        Assert.Equal(new byte[] { 0xFF, 0xF1, 0x4C, 0x80, 0x28, 0xFF, 0xFC }, headerRes.Value);

        var rawPayload = Enumerable.Range(0, 320).Select(static i => (byte)(i & 0xFF)).ToArray();
        var wrapped = AdtsFrameHelper.WrapWithAdtsHeader(rawPayload, sampleRateHz: 48_000, channels: 2, audioObjectType: 2);
        Assert.True(wrapped.IsSuccess);
        Assert.Equal(327, wrapped.Value.Length);
        Assert.Equal(headerRes.Value, wrapped.Value[..7]);
        Assert.Equal(rawPayload, wrapped.Value[7..]);

        Assert.True(AdtsFrameHelper.TryParseAdtsHeader(wrapped.Value, out var frameLen, out var sampleRateHz, out var channels));
        Assert.Equal(327, frameLen);
        Assert.Equal(48_000, sampleRateHz);
        Assert.Equal(2, channels);

        Assert.Equal(ErrorCode.ValidationFailed, AdtsFrameHelper.BuildAdtsHeader(0).Error?.Code);
        Assert.Equal(ErrorCode.ValidationFailed, AdtsFrameHelper.BuildAdtsHeader(8185).Error?.Code);
        Assert.Equal(ErrorCode.ValidationFailed, AdtsFrameHelper.BuildAdtsHeader(320, sampleRateHz: 47_999).Error?.Code);
        Assert.Equal(ErrorCode.ValidationFailed, AdtsFrameHelper.BuildAdtsHeader(320, channels: 0).Error?.Code);
        Assert.Equal(ErrorCode.ValidationFailed, AdtsFrameHelper.BuildAdtsHeader(320, audioObjectType: 5).Error?.Code);

        Assert.False(AdtsFrameHelper.TryParseAdtsHeader([0xFF, 0xF1, 0x4C], out _, out _, out _));
        Assert.False(AdtsFrameHelper.TryParseAdtsHeader([0x00, 0xF1, 0x4C, 0x80, 0x28, 0xFF, 0xFC], out _, out _, out _));
    }
}
