using DroidForge.Core.Results;

namespace DroidForge.Core.Interfaces;

public enum MirrorRecordingState
{
    Idle = 0,
    Recording,
    Stopped,
    Error,
}

public sealed record MirrorRecordingStatus(
    MirrorRecordingState State,
    string? OutputPath,
    long BytesWritten,
    long PacketsWritten,
    string Description);

public sealed record MirrorRecordingResult(
    string OutputPath,
    long FileSizeBytes,
    long PacketsWritten);

/// <summary>
/// Out-of-process FFmpeg muxer recording live H.264/H.265 mirror packets directly into <c>.mp4</c> or
/// <c>.mkv</c> container files with stream copy (<c>-c:v copy</c>).
/// </summary>
public interface IMirrorVideoRecorder : IAsyncDisposable
{
    bool IsRecording { get; }

    string? OutputFilePath { get; }

    long BytesWritten { get; }

    long PacketsWritten { get; }

    Task<Result> StartAsync(
        string ffmpegExecutablePath,
        string codec,
        string outputFilePath,
        CancellationToken cancellationToken = default);

    Task<Result> FeedEncodedPacketAsync(
        ReadOnlyMemory<byte> encodedBytes,
        CancellationToken cancellationToken = default);

    Task<Result<MirrorRecordingResult>> StopAsync(CancellationToken cancellationToken = default);
}

public interface IMirrorVideoRecorderFactory
{
    IMirrorVideoRecorder Create();
}
