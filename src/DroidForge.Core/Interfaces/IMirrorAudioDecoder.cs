using DroidForge.Core.Protocols;
using DroidForge.Core.Results;

namespace DroidForge.Core.Interfaces;

/// <summary>Decoded signed 16-bit little-endian interleaved PCM audio chunk.</summary>
public readonly record struct DecodedAudioChunk(
    int SampleRateHz,
    int Channels,
    int BitsPerSample,
    ReadOnlyMemory<byte> PcmBytes);

/// <summary>
/// Decodes DFCP/1 <see cref="MirrorMediaKind.Audio"/> encoded packets into interleaved PCM chunks.
/// </summary>
public interface IMirrorAudioDecoder : IAsyncDisposable
{
    Task<Result> StartAsync(
        string ffmpegExecutablePath,
        AudioStreamConfig streamConfig,
        Func<DecodedAudioChunk, ValueTask> onAudioDecoded,
        CancellationToken cancellationToken = default);

    Task<Result> FeedEncodedPacketAsync(
        ReadOnlyMemory<byte> encodedBytes,
        CancellationToken cancellationToken = default);
}

public interface IMirrorAudioDecoderFactory
{
    IMirrorAudioDecoder Create();
}
