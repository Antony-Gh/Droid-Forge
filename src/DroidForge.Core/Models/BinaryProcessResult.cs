namespace DroidForge.Core.Models;

/// <summary>Outcome of running an external process with raw binary stdout capture.</summary>
public sealed record BinaryProcessResult
{
    public int? ExitCode { get; init; }

    /// <summary>Captured stdout bytes when using buffered binary execution; empty when streamed directly to a caller stream.</summary>
    public byte[] StandardOutputBytes { get; init; } = [];

    /// <summary>Total number of stdout bytes written to the destination buffer or stream.</summary>
    public long BytesCaptured { get; init; }

    public bool StandardOutputTruncated { get; init; }

    public string StandardError { get; init; } = string.Empty;

    public bool StandardErrorTruncated { get; init; }

    public TimeSpan Duration { get; init; }

    public bool TimedOut { get; init; }

    public bool Cancelled { get; init; }

    public bool StartFailed { get; init; }

    public string? StartError { get; init; }

    public bool AccessDenied { get; init; }

    public bool Succeeded => !StartFailed && !TimedOut && !Cancelled && ExitCode == 0;
}
