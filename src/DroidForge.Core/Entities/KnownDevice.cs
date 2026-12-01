namespace DroidForge.Core.Entities;

/// <summary>A device remembered in local history (for last-seen information). Only non-sensitive identity data is stored.</summary>
public sealed record KnownDevice
{
    public required string Serial { get; init; }

    public string? Model { get; init; }

    public string? Manufacturer { get; init; }

    public string? AndroidVersion { get; init; }

    public DateTimeOffset FirstSeen { get; init; }

    public DateTimeOffset LastSeen { get; init; }
}
