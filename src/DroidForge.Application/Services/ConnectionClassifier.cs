using System.Text.RegularExpressions;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;

namespace DroidForge.Application.Services;

/// <summary>
/// Classifies the transport type of an ADB device entry. Marks inferred USB transports explicitly
/// when ADB omits the <c>usb:</c> attribute (standard behavior on Windows).
/// </summary>
public static partial class ConnectionClassifier
{
    public static (ConnectionType Type, bool Inferred) Classify(DeviceListEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var serial = entry.Serial;

        if (serial.StartsWith("emulator-", StringComparison.OrdinalIgnoreCase))
        {
            return (ConnectionType.Emulator, false);
        }

        if (serial.Contains("._adb-tls-connect._tcp", StringComparison.OrdinalIgnoreCase))
        {
            return (ConnectionType.WirelessTls, false);
        }

        if (HostPortPattern().IsMatch(serial) || BracketedIpv6PortPattern().IsMatch(serial))
        {
            return (ConnectionType.WirelessTcp, false);
        }

        if (!string.IsNullOrWhiteSpace(entry.GetAttribute("usb")))
        {
            return (ConnectionType.Usb, false);
        }

        if (!serial.Contains(':', StringComparison.Ordinal))
        {
            return (ConnectionType.Usb, true);
        }

        return (ConnectionType.Unknown, false);
    }

    [GeneratedRegex(@"^[A-Za-z0-9.\-]+:\d{1,5}$", RegexOptions.CultureInvariant)]
    private static partial Regex HostPortPattern();

    [GeneratedRegex(@"^\[[0-9A-Fa-f:%]+\]:\d{1,5}$", RegexOptions.CultureInvariant)]
    private static partial Regex BracketedIpv6PortPattern();
}
