using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Core.Interfaces;

/// <summary>
/// Allowlisted ADB operations. There is intentionally no method that accepts arbitrary commands.
/// Every device-targeted method requires an explicit validated serial, and every wireless method requires a validated endpoint.
/// </summary>
public interface IAdbClient
{
    /// <summary>Runs <c>adb devices -l</c> and parses the result.</summary>
    Task<Result<IReadOnlyList<DeviceListEntry>>> ListDevicesAsync(CancellationToken cancellationToken = default);

    /// <summary>Runs <c>adb -s SERIAL shell getprop</c>.</summary>
    Task<Result<IReadOnlyList<DeviceProperty>>> GetPropertiesAsync(DeviceSerial serial, CancellationToken cancellationToken = default);

    /// <summary>Runs <c>adb -s SERIAL shell dumpsys battery</c>.</summary>
    Task<Result<BatteryInfo>> GetBatteryAsync(DeviceSerial serial, CancellationToken cancellationToken = default);

    /// <summary>Runs <c>adb -s SERIAL shell df -k /data</c> to inspect internal app/user storage.</summary>
    Task<Result<StorageInfo>> GetStorageAsync(DeviceSerial serial, CancellationToken cancellationToken = default);

    /// <summary>Runs <c>adb -s SERIAL shell df -k /sdcard</c> to inspect accessible shared storage.</summary>
    Task<Result<StorageInfo>> GetSharedStorageAsync(DeviceSerial serial, CancellationToken cancellationToken = default);

    /// <summary>Runs <c>adb -s SERIAL shell settings get global device_name</c>. Returns null when unset.</summary>
    Task<Result<string?>> GetUserDeviceNameAsync(DeviceSerial serial, CancellationToken cancellationToken = default);

    /// <summary>Runs <c>adb -s SERIAL shell uname -r</c> to retrieve the Linux kernel release.</summary>
    Task<Result<string?>> GetKernelVersionAsync(DeviceSerial serial, CancellationToken cancellationToken = default);

    /// <summary>Runs <c>adb -s SERIAL shell cat /proc/uptime</c>.</summary>
    Task<Result<TimeSpan>> GetUptimeAsync(DeviceSerial serial, CancellationToken cancellationToken = default);

    /// <summary>Runs <c>adb -s SERIAL reboot [mode]</c> for documented reboot targets.</summary>
    Task<Result> RebootAsync(DeviceSerial serial, RebootMode mode, CancellationToken cancellationToken = default);

    /// <summary>Runs <c>adb mdns check</c> to verify host Wireless Debugging mDNS support.</summary>
    Task<Result<string>> CheckMdnsAsync(CancellationToken cancellationToken = default);

    /// <summary>Runs <c>adb mdns services</c> to discover advertised Android 11+ Wireless Debugging services.</summary>
    Task<Result<IReadOnlyList<MdnsWirelessService>>> ListMdnsServicesAsync(CancellationToken cancellationToken = default);

    /// <summary>Runs <c>adb pair HOST:PORT CODE</c> without storing the ephemeral pairing code.</summary>
    Task<Result<string>> PairWirelessAsync(NetworkEndpoint endpoint, PairingCode code, CancellationToken cancellationToken = default);

    /// <summary>Runs <c>adb connect HOST:PORT</c> and verifies whether ADB actually established the connection.</summary>
    Task<Result<string>> ConnectWirelessAsync(NetworkEndpoint endpoint, CancellationToken cancellationToken = default);

    /// <summary>Runs <c>adb disconnect HOST:PORT</c>.</summary>
    Task<Result<string>> DisconnectWirelessAsync(NetworkEndpoint endpoint, CancellationToken cancellationToken = default);

    /// <summary>Runs <c>adb start-server</c>.</summary>
    Task<Result> StartServerAsync(CancellationToken cancellationToken = default);

    /// <summary>Runs <c>adb kill-server</c>.</summary>
    Task<Result> KillServerAsync(CancellationToken cancellationToken = default);

