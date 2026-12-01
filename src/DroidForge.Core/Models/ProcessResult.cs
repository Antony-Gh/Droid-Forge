namespace DroidForge.Core.Models;

/// <summary>Outcome of running an external process.</summary>
public sealed record ProcessResult
{
    public int? ExitCode { get; init; }

    public string StandardOutput { get; init; } = string.Empty;

    public string StandardError { get; init; } = string.Empty;

    public bool StandardOutputTruncated { get; init; }

    public bool StandardErrorTruncated { get; init; }

    public TimeSpan Duration { get; init; }

    public bool TimedOut { get; init; }

    public bool Cancelled { get; init; }

    /// <summary>True when the process could not be started at all.</summary>
    public bool StartFailed { get; init; }

    /// <summary>Reason the process could not be started (missing file, access denied, ...).</summary>
    public string? StartError { get; init; }

    /// <summary>True when the process could not be started because of an access/permission problem.</summary>
    public bool AccessDenied { get; init; }

    public bool Succeeded => !StartFailed && !TimedOut && !Cancelled && ExitCode == 0;
}
