using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using Xunit;

namespace DroidForge.Application.Tests;

public sealed class Phase15ApplicationTests
{
    [Fact]
    public void DeviceInfoMapper_ExtractsBootloaderLockSlotBasebandKernelAndSharedStorage()
    {
        IReadOnlyList<DeviceProperty> props =
        [
            new("ro.product.model", "Pixel 9 Pro"),
            new("ro.boot.flash.locked", "0"),
            new("ro.boot.verifiedbootstate", "orange"),
            new("ro.oem_unlock_supported", "1"),
            new("ro.boot.slot_suffix", "_b"),
            new("gsm.version.baseband", "g5400c-2409"),
        ];

        var shared = new StorageInfo
        {
            MountPoint = "/storage/emulated",
            TotalBytes = 128_000_000_000L,
            UsedBytes = 32_000_000_000L,
            AvailableBytes = 96_000_000_000L,
        };

        var info = DeviceInfoMapper.Map(
            props,
            battery: null,
            storage: null,
            userDeviceName: "Lab Pixel",
            uptime: TimeSpan.FromMinutes(30),
            warnings: [],
            retrievedAt: DateTimeOffset.UtcNow,
            sharedStorage: shared,
            kernelVersion: "6.1.85-android14-11");

        Assert.Equal(BootloaderLockState.Unlocked, info.LockState);
        Assert.Equal("orange", info.VerifiedBootState);
        Assert.True(info.OemUnlockSupported);
        Assert.Equal("b", info.ActiveSlot);
        Assert.Equal("g5400c-2409", info.BasebandVersion);
        Assert.Equal("6.1.85-android14-11", info.KernelVersion);
        Assert.NotNull(info.SharedStorage);
        Assert.Equal("/storage/emulated", info.SharedStorage!.MountPoint);
    }

    [Fact]
    public void DiagnosticsService_ReportsUsbMonitorMdnsFastbootAndRecoveryStates()
    {
        var diagnosticsService = new DiagnosticsService();
        var connState = new ConnectionState
        {
            AdbTool = new ToolInfo
            {
                Kind = ToolKind.Adb,
                Status = ToolStatus.Available,
                Path = @"C:\Sdk\adb.exe",
                Version = "37.0.0",
            },
            FastbootTool = new ToolInfo
            {
                Kind = ToolKind.Fastboot,
                Status = ToolStatus.Available,
                Path = @"C:\Sdk\fastboot.exe",
                Version = "37.0.0",
            },
            IsUsbMonitorActive = true,
            UsbMonitorDescription = "Win32 WM_DEVICECHANGE",
            IsMdnsSupported = true,
            MdnsVersion = "mdns daemon version [adb discovery 0.0.0]",
        };

        IReadOnlyList<AndroidDevice> devices =
        [
            new AndroidDevice
            {
                Serial = "FBUNLOCKED01",
                Engine = DeviceEngine.Fastboot,
                Status = DeviceStatus.Online,
                Mode = DeviceMode.Bootloader,
                ConnectionType = ConnectionType.Usb,
                FastbootInfo = new FastbootDeviceInfo
                {
                    Product = "husky",
                    LockState = BootloaderLockState.Unlocked,
                    CurrentSlot = "a",
                },
            },
            new AndroidDevice
            {
                Serial = "fastboot-1-4",
                Engine = DeviceEngine.Fastboot,
                Status = DeviceStatus.NoPermissions,
                Mode = DeviceMode.Bootloader,
                ConnectionType = ConnectionType.Usb,
            },
            new AndroidDevice
            {
                Serial = "SIDELOAD01",
                Engine = DeviceEngine.Adb,
                Status = DeviceStatus.Online,
                Mode = DeviceMode.Sideload,
                ConnectionType = ConnectionType.Usb,
            },
        ];

        var findings = diagnosticsService.Evaluate(connState, devices, maskSerials: true);

        Assert.Contains(findings, f => f.Code == "FASTBOOT_AVAILABLE" && f.Severity == DiagnosticSeverity.Healthy);
        Assert.Contains(findings, f => f.Code == "USB_MONITOR_ACTIVE" && f.Severity == DiagnosticSeverity.Healthy);
        Assert.Contains(findings, f => f.Code == "MDNS_AVAILABLE" && f.Severity == DiagnosticSeverity.Healthy);
        Assert.Contains(findings, f => f.Code == "DEVICE_FASTBOOT_MODE" && f.Severity == DiagnosticSeverity.Warning);
        Assert.Contains(findings, f => f.Code == "FASTBOOT_NO_PERMISSIONS" && f.Severity == DiagnosticSeverity.Error);
        Assert.Contains(findings, f => f.Code == "DEVICE_RECOVERY_MODE");
    }
}
