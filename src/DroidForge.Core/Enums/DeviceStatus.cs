namespace DroidForge.Core.Enums;

/// <summary>
/// Connection / authorization state of a device as reported by ADB or Fastboot.
/// Values map to the documented <c>adb devices</c> states; anything else is <see cref="Unknown"/>.
/// </summary>
public enum DeviceStatus
{
    /// <summary>The reported state could not be classified.</summary>
    Unknown = 0,

    /// <summary>ADB state <c>device</c>: connected and authorized.</summary>
    Online,

    /// <summary>ADB state <c>unauthorized</c>: the RSA key prompt has not been accepted on the device.</summary>
    Unauthorized,

    /// <summary>ADB state <c>authorizing</c>: the authorization handshake is in progress.</summary>
    Authorizing,

    /// <summary>ADB state <c>connecting</c>: the transport is being established.</summary>
    Connecting,

    /// <summary>ADB state <c>offline</c>: the transport exists but the device is not responding.</summary>
    Offline,

    /// <summary>ADB state <c>no permissions</c>: the host user cannot open the USB device (typically udev rules on Linux).</summary>
    NoPermissions,

    /// <summary>The device was seen earlier in this session but is no longer reported.</summary>
    Disconnected,
}
