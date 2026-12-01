using DroidForge.Core.Enums;

namespace DroidForge.Core.Models;

/// <summary>Battery state parsed from <c>dumpsys battery</c>. Each field is null when the device did not report it.</summary>
public sealed record BatteryInfo
{
    public int? Level { get; init; }

    public int? Scale { get; init; }

    public BatteryChargingStatus Status { get; init; } = BatteryChargingStatus.Unknown;

    public bool? AcPowered { get; init; }

    public bool? UsbPowered { get; init; }

    public bool? WirelessPowered { get; init; }

    /// <summary>Temperature in degrees Celsius (Android reports tenths of a degree).</summary>
    public double? TemperatureCelsius { get; init; }

    public int? VoltageMillivolts { get; init; }

    public string? Technology { get; init; }

    /// <summary>Battery percentage computed from level and scale, or null when not computable.</summary>
    public int? Percent =>
        Level is { } level && Scale is { } scale && scale > 0 && level >= 0 && level <= scale
            ? (int)Math.Round(level * 100.0 / scale)
            : null;
}