    /// <summary>Runs <c>adb -s SERIAL exec-out screencap -p</c> to capture a lossless PNG screenshot.</summary>
    Task<Result<byte[]>> CaptureScreenshotAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<byte[]>.Failure(Enums.ErrorCode.CommandFailed, "CaptureScreenshotAsync is not implemented by this ADB client."));

    /// <summary>Runs <c>adb -s SERIAL bugreport HOST_ZIP</c> to collect a diagnostic bugreport archive.</summary>
    Task<Result<string>> CaptureBugreportAsync(
        DeviceSerial serial,
        string hostDestinationZipPath,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<string>.Failure(Enums.ErrorCode.CommandFailed, "CaptureBugreportAsync is not implemented by this ADB client."));

    Task<Result<DeveloperQuickState>> GetDeveloperQuickStateAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<DeveloperQuickState>.Failure(Enums.ErrorCode.CommandFailed, "GetDeveloperQuickStateAsync is not implemented by this ADB client."));

    Task<Result> SetStayAwakeWhilePluggedAsync(
        DeviceSerial serial,
        bool stayAwake,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result.Failure(Enums.ErrorCode.CommandFailed, "SetStayAwakeWhilePluggedAsync is not implemented by this ADB client."));

    Task<Result> SetAnimationScalesAsync(
        DeviceSerial serial,
        DeveloperAnimationScale scale,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result.Failure(Enums.ErrorCode.CommandFailed, "SetAnimationScalesAsync is not implemented by this ADB client."));

    Task<Result> SetLayoutBoundsAsync(
        DeviceSerial serial,
        bool enabled,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result.Failure(Enums.ErrorCode.CommandFailed, "SetLayoutBoundsAsync is not implemented by this ADB client."));

    Task<Result> ResetDisplaySizeAndDensityAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result.Failure(Enums.ErrorCode.CommandFailed, "ResetDisplaySizeAndDensityAsync is not implemented by this ADB client."));

    Task<Result<string>> QueryContentProviderAsync(
        DeviceSerial serial,
        PimDataKind kind,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<string>.Failure(Enums.ErrorCode.CommandFailed, "QueryContentProviderAsync is not implemented by this ADB client."));

    Task<Result<IReadOnlyList<AdbPortForwardRule>>> ListPortForwardsAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<IReadOnlyList<AdbPortForwardRule>>.Failure(
            Enums.ErrorCode.CommandFailed,
            "ListPortForwardsAsync is not implemented by this ADB client."));

    Task<Result> AddPortForwardAsync(
        DeviceSerial serial,
        AdbForwardDirection direction,
        int hostPort,
        int devicePort,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result.Failure(
            Enums.ErrorCode.CommandFailed,
            "AddPortForwardAsync is not implemented by this ADB client."));

    Task<Result> RemovePortForwardAsync(
        DeviceSerial serial,
        AdbPortForwardRule rule,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result.Failure(
            Enums.ErrorCode.CommandFailed,
            "RemovePortForwardAsync is not implemented by this ADB client."));

    /// <summary>Runs <c>adb -s SERIAL tcpip PORT</c> for legacy USB-to-Wi-Fi debugging on Android 8–10 devices.</summary>
    Task<Result<string>> EnableTcpIpModeAsync(
        DeviceSerial serial,
        int port = 5555,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<string>.Failure(
            Enums.ErrorCode.CommandFailed,
            "EnableTcpIpModeAsync is not implemented by this ADB client."));

    /// <summary>Runs <c>adb -s SERIAL usb</c> to revert an Android device from TCP/IP ADB back to USB-only mode.</summary>
    Task<Result<string>> SwitchToUsbModeAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<string>.Failure(
            Enums.ErrorCode.CommandFailed,
            "SwitchToUsbModeAsync is not implemented by this ADB client."));

    /// <summary>
    /// Runs <c>adb -s SERIAL forward tcp:0 localabstract:SOCKET</c> and returns the OS-assigned loopback host port.
    /// </summary>
    Task<Result<int>> ForwardLocalAbstractAsync(
        DeviceSerial serial,
        string abstractSocketName,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<int>.Failure(
            Enums.ErrorCode.CommandFailed,
            "ForwardLocalAbstractAsync is not implemented by this ADB client."));

    /// <summary>
    /// Launches the first-party companion foreground service with an ephemeral <see cref="CompanionToken"/>
    /// whose secret value is omitted from logs.
    /// </summary>
    Task<Result> LaunchCompanionServiceAsync(
        DeviceSerial serial,
        AndroidPackageName packageName,
        string serviceClassName,
        CompanionToken sessionToken,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result.Failure(
            Enums.ErrorCode.CommandFailed,
            "LaunchCompanionServiceAsync is not implemented by this ADB client."));
}
