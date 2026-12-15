using DroidForge.Core.Results;

namespace DroidForge.Core.Interfaces;

/// <summary>Decoded top-down BGRA32 video frame ready for GPU/WriteableBitmap display.</summary>
public readonly record struct DecodedVideoFrame(
    int Width,
    int Height,
    int StrideBytes,
    ReadOnlyMemory<byte> BgraPixels);

/// <summary>
/// Decodes raw H.264 / H.265 elementary packets from the clean-room Android mirror server
/// into top-down BGRA32 video frames.
/// </summary>
public interface IMirrorVideoDecoder : IAsyncDisposable
{
    Task<Result> StartAsync(
        string ffmpegExecutablePath,
        string codec,
        Func<DecodedVideoFrame, ValueTask> onFrameDecoded,
        CancellationToken cancellationToken = default);

    Task<Result> FeedEncodedPacketAsync(
        ReadOnlyMemory<byte> encodedBytes,
        CancellationToken cancellationToken = default);
}

public interface IMirrorVideoDecoderFactory
{
    IMirrorVideoDecoder Create();
}
