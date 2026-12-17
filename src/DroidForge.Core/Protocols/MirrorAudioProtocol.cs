using System.Buffers;
using System.Text.Json;
using DroidForge.Core.Enums;
using DroidForge.Core.Results;

namespace DroidForge.Core.Protocols;

/// <summary>Supported encoded audio codecs carried in DFCP/1 <see cref="MirrorMediaKind.Audio"/> streams.</summary>
public enum AudioCodec
{
    Unknown = 0,
    Aac = 1,
    Opus = 2,
}

/// <summary>Canonical wire names and MIME aliases for DFCP/1 audio codecs.</summary>
public static class AudioCodecNames
{
    public const string Aac = "aac";
    public const string Opus = "opus";

    public static bool TryParse(string? value, out AudioCodec codec)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            codec = AudioCodec.Unknown;
            return false;
        }

        switch (value.Trim().ToLowerInvariant())
        {
            case Aac:
            case "audio/mp4a-latm":
                codec = AudioCodec.Aac;
                return true;

            case Opus:
            case "audio/opus":
                codec = AudioCodec.Opus;
                return true;

            default:
                codec = AudioCodec.Unknown;
                return false;
        }
    }

    public static string ToWireName(AudioCodec codec) => codec switch
    {
        AudioCodec.Aac => Aac,
        AudioCodec.Opus => Opus,
        AudioCodec.Unknown => "unknown",
        _ => throw new ArgumentOutOfRangeException(nameof(codec), codec, "Unsupported audio codec."),
    };
}

