using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace DroidForge.Core.ValueObjects;

/// <summary>
/// A validated device serial (ADB transport identifier or Fastboot serial).
/// Validation is strict because the serial is passed to external tools via <c>-s</c>.
/// Allowed: letters, digits and <c>. _ - : [ ] % @</c> which cover USB serials,
/// <c>host:port</c>, bracketed IPv6 endpoints, emulator names and mDNS service names.
/// </summary>
public readonly partial record struct DeviceSerial
{
    public const int MaxLength = 128;

    private DeviceSerial(string value) => Value = value;

    public string Value { get; }

    public static bool TryCreate(string? value, [NotNullWhen(true)] out DeviceSerial? serial)
    {
        serial = null;
        if (!IsValid(value))
        {
            return false;
        }

        serial = new DeviceSerial(value!);
        return true;
    }

    public static DeviceSerial Create(string value) =>
        TryCreate(value, out var serial)
            ? serial.Value
            : throw new ArgumentException($"'{value}' is not a valid device serial.", nameof(value));

    public static bool IsValid([NotNullWhen(true)] string? value) =>
        !string.IsNullOrEmpty(value)
        && value.Length <= MaxLength
        && value[0] != '-' // never allow something that could be parsed as an option
        && AllowedPattern().IsMatch(value);

    public override string ToString() => Value;

    [GeneratedRegex(@"^[A-Za-z0-9._:\[\]%@\-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex AllowedPattern();
}
