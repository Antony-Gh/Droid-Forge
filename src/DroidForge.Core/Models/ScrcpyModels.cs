namespace DroidForge.Core.Models;

/// <summary>Options controlling external <c>scrcpy</c> screen mirroring and recording.</summary>
public sealed record ScrcpyLaunchOptions
{
    /// <summary>Maximum video dimension (width or height in pixels). Null or 0 uses native resolution.</summary>
    public int? MaxSize { get; init; } = 1280;

    /// <summary>Maximum frame rate cap (frames per second). Null or 0 leaves uncapped.</summary>
    public int? MaxFps { get; init; } = 60;

    /// <summary>Target H.264/H.265 bitrate in Mbps. Null uses scrcpy's default (8 Mbps).</summary>
    public int? BitRateMbps { get; init; } = 8;

    /// <summary>Keep device awake while mirroring over USB (<c>--stay-awake</c>).</summary>
    public bool StayAwake { get; init; } = true;

    /// <summary>Turn the physical device screen off while mirroring (<c>--turn-screen-off</c>).</summary>
    public bool TurnScreenOff { get; init; }

    /// <summary>Disable remote touch/keyboard input control (<c>--no-control</c>).</summary>
    public bool ReadOnly { get; init; }

    /// <summary>Pin the mirroring window on top of other host windows (<c>--always-on-top</c>).</summary>
    public bool AlwaysOnTop { get; init; }

    /// <summary>Optional local <c>.mp4</c> or <c>.mkv</c> output path for <c>--record</c>.</summary>
    public string? RecordFilePath { get; init; }
}

/// <summary>Metadata representing an active external <c>scrcpy</c> child process.</summary>
public sealed record ScrcpySessionInfo(
    int ProcessId,
    string Serial,
    string ExecutablePath,
    bool IsRecording,
    string? RecordFilePath,
    DateTimeOffset StartedAt);
