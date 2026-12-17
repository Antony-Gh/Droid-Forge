using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Results;
using Microsoft.Extensions.Logging;

namespace DroidForge.Infrastructure.Mirror;

/// <summary>
/// Headless / no-op fallback <see cref="IMirrorAudioSink"/> used when no host audio backend is active
/// or when running on an unsupported OS platform.
/// </summary>
public sealed class NullMirrorAudioSink(string reason = "No host audio output backend active") : IMirrorAudioSink
{
    public bool IsAudioOutputActive => false;

    public string MechanismDescription { get; } = string.IsNullOrWhiteSpace(reason)
        ? "No host audio output backend active"
        : reason;

    public Task<Result> StartAsync(
        int sampleRateHz,
        int channels,
        int bitsPerSample,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result.Success());

    public ValueTask<Result> WritePcmAsync(
        ReadOnlyMemory<byte> pcmBytes,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(Result.Success());

    public Task StopAsync() => Task.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>Shared PCM format and chunk validation helpers for cross-platform <see cref="IMirrorAudioSink"/> implementations.</summary>
internal static class MirrorAudioSinkValidation
{
    internal static Result ValidateFormat(int sampleRateHz, int channels, int bitsPerSample)
    {
        if (sampleRateHz <= 0)
        {
            return Result.Failure(
                ErrorCode.ValidationFailed,
                $"Audio sample rate must be positive (got {sampleRateHz} Hz).");
        }

        if (channels is < 1 or > 8)
        {
            return Result.Failure(
                ErrorCode.ValidationFailed,
                $"Audio channel count must be between 1 and 8 (got {channels}).");
        }

        if (bitsPerSample != 16)
        {
            return Result.Failure(
                ErrorCode.ValidationFailed,
                $"Only 16-bit signed PCM audio is supported (got {bitsPerSample} bits per sample).");
        }

        var blockAlign = channels * (bitsPerSample / 8);
        if ((long)sampleRateHz * blockAlign > uint.MaxValue)
        {
            return Result.Failure(
                ErrorCode.ValidationFailed,
                $"Audio byte rate exceeds 32-bit PCM descriptor bounds (rate={sampleRateHz}, channels={channels}).");
        }

        return Result.Success();
    }

    internal static Result ValidatePcmChunk(ReadOnlyMemory<byte> pcmBytes, int blockAlign)
    {
        if (blockAlign <= 0)
        {
            return Result.Failure(ErrorCode.ValidationFailed, "Audio frame alignment must be positive.");
        }

        if (pcmBytes.Length % blockAlign != 0)
        {
            return Result.Failure(
                ErrorCode.ValidationFailed,
                $"PCM chunk length ({pcmBytes.Length} bytes) must be aligned to {blockAlign}-byte sample frames.");
        }

        return Result.Success();
    }
}

/// <summary>Selects the OS-native <see cref="IMirrorAudioSink"/> backend for the current host platform.</summary>
public sealed class MirrorAudioSinkFactory(
    ILoggerFactory loggerFactory,
    IChildProcessRegistry? childProcessRegistry = null) : IMirrorAudioSinkFactory
{
    private readonly ILoggerFactory _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
    private readonly IChildProcessRegistry? _childProcessRegistry = childProcessRegistry;

    public IMirrorAudioSink CreateForCurrentPlatform()
    {
        if (OperatingSystem.IsWindows())
        {
            return new WindowsWaveOutAudioSink(_loggerFactory.CreateLogger<WindowsWaveOutAudioSink>());
        }

        if (OperatingSystem.IsMacOS())
        {
            return new MacOsAudioQueueAudioSink(_loggerFactory.CreateLogger<MacOsAudioQueueAudioSink>());
        }

        if (OperatingSystem.IsLinux())
        {
            return new LinuxAudioSink(_loggerFactory.CreateLogger<LinuxAudioSink>(), _childProcessRegistry);
        }

        return new NullMirrorAudioSink();
    }
}
