using System.Text.RegularExpressions;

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

    /// <summary>Disable audio forwarding (<c>--no-audio</c>, scrcpy 2.0+).</summary>
    public bool DisableAudio { get; init; }

    /// <summary>Launch scrcpy on a virtual display (<c>--new-display</c>, scrcpy 3.0+).</summary>
    public bool UseVirtualDisplay { get; init; }

    /// <summary>Optional virtual display geometry (<c>WIDTHxHEIGHT</c> or <c>WIDTHxHEIGHT/DPI</c>, e.g. <c>1920x1080</c>).</summary>
    public string? VirtualDisplaySpec { get; init; }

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

/// <summary>Version-gating and virtual-display spec helpers for external <c>scrcpy</c> invocations.</summary>
public static partial class ScrcpyCompatibility
{
    public static bool TryParseVersion(string? rawVersion, out Version? parsed)
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(rawVersion))
        {
            return false;
        }

        var match = SemVerPrefixRegex().Match(rawVersion.Trim());
        if (!match.Success)
        {
            return false;
        }

        if (Version.TryParse(match.Value, out var ver))
        {
            parsed = ver;
            return true;
        }

        return false;
    }

    public static bool SupportsNoAudio(string? rawVersion) =>
        !TryParseVersion(rawVersion, out var v) || v is { Major: >= 2 };

    public static bool SupportsVirtualDisplay(string? rawVersion) =>
        !TryParseVersion(rawVersion, out var v) || v is { Major: >= 3 };

    public static bool IsValidVirtualDisplaySpec(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec))
        {
            return true;
        }

        return VirtualDisplaySpecRegex().IsMatch(spec.Trim());
    }

    [GeneratedRegex(@"\d+\.\d+(?:\.\d+)?", RegexOptions.CultureInvariant)]
    private static partial Regex SemVerPrefixRegex();

    [GeneratedRegex(@"^\d{3,4}x\d{3,4}(?:/\d{2,3})?$", RegexOptions.CultureInvariant)]
    private static partial Regex VirtualDisplaySpecRegex();
}
