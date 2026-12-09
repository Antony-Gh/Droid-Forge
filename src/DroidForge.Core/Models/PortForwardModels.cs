namespace DroidForge.Core.Models;

/// <summary>Direction of an ADB socket forwarding tunnel.</summary>
public enum AdbForwardDirection
{
    /// <summary><c>adb forward tcp:&lt;hostPort&gt; tcp:&lt;devicePort&gt;</c> (host listens, forwards to device).</summary>
    Forward = 0,

    /// <summary><c>adb reverse tcp:&lt;devicePort&gt; tcp:&lt;hostPort&gt;</c> (device listens, forwards to host).</summary>
    Reverse = 1,
}

/// <summary>Represents an active <c>adb forward</c> or <c>adb reverse</c> rule.</summary>
public sealed record AdbPortForwardRule(
    AdbForwardDirection Direction,
    int HostPort,
    int DevicePort,
    string RawLocalSpec,
    string RawRemoteSpec)
{
    public string DirectionLabel => Direction == AdbForwardDirection.Forward ? "Forward (Host -> Device)" : "Reverse (Device -> Host)";

    public string MappingSummary => Direction == AdbForwardDirection.Forward
        ? $"localhost:{RawLocalSpec} -> device:{RawRemoteSpec}"
        : $"device:{RawRemoteSpec} -> localhost:{RawLocalSpec}";

    public bool CanRemoveByPort => Direction == AdbForwardDirection.Forward
        ? HostPort is >= 1 and <= 65535
        : DevicePort is >= 1 and <= 65535;
}