/// <summary>
/// Stream metadata carried inside the initial <see cref="MirrorMediaKind.Audio"/> +
/// <see cref="MirrorMediaFlags.ConfigPacket"/> JSON payload.
/// </summary>
public sealed record AudioStreamConfig(
    bool Available,
    AudioCodec Codec,
    string Framing,
    int SampleRateHz,
    int Channels,
    int BitsPerSample,
    string? Reason = null)
{
    public const int DefaultSampleRateHz = 48_000;
    public const int DefaultChannels = 2;
    public const int DefaultBitsPerSample = 16;
    public const string AdtsFraming = "adts";
    public const string RawFraming = "raw";

    public static Result<byte[]> EncodeConfigPayload(AudioStreamConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (!Enum.IsDefined(config.Codec))
        {
            return Result<byte[]>.Failure(ErrorCode.InvalidArgument, $"Unknown audio codec {(int)config.Codec}.");
        }

        if (config.Available)
        {
            if (config.Codec == AudioCodec.Unknown)
            {
                return Result<byte[]>.Failure(ErrorCode.ValidationFailed, "Audio codec must be specified when stream is available.");
            }

            if (string.IsNullOrWhiteSpace(config.Framing))
            {
                return Result<byte[]>.Failure(ErrorCode.ValidationFailed, "Audio framing must be specified when stream is available.");
            }

            if (!IsValidFormat(config.SampleRateHz, config.Channels, config.BitsPerSample, out var validationError))
            {
                return Result<byte[]>.Failure(ErrorCode.ValidationFailed, validationError);
            }
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteBoolean("available", config.Available);
            writer.WriteString("codec", AudioCodecNames.ToWireName(config.Codec));
            writer.WriteString("framing", config.Framing ?? string.Empty);
            writer.WriteNumber("sampleRate", config.SampleRateHz);
            writer.WriteNumber("channels", config.Channels);
            writer.WriteNumber("bitsPerSample", config.BitsPerSample);
            if (!string.IsNullOrWhiteSpace(config.Reason))
            {
                writer.WriteString("reason", config.Reason);
            }

            writer.WriteEndObject();
        }

        return Result<byte[]>.Success(buffer.WrittenSpan.ToArray());
    }

    public static Result<AudioStreamConfig> DecodeConfigPayload(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty)
        {
            return Result<AudioStreamConfig>.Failure(ErrorCode.MalformedOutput, "Empty audio stream config payload.");
        }

        try
        {
            using var doc = JsonDocument.Parse(payload.ToArray());
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Result<AudioStreamConfig>.Failure(ErrorCode.MalformedOutput, "Audio stream config payload must be a JSON object.");
            }

            if (!root.TryGetProperty("available", out var availableProp)
                || (availableProp.ValueKind != JsonValueKind.True && availableProp.ValueKind != JsonValueKind.False))
            {
                return Result<AudioStreamConfig>.Failure(ErrorCode.MalformedOutput, "Audio stream config is missing boolean 'available' field.");
            }

            var available = availableProp.GetBoolean();

            string? reason = null;
            if (root.TryGetProperty("reason", out var reasonProp))
            {
                if (reasonProp.ValueKind == JsonValueKind.String)
                {
                    var text = reasonProp.GetString();
                    reason = string.IsNullOrWhiteSpace(text) ? null : text;
                }
                else if (reasonProp.ValueKind != JsonValueKind.Null)
                {
                    return Result<AudioStreamConfig>.Failure(ErrorCode.MalformedOutput, "Audio stream config 'reason' must be a string.");
                }
            }

            var codec = AudioCodec.Unknown;
            if (root.TryGetProperty("codec", out var codecProp))
            {
                if (codecProp.ValueKind == JsonValueKind.String)
                {
                    AudioCodecNames.TryParse(codecProp.GetString(), out codec);
                }
                else if (codecProp.ValueKind != JsonValueKind.Null)
                {
                    return Result<AudioStreamConfig>.Failure(ErrorCode.MalformedOutput, "Audio stream config 'codec' must be a string.");
                }
            }

            var framing = string.Empty;
            if (root.TryGetProperty("framing", out var framingProp))
            {
                if (framingProp.ValueKind == JsonValueKind.String)
                {
                    framing = framingProp.GetString() ?? string.Empty;
                }
                else if (framingProp.ValueKind != JsonValueKind.Null)
                {
                    return Result<AudioStreamConfig>.Failure(ErrorCode.MalformedOutput, "Audio stream config 'framing' must be a string.");
                }
            }

            var sampleRate = DefaultSampleRateHz;
            if (root.TryGetProperty("sampleRate", out var sampleRateProp))
            {
                if (sampleRateProp.ValueKind == JsonValueKind.Number && sampleRateProp.TryGetInt32(out var parsedRate))
                {
                    sampleRate = parsedRate;
                }
                else if (available || sampleRateProp.ValueKind != JsonValueKind.Null)
                {
                    return Result<AudioStreamConfig>.Failure(ErrorCode.MalformedOutput, "Audio stream config 'sampleRate' must be an integer.");
                }
            }
            else if (available)
            {
                return Result<AudioStreamConfig>.Failure(ErrorCode.MalformedOutput, "Audio stream config is missing 'sampleRate'.");
            }

            var channels = DefaultChannels;
            if (root.TryGetProperty("channels", out var channelsProp))
            {
                if (channelsProp.ValueKind == JsonValueKind.Number && channelsProp.TryGetInt32(out var parsedChannels))
                {
                    channels = parsedChannels;
                }
                else if (available || channelsProp.ValueKind != JsonValueKind.Null)
                {
                    return Result<AudioStreamConfig>.Failure(ErrorCode.MalformedOutput, "Audio stream config 'channels' must be an integer.");
                }
            }
            else if (available)
            {
                return Result<AudioStreamConfig>.Failure(ErrorCode.MalformedOutput, "Audio stream config is missing 'channels'.");
            }

            var bitsPerSample = DefaultBitsPerSample;
            if (root.TryGetProperty("bitsPerSample", out var bitsProp))
            {
                if (bitsProp.ValueKind == JsonValueKind.Number && bitsProp.TryGetInt32(out var parsedBits))
                {
                    bitsPerSample = parsedBits;
                }
                else if (available || bitsProp.ValueKind != JsonValueKind.Null)
                {
                    return Result<AudioStreamConfig>.Failure(ErrorCode.MalformedOutput, "Audio stream config 'bitsPerSample' must be an integer.");
                }
            }
            else if (available)
            {
                return Result<AudioStreamConfig>.Failure(ErrorCode.MalformedOutput, "Audio stream config is missing 'bitsPerSample'.");
            }

            if (available)
            {
                if (codec == AudioCodec.Unknown)
                {
                    return Result<AudioStreamConfig>.Failure(ErrorCode.MalformedOutput, "Audio stream config has missing or unsupported 'codec'.");
                }

                if (string.IsNullOrWhiteSpace(framing))
                {
                    return Result<AudioStreamConfig>.Failure(ErrorCode.MalformedOutput, "Audio stream config is missing 'framing'.");
                }

                if (!IsValidFormat(sampleRate, channels, bitsPerSample, out var validationError))
                {
                    return Result<AudioStreamConfig>.Failure(ErrorCode.MalformedOutput, validationError);
                }
            }

            return Result<AudioStreamConfig>.Success(
                new AudioStreamConfig(available, codec, framing, sampleRate, channels, bitsPerSample, reason));
        }
        catch (JsonException ex)
        {
            return Result<AudioStreamConfig>.Failure(ErrorCode.MalformedOutput, $"Malformed audio stream config JSON: {ex.Message}");
        }
    }

    private static bool IsValidFormat(int sampleRateHz, int channels, int bitsPerSample, out string error)
    {
        if (sampleRateHz is < 8_000 or > 384_000)
        {
            error = $"Audio sample rate {sampleRateHz} Hz is outside valid range [8000, 384000].";
            return false;
        }

        if (channels is < 1 or > 8)
        {
            error = $"Audio channel count {channels} is outside valid range [1, 8].";
            return false;
        }

        if (bitsPerSample is not (8 or 16 or 24 or 32))
        {
            error = $"Audio bit depth {bitsPerSample} must be one of 8, 16, 24, or 32.";
            return false;
        }

        error = string.Empty;
        return true;
    }
}

/// <summary>7-byte MPEG-4 ADTS header builder and parser for raw AAC-LC frames.</summary>
public static class AdtsFrameHelper
{
    public const int AdtsHeaderSize = 7;
    private const int MaxAdtsFrameLength = 8191; // 13-bit field

