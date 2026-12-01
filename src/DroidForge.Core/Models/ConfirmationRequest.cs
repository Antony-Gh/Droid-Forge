using DroidForge.Core.Enums;

namespace DroidForge.Core.Models;

/// <summary>Information shown to the user before a risky operation runs.</summary>
public sealed record ConfirmationRequest
{
    public required string Title { get; init; }

    public required string Message { get; init; }

    public RiskLevel Risk { get; init; } = RiskLevel.Low;

    public bool DataLossPossible { get; init; }

    public string ConfirmButtonText { get; init; } = "Continue";

    /// <summary>Additional facts: prerequisites, expected result, recovery considerations.</summary>
    public IReadOnlyList<string> Details { get; init; } = [];

    /// <summary>Target device serial, displayed so the user can verify the operation target.</summary>
    public string? DeviceSerial { get; init; }

    public string? DeviceName { get; init; }
}
