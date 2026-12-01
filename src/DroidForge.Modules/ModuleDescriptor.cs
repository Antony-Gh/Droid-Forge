namespace DroidForge.Modules;

/// <summary>Describes a DroidForge feature module, its availability, capabilities, and safety boundaries.</summary>
public sealed record ModuleDescriptor
{
    public required NavigationSectionId Id { get; init; }

    public required string Title { get; init; }

    public required string ShortTitle { get; init; }

    public required string Subtitle { get; init; }

    public required NavigationGroup Group { get; init; }

    public required ModuleAvailability Availability { get; init; }

    public required string RoadmapPhase { get; init; }

    public required string IconKey { get; init; }

    public IReadOnlyList<string> ActiveCapabilities { get; init; } = [];

    public IReadOnlyList<string> PlannedCapabilities { get; init; } = [];

    public IReadOnlyList<string> SafetyAndPlatformNotes { get; init; } = [];
}
