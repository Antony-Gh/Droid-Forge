using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Application.Services;

/// <summary>Produces structured, truthful diagnostic findings from the current tool, USB monitor, mDNS, and device state.</summary>
public interface IDiagnosticsService
{
    IReadOnlyList<DeviceDiagnostic> Evaluate(
        ConnectionState connectionState,
        IReadOnlyList<AndroidDevice> devices,
        bool maskSerials = true);
}

public sealed class DiagnosticsService(TimeProvider? timeProvider = null) : IDiagnosticsService
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public IReadOnlyList<DeviceDiagnostic> Evaluate(
        ConnectionState connectionState,
        IReadOnlyList<AndroidDevice> devices,
        bool maskSerials = true)
    {
        ArgumentNullException.ThrowIfNull(connectionState);
        ArgumentNullException.ThrowIfNull(devices);

        var now = _timeProvider.GetUtcNow();
        var findings = new List<DeviceDiagnostic>();

        // 1. ADB host engine check
        if (connectionState.AdbTool.IsAvailable)
        {
            findings.Add(new DeviceDiagnostic
            {
                Code = "ADB_AVAILABLE",
                Title = "ADB Engine Ready",
                Severity = DiagnosticSeverity.Healthy,
                Summary = $"Android Debug Bridge {connectionState.AdbTool.Version ?? "unknown"} is operational.",
                TechnicalDetails = connectionState.AdbTool.Path,
                CheckedAt = now,
            });
        }
        else
        {
            findings.Add(new DeviceDiagnostic
            {
                Code = "ADB_UNAVAILABLE",
                Title = "ADB Engine Unavailable",
                Severity = DiagnosticSeverity.Error,
                Summary = connectionState.AdbTool.Message ?? "Android Debug Bridge (adb) could not be found or validated.",
                Remediation = "Install official Android SDK Platform-Tools or configure the adb executable path in Settings.",
                TechnicalDetails = connectionState.AdbTool.TechnicalDetails,
                CheckedAt = now,
            });
        }

        // 2. Fastboot host engine check (active in Phase 1.5)
        if (connectionState.FastbootTool.IsAvailable)
        {
            findings.Add(new DeviceDiagnostic
            {
                Code = "FASTBOOT_AVAILABLE",
                Title = "Fastboot Engine Ready",
                Severity = DiagnosticSeverity.Healthy,
                Summary = $"Fastboot {connectionState.FastbootTool.Version ?? "unknown"} is operational for bootloader enumeration and read-only getvar inspection.",
                TechnicalDetails = connectionState.FastbootTool.Path,
                CheckedAt = now,
            });
        }
        else if (connectionState.FastbootTool.Status != ToolStatus.NotChecked)
        {
            findings.Add(new DeviceDiagnostic
            {
                Code = "FASTBOOT_UNAVAILABLE",
                Title = "Fastboot Engine Not Detected",
                Severity = DiagnosticSeverity.Warning,
                Summary = connectionState.FastbootTool.Message ?? "Fastboot executable was not found.",
                Remediation = "Install Android SDK Platform-Tools alongside adb, or configure the fastboot path in Settings.",
                TechnicalDetails = connectionState.FastbootTool.TechnicalDetails,
                CheckedAt = now,
            });
        }

        // 3. USB Hot-Plug Monitor check
        findings.Add(new DeviceDiagnostic
        {
            Code = connectionState.IsUsbMonitorActive ? "USB_MONITOR_ACTIVE" : "USB_MONITOR_FALLBACK",
            Title = connectionState.IsUsbMonitorActive ? "Native USB Hot-Plug Monitoring Active" : "USB Discovery Using Periodic Polling",
            Severity = connectionState.IsUsbMonitorActive ? DiagnosticSeverity.Healthy : DiagnosticSeverity.Info,
            Summary = connectionState.UsbMonitorDescription,
            CheckedAt = now,
        });

        // 4. Wireless mDNS Discovery check
        if (connectionState.IsMdnsSupported is { } mdnsOk)
        {
            findings.Add(new DeviceDiagnostic
            {
                Code = mdnsOk ? "MDNS_AVAILABLE" : "MDNS_UNAVAILABLE",
                Title = mdnsOk ? "Wireless Debugging mDNS Ready" : "Wireless mDNS Discovery Unavailable",
                Severity = mdnsOk ? DiagnosticSeverity.Healthy : DiagnosticSeverity.Info,
                Summary = mdnsOk
                    ? $"ADB mDNS service discovery is active ({connectionState.MdnsVersion ?? "adb discovery"})."
                    : "Host ADB did not report mDNS discovery; manual IP:port pairing and TCP connection remain available.",
                CheckedAt = now,
            });
        }

        // 5. Last scan health
        if (connectionState.LastScan.Error is { } scanError
            && (connectionState.AdbTool.IsAvailable || connectionState.FastbootTool.IsAvailable))
        {
            findings.Add(new DeviceDiagnostic
            {
                Code = "SCAN_FAILED",
                Title = "Last Device Scan Failed",
                Severity = DiagnosticSeverity.Error,
                Summary = scanError.Message,
                Remediation = "Restart the ADB server from Connection Center or inspect host permissions.",
                TechnicalDetails = scanError.TechnicalDetails,
                CheckedAt = now,
            });
        }

        // 6. Per-device findings
        foreach (var device in devices)
        {
            var label = maskSerials ? SerialMasker.Mask(device.Serial) : device.Serial;

            switch (device.Status)
            {
                case DeviceStatus.Unauthorized or DeviceStatus.Authorizing:
                    findings.Add(new DeviceDiagnostic
                    {
                        Code = "DEVICE_UNAUTHORIZED",
                        Title = $"USB Debugging Not Authorized ({label})",
                        Severity = DiagnosticSeverity.Warning,
                        Summary = "The device is connected over USB, but the RSA debugging authorization prompt has not been accepted.",
                        Remediation = "Unlock the phone screen, inspect the RSA key fingerprint dialog, and tap Allow. If no dialog appears, use 'Revoke USB debugging authorizations' in Developer options and reconnect.",
                        TechnicalDetails = $"Raw ADB state: {device.RawState}",
                        CheckedAt = now,
                    });
                    break;

                case DeviceStatus.Offline:
                    findings.Add(new DeviceDiagnostic
                    {
                        Code = "DEVICE_OFFLINE",
                        Title = $"Device Offline ({label})",
                        Severity = DiagnosticSeverity.Warning,
                        Summary = "ADB sees a transport entry, but the adbd daemon on the device is not responding.",
                        Remediation = "Disconnect and reconnect the USB cable, toggle USB debugging off and on, or restart the ADB server.",
                        TechnicalDetails = $"Raw ADB state: {device.RawState}",
                        CheckedAt = now,
                    });
                    break;

                case DeviceStatus.NoPermissions:
                    findings.Add(new DeviceDiagnostic
                    {
                        Code = device.Engine == DeviceEngine.Fastboot ? "FASTBOOT_NO_PERMISSIONS" : "DEVICE_NO_PERMISSIONS",
                        Title = device.Engine == DeviceEngine.Fastboot
                            ? $"Fastboot USB Access Blocked ({label})"
                            : $"Host USB Permission Denied ({label})",
                        Severity = DiagnosticSeverity.Error,
                        Summary = device.Engine == DeviceEngine.Fastboot
                            ? "A device in Bootloader/Fastboot mode was detected, but the host OS denied USB access or lacks a Fastboot driver."
                            : "The host user account does not have permission to open the USB interface.",
                        Remediation = device.Engine == DeviceEngine.Fastboot
                            ? "On Windows, install the OEM/Google Bootloader (WinUSB) driver in Device Manager. On Linux, add a udev rule for the bootloader USB PID and reconnect."
                            : "On Linux, install udev rules for Android vendor IDs, reload udev, and reconnect the cable.",
                        TechnicalDetails = device.StateMessage ?? device.RawState,
                        CheckedAt = now,
                    });
                    break;

                case DeviceStatus.Online:
                    if (device.Mode is DeviceMode.Recovery or DeviceMode.Sideload or DeviceMode.Rescue)
                    {
                        findings.Add(new DeviceDiagnostic
                        {
                            Code = "DEVICE_RECOVERY_MODE",
                            Title = $"Device in {device.Mode} Mode ({device.DisplayName})",
                            Severity = DiagnosticSeverity.Info,
                            Summary = $"Device is currently running in {device.Mode} mode over ADB. Standard Android OS properties and storage mounts are unavailable until booted into System.",
                            CheckedAt = now,
                        });
                    }

                    if (device.Engine == DeviceEngine.Fastboot)
                    {
                        var lockText = device.FastbootInfo?.LockState switch
                        {
                            BootloaderLockState.Locked => "Bootloader Locked",
                            BootloaderLockState.Unlocked => "Bootloader Unlocked",
                            _ => "Lock state unknown",
                        };
                        findings.Add(new DeviceDiagnostic
                        {
                            Code = "DEVICE_FASTBOOT_MODE",
                            Title = $"{device.Mode} Transport Active ({device.DisplayName})",
                            Severity = device.FastbootInfo?.LockState == BootloaderLockState.Unlocked
                                ? DiagnosticSeverity.Warning
                                : DiagnosticSeverity.Info,
                            Summary = $"Connected via Fastboot ({lockText}, Active slot: {device.FastbootInfo?.CurrentSlot ?? "n/a"}). Read-only inspection and reboot are enabled.",
                            CheckedAt = now,
                        });
                    }

                    if (device.Info?.Battery?.Percent is { } pct && pct < 20)
                    {
                        findings.Add(new DeviceDiagnostic
                        {
                            Code = "DEVICE_LOW_BATTERY",
                            Title = $"Low Battery ({device.DisplayName} — {pct}%)",
                            Severity = DiagnosticSeverity.Warning,
                            Summary = $"Battery charge is {pct}%. Servicing, backup, and reboot workflows recommend at least 30% charge.",
                            Remediation = "Allow the device to charge before starting long-running operations.",
                            CheckedAt = now,
                        });
                    }

                    if (device.Info?.Storage?.UsedPercent is { } usedPct && usedPct >= 92.0)
                    {
                        findings.Add(new DeviceDiagnostic
                        {
                            Code = "DEVICE_STORAGE_NEAR_FULL",
                            Title = $"Internal Storage Nearly Full ({device.DisplayName} — {usedPct:0.#}%)",
                            Severity = DiagnosticSeverity.Warning,
                            Summary = $"User data partition ({device.Info.Storage.MountPoint}) is {usedPct:0.#}% full.",
                            Remediation = "Free space on the device to prevent package installation or stability issues.",
                            CheckedAt = now,
                        });
                    }

                    break;
            }
        }

        return findings;
    }
}
