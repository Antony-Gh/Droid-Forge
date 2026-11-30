using DroidLab.Core.Enums;
using DroidLab.Core.Models;
using DroidLab.Core.ValueObjects;

namespace DroidLab.Application.Services;

/// <summary>Produces structured, truthful diagnostic findings from the current tool and device state.</summary>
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

        // 2. Fastboot host engine check
        if (connectionState.FastbootTool.IsAvailable)
        {
            findings.Add(new DeviceDiagnostic
            {
                Code = "FASTBOOT_AVAILABLE",
                Title = "Fastboot Binary Detected",
                Severity = DiagnosticSeverity.Healthy,
                Summary = $"Fastboot {connectionState.FastbootTool.Version ?? "unknown"} is detected on the host (device enumeration scheduled for Phase 1.5).",
                TechnicalDetails = connectionState.FastbootTool.Path,
                CheckedAt = now,
            });
        }
        else if (connectionState.FastbootTool.Status != ToolStatus.NotChecked)
        {
            findings.Add(new DeviceDiagnostic
            {
                Code = "FASTBOOT_UNAVAILABLE",
                Title = "Fastboot Not Detected",
                Severity = DiagnosticSeverity.Warning,
                Summary = connectionState.FastbootTool.Message ?? "Fastboot executable was not found.",
                Remediation = "Install Android SDK Platform-Tools alongside adb, or configure the fastboot path in Settings.",
                TechnicalDetails = connectionState.FastbootTool.TechnicalDetails,
                CheckedAt = now,
            });
        }

        // 3. Last scan health
        if (connectionState.LastScan.Error is { } scanError && connectionState.AdbTool.IsAvailable)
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

        // 4. Per-device findings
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
                        Code = "DEVICE_NO_PERMISSIONS",
                        Title = $"Host USB Permission Denied ({label})",
                        Severity = DiagnosticSeverity.Error,
                        Summary = "The host user account does not have permission to open the USB interface.",
                        Remediation = "On Linux, install udev rules for Android vendor IDs, reload udev, and reconnect the cable.",
                        TechnicalDetails = device.StateMessage ?? device.RawState,
                        CheckedAt = now,
                    });
                    break;

                case DeviceStatus.Online:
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
