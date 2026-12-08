using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using DroidForge.Infrastructure.Adb;
using DroidForge.Infrastructure.Fastboot;
using DroidForge.Infrastructure.Usb;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DroidForge.Infrastructure.Tests;

public sealed class Phase15InfrastructureTests : IDisposable
{
    private readonly string _tempDir;

    public Phase15InfrastructureTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "droidforge-p15-infra-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup locks.
        }
    }

    [Fact]
    public void FastbootParsers_HandlesEmptyListBootloaderFastbootdPermissionErrorsAndStderrGetVar()
    {
        var empty = FastbootParsers.ParseDeviceList("   \r\n ");
        Assert.True(empty.IsSuccess);
        Assert.Empty(empty.Value);

        const string fbList = """
            R58M42ABCDE	fastboot usb:1-2
            FBD998877	fastbootd usb:1-3
            ????????????	fastboot usb:1-4
            no permissions	fastboot usb:1-5
            """;

        var parsed = FastbootParsers.ParseDeviceList(fbList);
        Assert.True(parsed.IsSuccess);
        Assert.Equal(4, parsed.Value.Count);

        Assert.Equal(DeviceStatus.Online, parsed.Value[0].Status);
        Assert.Equal(DeviceMode.Bootloader, parsed.Value[0].Mode);
        Assert.Equal("1-2", parsed.Value[0].GetAttribute("usb"));

        Assert.Equal(DeviceMode.Fastbootd, parsed.Value[1].Mode);
        Assert.Equal(DeviceStatus.NoPermissions, parsed.Value[2].Status);
        Assert.Equal(DeviceStatus.NoPermissions, parsed.Value[3].Status);

        const string stderrGetVarAll = """
            (bootloader) version-bootloader: husky-15.1-123456
            (bootloader) product: husky
            (bootloader) variant: US
            (bootloader) unlocked: no
            (bootloader) secure: yes
            (bootloader) current-slot: _a
            (bootloader) slot-count: 2
            (bootloader) is-userspace: no
            all:
            Finished. Total time: 0.038s
            """;

        var vars = FastbootParsers.ParseGetVarAll(stderrGetVarAll);
        var info = FastbootParsers.MapBootloaderInfo(vars, DateTimeOffset.UtcNow);

        Assert.Equal("husky", info.Product);
        Assert.Equal("US", info.Variant);
        Assert.Equal("husky-15.1-123456", info.BootloaderVersion);
        Assert.Equal(BootloaderLockState.Locked, info.LockState);
        Assert.True(info.SecureBoot);
        Assert.Equal("a", info.CurrentSlot);
        Assert.Equal(2, info.SlotCount);
        Assert.False(info.IsUserspaceFastbootd);

        Assert.Equal("husky", FastbootParsers.ParseSingleGetVar("product: husky\nFinished. Total time: 0.002s", "product"));
        Assert.Null(FastbootParsers.ParseSingleGetVar("getvar:product FAILED (remote: 'unknown')", "product"));
    }

    [Fact]
    public void WirelessAdbParsers_HandleMdnsConnectQuirksAndPairingEvaluation()
    {
        var mdnsOk = AdbParsers.ParseMdnsCheck("* daemon started\nmdns daemon version [adb discovery 0.0.0]\n");
        Assert.True(mdnsOk.IsSuccess);

        const string mdnsServices = """
            List of discovered mdns services
            adb-R58M42ABCDE-k9Lm	_adb-tls-pairing._tcp.	192.168.1.42:37123
            adb-R58M42ABCDE-k9Lm	_adb-tls-connect._tcp.	192.168.1.42:41555
            """;
        var services = AdbParsers.ParseMdnsServices(mdnsServices);
        Assert.True(services.IsSuccess);
        Assert.Equal(2, services.Value.Count);
        Assert.Equal(WirelessServiceKind.TlsPairing, services.Value[0].Kind);
        Assert.Equal(WirelessServiceKind.TlsConnect, services.Value[1].Kind);

        // adb connect exits 0 even on connection refusal — parser must reject false success!
        var refused = AdbParsers.EvaluateWirelessConnectOutput("failed to connect to '192.168.1.42:5555': Connection refused");
        Assert.False(refused.IsSuccess);
        Assert.Equal(ErrorCode.ConnectionRefused, refused.Error.Code);

        var connected = AdbParsers.EvaluateWirelessConnectOutput("connected to 192.168.1.42:41555");
        Assert.True(connected.IsSuccess);

        var paired = AdbParsers.EvaluateWirelessPairOutput("Successfully paired to 192.168.1.42:37123 [guid=adb-R58M42ABCDE]");
        Assert.True(paired.IsSuccess);

        var badPair = AdbParsers.EvaluateWirelessPairOutput("Failed: Wrong password or connection was dropped.");
        Assert.False(badPair.IsSuccess);
        Assert.Equal(ErrorCode.PairingFailed, badPair.Error.Code);
    }

    [Fact]
    public async Task UsbMonitors_DetectDirectoryNodeChangesAndStartStopCleanly()
    {
        var fakeUsbRoot = Path.Combine(_tempDir, "bus-usb");
        Directory.CreateDirectory(fakeUsbRoot);

        await using var linuxMonitor = new LinuxUsbMonitor(NullLogger<LinuxUsbMonitor>.Instance, fakeUsbRoot);
        var arrivedTcs = new TaskCompletionSource<UsbChangeEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        linuxMonitor.UsbChanged += (_, ev) =>
        {
            if (ev.Kind == UsbChangeKind.DeviceArrived)
            {
                arrivedTcs.TrySetResult(ev);
            }
        };

        linuxMonitor.Start();
        Assert.True(linuxMonitor.IsNativeMonitoringActive);

        await File.WriteAllTextAsync(Path.Combine(fakeUsbRoot, "001-002"), "usb-node");
        var arrived = await arrivedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(UsbChangeKind.DeviceArrived, arrived.Kind);
        await linuxMonitor.StopAsync();
        Assert.False(linuxMonitor.IsNativeMonitoringActive);

        if (OperatingSystem.IsWindows())
        {
            await using var winMonitor = new WindowsUsbMonitor(NullLogger<WindowsUsbMonitor>.Instance);
            winMonitor.Start();
            winMonitor.Start(); // Idempotent overlapping start guard
            Assert.True(winMonitor.IsNativeMonitoringActive);

            await Task.WhenAll(winMonitor.StopAsync(), winMonitor.StopAsync());
            Assert.False(winMonitor.IsNativeMonitoringActive);

            // Safe restart after shutdown completes
            winMonitor.Start();
            Assert.True(winMonitor.IsNativeMonitoringActive);
            winMonitor.Dispose();
            Assert.False(winMonitor.IsNativeMonitoringActive);
        }

        if (OperatingSystem.IsMacOS())
        {
            await using var macMonitor = new MacOsIokitUsbMonitor(NullLogger<MacOsIokitUsbMonitor>.Instance);
            await macMonitor.StopAsync();
            Assert.False(macMonitor.IsNativeMonitoringActive);
        }
    }
}