    private static readonly int[] SamplingRates =
    [
        96_000, 88_200, 64_000, 48_000,
        44_100, 32_000, 24_000, 22_050,
        16_000, 12_000, 11_025, 8_000,
        7_350,
    ];

    public static int GetSamplingFrequencyIndex(int sampleRateHz) => sampleRateHz switch
    {
        96_000 => 0,
        88_200 => 1,
        64_000 => 2,
        48_000 => 3,
        44_100 => 4,
        32_000 => 5,
        24_000 => 6,
        22_050 => 7,
        16_000 => 8,
        12_000 => 9,
        11_025 => 10,
        8_000 => 11,
        7_350 => 12,
        _ => -1,
    };

    public static Result<byte[]> BuildAdtsHeader(
        int rawAacPayloadLength,
        int sampleRateHz = AudioStreamConfig.DefaultSampleRateHz,
        int channels = AudioStreamConfig.DefaultChannels,
        int audioObjectType = 2)
    {
        if (rawAacPayloadLength <= 0)
        {
            return Result<byte[]>.Failure(ErrorCode.ValidationFailed, "Raw AAC payload length must be positive.");
        }

        var frameLength = AdtsHeaderSize + rawAacPayloadLength;
        if (frameLength > MaxAdtsFrameLength)
        {
            return Result<byte[]>.Failure(
                ErrorCode.ValidationFailed,
                $"ADTS frame length ({frameLength} bytes) exceeds 13-bit maximum ({MaxAdtsFrameLength} bytes).");
        }

        if (channels is < 1 or > 7)
        {
            return Result<byte[]>.Failure(ErrorCode.ValidationFailed, $"ADTS channel count {channels} must be in [1, 7].");
        }

        if (audioObjectType is < 1 or > 4)
        {
            return Result<byte[]>.Failure(ErrorCode.ValidationFailed, $"ADTS audio object type {audioObjectType} must be in [1, 4].");
        }

        var freqIdx = GetSamplingFrequencyIndex(sampleRateHz);
        if (freqIdx < 0)
        {
            return Result<byte[]>.Failure(ErrorCode.ValidationFailed, $"Unsupported ADTS sample rate {sampleRateHz} Hz.");
        }

        var profile = audioObjectType - 1;
        var header = new byte[AdtsHeaderSize];
        header[0] = 0xFF;
        header[1] = 0xF1; // syncword 0xF, MPEG-4 ID=0, layer=00, protection_absent=1
        header[2] = (byte)((profile << 6) | (freqIdx << 2) | ((channels >> 2) & 0x01));
        header[3] = (byte)(((channels & 0x03) << 6) | ((frameLength >> 11) & 0x03));
        header[4] = (byte)((frameLength >> 3) & 0xFF);
        header[5] = (byte)(((frameLength & 0x07) << 5) | 0x1F); // fullness[10:6] = 0x1F
        header[6] = 0xFC; // fullness[5:0] = 0x3F << 2, number_of_raw_data_blocks_in_frame = 0
        return Result<byte[]>.Success(header);
    }

    public static Result<byte[]> WrapWithAdtsHeader(
        ReadOnlySpan<byte> rawAacPayload,
        int sampleRateHz = AudioStreamConfig.DefaultSampleRateHz,
        int channels = AudioStreamConfig.DefaultChannels,
        int audioObjectType = 2)
    {
        var headerRes = BuildAdtsHeader(rawAacPayload.Length, sampleRateHz, channels, audioObjectType);
        if (!headerRes.IsSuccess)
        {
            return Result<byte[]>.Failure(headerRes.Error);
        }

        var frame = new byte[AdtsHeaderSize + rawAacPayload.Length];
        headerRes.Value.CopyTo(frame, 0);
        rawAacPayload.CopyTo(frame.AsSpan(AdtsHeaderSize));
        return Result<byte[]>.Success(frame);
    }

    public static bool TryParseAdtsHeader(
        ReadOnlySpan<byte> frame,
        out int frameLength,
        out int sampleRateHz,
        out int channels)
    {
        frameLength = 0;
        sampleRateHz = 0;
        channels = 0;

        if (frame.Length < AdtsHeaderSize || frame[0] != 0xFF || (frame[1] & 0xF6) != 0xF0)
        {
            return false;
        }

        var freqIdx = (frame[2] >> 2) & 0x0F;
        if (freqIdx >= SamplingRates.Length)
        {
            return false;
        }

        var parsedChannels = ((frame[2] & 0x01) << 2) | ((frame[3] >> 6) & 0x03);
        if (parsedChannels is < 1 or > 7)
        {
            return false;
        }

        var parsedFrameLength = ((frame[3] & 0x03) << 11) | (frame[4] << 3) | ((frame[5] >> 5) & 0x07);
        var minHeaderSize = (frame[1] & 0x01) == 0 ? 9 : AdtsHeaderSize;
        if (parsedFrameLength < minHeaderSize)
        {
            return false;
        }

        frameLength = parsedFrameLength;
        sampleRateHz = SamplingRates[freqIdx];
        channels = parsedChannels;
        return true;
    }
}
