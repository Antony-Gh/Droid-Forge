using DroidForge.Core.Enums;

namespace DroidForge.Core.Models;

/// <summary>Point-in-time summary of host tool availability, USB monitor status, mDNS discovery, and connected device states.</summary>
public sealed record ConnectionState
{
    public ToolInfo AdbTool { get; init; } = ToolInfo.NotChecked(ToolKind.Adb);

    public ToolInfo FastbootTool { get; init; } = ToolInfo.NotChecked(ToolKind.Fastboot);

    public ToolInfo ScrcpyTool { get; init; } = ToolInfo.NotChecked(ToolKind.Scrcpy);

    public int TotalConnectedDevices { get; init; }

    public int AuthorizedDevices { get; init; }

    public int UnauthorizedDevices { get; init; }

    public int OfflineDevices { get; init; }

    public int PermissionBlockedDevices { get; init; }

    public int FastbootDevices { get; init; }

    public int RecoveryOrSideloadDevices { get; init; }

    public bool IsUsbMonitorActive { get; init; }

    public string UsbMonitorDescription { get; init; } = "Periodic Polling";

    public bool IsDaemonTrackingActive { get; init; }

    public string DaemonTrackingDescription { get; init; } = "Periodic Polling";

    public bool? IsMdnsSupported { get; init; }

    public string? MdnsVersion { get; init; }

    public bool IsScanning { get; init; }

    public ScanSummary LastScan { get; init; } = ScanSummary.None;
}
