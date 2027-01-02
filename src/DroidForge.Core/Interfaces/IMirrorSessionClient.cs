using DroidForge.Core.Protocols;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Core.Interfaces;

/// <summary>Validated launch options for DroidForge's clean-room Android mirroring server.</summary>
public sealed record CleanMirrorStartOptions(
    int MaxSize = 1280,
    int MaxFps = 60,
    int VideoBitrateBps = 8_000_000,
    string VideoCodec = "h264",
    bool IncludeAudio = true,
    string AudioCodec = "aac",
    string? VirtualDisplaySpec = null);

/// <summary>Single decoded media access unit framed by <see cref="MirrorMediaHeader"/>.</summary>
public readonly record struct MirrorMediaPacket(
    MirrorMediaKind Kind,
    MirrorMediaFlags Flags,
    long PtsMicroseconds,
    ReadOnlyMemory<byte> Payload);

/// <summary>Active authenticated DFCP v1 clean-room mirroring stream and binary input channel.</summary>
public interface IMirrorSession : IAsyncDisposable
{
    DeviceSerial DeviceSerial { get; }

    int LocalForwardPort { get; }

    Task<Result> SendControlAsync(MirrorControlMessage message, CancellationToken cancellationToken = default);

    Task<Result> ReadMediaPacketsAsync(
        Func<MirrorMediaPacket, CancellationToken, ValueTask> onPacket,
        CancellationToken cancellationToken = default);
}

/// <summary>Opens authenticated DFCP v1 clean-room mirroring sessions over ADB loopback forwarding.</summary>
public interface IMirrorSessionClient
{
    Task<Result<IMirrorSession>> OpenSessionAsync(
        DeviceSerial serial,
        string baseApkPath,
        CompanionToken token,
        CleanMirrorStartOptions? options = null,
        CancellationToken cancellationToken = default);
}
