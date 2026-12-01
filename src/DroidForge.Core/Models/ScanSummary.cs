namespace DroidForge.Core.Models;

/// <summary>Outcome metadata of the most recent device scan.</summary>
public sealed record ScanSummary
{
    public DateTimeOffset? CompletedAt { get; init; }

    public TimeSpan Duration { get; init; }

    public bool Succeeded { get; init; }

    public Results.ErrorInfo? Error { get; init; }

    public static ScanSummary None { get; } = new();
}
