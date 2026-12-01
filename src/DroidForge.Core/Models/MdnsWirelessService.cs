using DroidForge.Core.Enums;

namespace DroidForge.Core.Models;

/// <summary>An Android Wireless Debugging mDNS service discovered via <c>adb mdns services</c>.</summary>
public sealed record MdnsWirelessService
{
    public required string InstanceName { get; init; }

    public required string ServiceType { get; init; }

    public required WirelessServiceKind Kind { get; init; }

    public required string Endpoint { get; init; }
}
