using DroidForge.Core.Enums;

namespace DroidForge.Core.Models;

/// <summary>Tracks an active or completed connection session for a specific device.</summary>
public sealed record DeviceSession
{
    public required Guid Id { get; init; }

    public required string Serial { get; init; }

    public required DateTimeOffset ConnectedAt { get; init; }

    public DateTimeOffset? DisconnectedAt { get; init; }

    public DeviceStatus LastStatus { get; init; }

    public DeviceMode LastMode { get; init; }

    public ConnectionType ConnectionType { get; init; }

    public bool IsActive => DisconnectedAt is null;
}
