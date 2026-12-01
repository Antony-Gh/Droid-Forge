using DroidForge.Core.Enums;

namespace DroidForge.Core.Models;

/// <summary>One parsed line of <c>fastboot devices -l</c> output.</summary>
public sealed record FastbootDeviceEntry
{
    public required string Serial { get; init; }

    public required string RawMode { get; init; }

    public required DeviceStatus Status { get; init; }

    public required DeviceMode Mode { get; init; }

    public IReadOnlyDictionary<string, string> Attributes { get; init; } = new Dictionary<string, string>();

    public string? GetAttribute(string key) => Attributes.TryGetValue(key, out var val) ? val : null;
}
