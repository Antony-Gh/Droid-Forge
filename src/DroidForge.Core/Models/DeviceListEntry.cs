using DroidForge.Core.Enums;

namespace DroidForge.Core.Models;

/// <summary>
/// One parsed line of <c>adb devices -l</c> output. All values come directly from ADB; nothing is inferred
/// except <see cref="Status"/> and <see cref="Mode"/>, which are classified from <see cref="RawState"/>.
/// </summary>
public sealed record DeviceListEntry
{
    public required string Serial { get; init; }

    /// <summary>The state text exactly as reported by ADB (for example <c>device</c> or <c>unauthorized</c>).</summary>
    public required string RawState { get; init; }

    public required DeviceStatus Status { get; init; }

    public required DeviceMode Mode { get; init; }

    /// <summary>Key/value attributes from the long listing (<c>usb</c>, <c>product</c>, <c>model</c>, <c>device</c>, <c>transport_id</c>).</summary>
    public IReadOnlyDictionary<string, string> Attributes { get; init; } = new Dictionary<string, string>();

    /// <summary>Extra explanatory text ADB prints for some states, such as the <c>no permissions</c> hint.</summary>
    public string? StateMessage { get; init; }

    public string? GetAttribute(string key) => Attributes.TryGetValue(key, out var value) ? value : null;
}
