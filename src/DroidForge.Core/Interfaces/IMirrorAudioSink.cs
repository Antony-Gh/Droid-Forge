using DroidForge.Core.Results;

namespace DroidForge.Core.Interfaces;

/// <summary>Live state of clean-room mirror audio capture/playback on the workstation host.</summary>
public enum MirrorAudioState
{
    Disabled = 0,
    WaitingForStream = 1,
    Active = 2,
    Muted = 3,
    Unavailable = 4,
}

/// <summary>Observable status snapshot for mirror audio playback and host sink capability.</summary>
public sealed record MirrorAudioStatus(
    MirrorAudioState State,
    bool IsAudioActive,
    bool IsMuted,
    float Volume,
    string Description,
    string? SinkMechanism = null);

/// <summary>Cross-platform PCM audio playback sink for decoded mirror audio chunks.</summary>
public interface IMirrorAudioSink : IAsyncDisposable
{
    bool IsAudioOutputActive { get; }

    string MechanismDescription { get; }

    Task<Result> StartAsync(
        int sampleRateHz,
        int channels,
        int bitsPerSample,
        CancellationToken cancellationToken = default);

    ValueTask<Result> WritePcmAsync(
        ReadOnlyMemory<byte> pcmBytes,
        CancellationToken cancellationToken = default);

    Task StopAsync();
}

public interface IMirrorAudioSinkFactory
{
    IMirrorAudioSink CreateForCurrentPlatform();
}
