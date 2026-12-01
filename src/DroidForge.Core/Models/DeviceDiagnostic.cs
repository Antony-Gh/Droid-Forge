using DroidForge.Core.Enums;

namespace DroidForge.Core.Models;

/// <summary>A structured diagnostic finding for host tooling or a connected device.</summary>
public sealed record DeviceDiagnostic
{
    public required string Code { get; init; }

    public required string Title { get; init; }

    public required DiagnosticSeverity Severity { get; init; }

    public required string Summary { get; init; }

    public string? Remediation { get; init; }

    public string? TechnicalDetails { get; init; }

    public DateTimeOffset CheckedAt { get; init; }
}
