namespace DroidForge.Core.Enums;

/// <summary>How the host is connected to the device.</summary>
public enum ConnectionType
{
    /// <summary>The transport could not be classified.</summary>
    Unknown = 0,

    /// <summary>USB transport.</summary>
    Usb,

    /// <summary>Network transport created with <c>adb connect host:port</c>.</summary>
    WirelessTcp,

    /// <summary>Android 11+ Wireless Debugging (mDNS / TLS transport).</summary>
    WirelessTls,

    /// <summary>Android Emulator local transport.</summary>
    Emulator,
}
