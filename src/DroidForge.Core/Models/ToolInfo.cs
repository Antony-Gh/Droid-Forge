using DroidForge.Core.Enums;

namespace DroidForge.Core.Models;

/// <summary>Result of locating and validating an external tool such as ADB or Fastboot.</summary>
public sealed record ToolInfo
{
    public required ToolKind Kind { get; init; }

    public required ToolStatus Status { get; init; }

    /// <summary>Absolute path of the executable that was used or rejected.</summary>
    public string? Path { get; init; }

    public ToolSource Source { get; init; }

    /// <summary>Tool release version, for example <c>35.0.2-12147458</c>.</summary>
    public string? Version { get; init; }

    /// <summary>ADB protocol version, for example <c>1.0.41</c> (ADB only).</summary>
    public string? ProtocolVersion { get; init; }

    /// <summary>User-facing explanation of the status.</summary>
    public string? Message { get; init; }

    /// <summary>Technical diagnostic details (stderr, exit codes) for Advanced Mode.</summary>
    public string? TechnicalDetails { get; init; }

    /// <summary>Every location that was examined, in search order, for diagnostics.</summary>
    public IReadOnlyList<string> SearchedLocations { get; init; } = [];

    public DateTimeOffset CheckedAt { get; init; }

    public bool IsAvailable => Status == ToolStatus.Available && Path is not null;

    public static ToolInfo NotChecked(ToolKind kind) => new() { Kind = kind, Status = ToolStatus.NotChecked };
}
