using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using DroidForge.Application;
using DroidForge.Application.Operations;
using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Infrastructure;
using DroidForge.Infrastructure.Database;
using DroidForge.Platform.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DroidForge.Integration.Tests;

public sealed class Phase15ConnectionIntegrationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _fakeBinDir;

    public Phase15ConnectionIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "droidforge-p15-int-" + Guid.NewGuid().ToString("N"));
        _fakeBinDir = Path.Combine(_tempDir, "bin");
        Directory.CreateDirectory(_fakeBinDir);

        File.WriteAllText(Path.Combine(_fakeBinDir, OperatingSystem.IsWindows() ? "adb.exe" : "adb"), "mock-adb");
        File.WriteAllText(Path.Combine(_fakeBinDir, OperatingSystem.IsWindows() ? "fastboot.exe" : "fastboot"), "mock-fb");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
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
    public async Task UnifiedAdbAndFastboot_FallbackGetVar_WirelessPairingWithoutSecretLeak_AndUsbHotPlugScan()
    {
        var runner = new MultiToolProcessRunner();
        var usbMonitor = new FakeUsbMonitor();

        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddDroidForgeApplication();
        services.AddDroidForgeInfrastructure(new TestPlatform(_tempDir, _fakeBinDir));
        services.AddSingleton<IProcessRunner>(runner);
        services.AddSingleton<IUsbMonitor>(usbMonitor);
        services.AddSingleton<IConfirmationService>(new AutoAcceptConfirmation());

        using var sp = services.BuildServiceProvider();
        await sp.GetRequiredService<DatabaseMigrator>().MigrateAsync();
        await sp.GetRequiredService<IOperationEngine>().InitializeAsync();
        await sp.GetRequiredService<IToolRegistry>().DetectAsync();

        var registry = sp.GetRequiredService<IDeviceRegistry>();
        var maintenance = sp.GetRequiredService<IDeviceMaintenanceService>();

        // 1. Initial scan merges ADB online device + Fastboot bootloader device (whose 'getvar all' fails, exercising per-var fallback)
        await registry.RefreshAsync();
        Assert.Equal(2, registry.Devices.Count);
        Assert.Equal(1, registry.ConnectionState.FastbootDevices);
        Assert.True(registry.ConnectionState.IsMdnsSupported);

        var fbDevice = Assert.Single(registry.Devices, d => d.Engine == DeviceEngine.Fastboot);
        Assert.Equal("FBBOOT001", fbDevice.Serial);
        Assert.Equal(DeviceMode.Fastbootd, fbDevice.Mode); // 'is-userspace: yes' upgraded mode to Fastbootd!
        Assert.Equal("cheetah", fbDevice.FastbootInfo?.Product);
        Assert.Equal(BootloaderLockState.Locked, fbDevice.FastbootInfo?.LockState);

        // 2. Rebooting Fastboot device routes to fastboot -s FBBOOT001 reboot (and rejects Sideload on Fastboot)
        var (_, invalidFbReboot) = await maintenance.RebootDeviceAsync("FBBOOT001", RebootMode.Sideload);
        Assert.False(invalidFbReboot.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, invalidFbReboot.Error.Code);

        var (_, validFbReboot) = await maintenance.RebootDeviceAsync("FBBOOT001", RebootMode.System);
        Assert.True(validFbReboot.IsSuccess);
        Assert.Contains(runner.FastbootCalls, c => c == "-s FBBOOT001 reboot");

        // 3. Wireless Debugging: mDNS discovery -> Pair (secret must NOT appear in audit logs) -> Connect -> Disconnect
        var (_, mdnsRes) = await maintenance.DiscoverWirelessServicesAsync();
        Assert.True(mdnsRes.IsSuccess);
        Assert.Single(mdnsRes.Value);

        const string secretCode = "918273";
        var (pairRecord, pairRes) = await maintenance.PairWirelessDeviceAsync("192.168.1.88:39111", secretCode);
        Assert.True(pairRes.IsSuccess);
        Assert.DoesNotContain(pairRecord.Log, l => l.Message.Contains(secretCode, StringComparison.Ordinal));
        Assert.Contains(runner.AdbCalls, c => c == "pair 192.168.1.88:39111");
        Assert.DoesNotContain(runner.AdbCalls, c => c.Contains(secretCode, StringComparison.Ordinal));
        Assert.Equal($"{secretCode}\n", runner.LastStandardInput);

        runner.IncludeWirelessDevice = true;
        var (_, connRes) = await maintenance.ConnectWirelessDeviceAsync("192.168.1.88:42555");
        Assert.True(connRes.IsSuccess);
        Assert.Equal(3, registry.Devices.Count);

        runner.IncludeWirelessDevice = false;
        var (_, discRes) = await maintenance.DisconnectWirelessDeviceAsync("192.168.1.88:42555");
        Assert.True(discRes.IsSuccess);
        Assert.Equal(2, registry.Devices.Count);

        // 4. Native USB hot-plug event triggers debounced automatic refresh via AutoRefreshCoordinator
        var coordinator = sp.GetRequiredService<IAutoRefreshCoordinator>();
        coordinator.Start();
        try
        {
            var refreshedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            runner.ExtraUsbSerial = "HOTPLUG999";
            registry.StateChanged += (_, _) =>
            {
                if (registry.Devices.Any(d => d.Serial == "HOTPLUG999"))
                {
                    refreshedTcs.TrySetResult();
                }
            };

            usbMonitor.SimulateArrival();
            await refreshedTcs.Task.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.Contains(registry.Devices, d => d.Serial == "HOTPLUG999");
        }
        finally
        {
            await coordinator.StopAsync();
        }
    }

    [Fact]
    public async Task EndToEndDiStack_VerifiesCompanionPersistsPresetsSwitchesTcpIpAndExportsMeminfo()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=DroidForge Integration Companion", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        var certHex = Convert.ToHexString(cert.RawData);
        var expectedSha256 = Convert.ToHexString(SHA256.HashData(cert.RawData));

        var runner = new MultiToolProcessRunner { CompanionCertHex = certHex };
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddDroidForgeApplication();
        services.AddDroidForgeInfrastructure(new TestPlatform(_tempDir, _fakeBinDir));
        services.AddSingleton<IProcessRunner>(runner);
        services.AddSingleton<IUsbMonitor>(new FakeUsbMonitor());
        services.AddSingleton<IConfirmationService>(new AutoAcceptConfirmation());

        using var sp = services.BuildServiceProvider();
        await sp.GetRequiredService<DatabaseMigrator>().MigrateAsync();
        await sp.GetRequiredService<IOperationEngine>().InitializeAsync();
        var settings = sp.GetRequiredService<ISettingsService>();
        await settings.InitializeAsync();
        await sp.GetRequiredService<IToolRegistry>().DetectAsync();
        await sp.GetRequiredService<IDeviceRegistry>().RefreshAsync();

        // 1. Settings persistence for CompanionProfile and PortForwardPresets
        var profile = new CompanionHelperProfile
        {
            DisplayName = "Optional Integration Helper",
            PackageName = "org.example.companion",
            ExpectedSignerSha256 = expectedSha256,
            MinVersionCode = 10,
        };
        var saveRes = await settings.UpdateAsync(settings.Current with
        {
            CompanionProfile = profile,
            PortForwardPresets = [new SavedPortForwardPreset("Metro", AdbForwardDirection.Reverse, 8081, 8081)],
        });
        Assert.True(saveRes.IsSuccess);

        // 2. CompanionVerificationService through real AdbPackageClient + AdbPackageParsers DER extraction
        var companionSvc = sp.GetRequiredService<ICompanionVerificationService>();
        var compRes = await companionSvc.InspectCompanionAsync("ADBONLINE01", settings.Current.CompanionProfile);
        Assert.True(compRes.IsSuccess);
        Assert.Equal(CompanionVerificationState.Verified, compRes.Value.State);
        Assert.Equal(CompanionVerificationSource.DumpsysSignatures, compRes.Value.Source);
        Assert.Equal(expectedSha256, compRes.Value.ObservedSignerSha256);

        // 3. PROP-05 Legacy adb tcpip 5555 -> adb usb revert workflow
        var maintenance = sp.GetRequiredService<IDeviceMaintenanceService>();
        var (_, tcpRes) = await maintenance.EnableWirelessTcpIpAsync("ADBONLINE01", 5555);
        Assert.True(tcpRes.IsSuccess);
        var (_, usbRes) = await maintenance.RevertAdbToUsbAsync("ADBONLINE01");
        Assert.True(usbRes.IsSuccess);

        // 4. RepairCenter meminfo query + bundle export writing meminfo.json and meminfo.txt
        var repair = sp.GetRequiredService<IRepairCenterService>();
        var memRes = await repair.GetMemoryDiagnosticsAsync("ADBONLINE01");
        Assert.True(memRes.IsSuccess);
        var exportRes = await repair.ExportDiagnosticsBundleAsync(null, null, memRes.Value, _tempDir);
        Assert.True(exportRes.IsSuccess);
        Assert.True(File.Exists(Path.Combine(exportRes.Value, "meminfo.json")));
        Assert.True(File.Exists(Path.Combine(exportRes.Value, "meminfo.txt")));
    }

    private sealed class AutoAcceptConfirmation : IConfirmationService
    {
        public Task<bool> ConfirmAsync(ConfirmationRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    private sealed class FakeUsbMonitor : IUsbMonitor
    {
        public bool IsNativeMonitoringActive { get; private set; }
        public string MechanismDescription => "Simulated Native USB Monitor";
        public event EventHandler<UsbChangeEvent>? UsbChanged;

        public void Start() => IsNativeMonitoringActive = true;
        public Task StopAsync()
        {
            IsNativeMonitoringActive = false;
            return Task.CompletedTask;
        }

        public void Dispose() => IsNativeMonitoringActive = false;

        public ValueTask DisposeAsync() => new(StopAsync());

        public void SimulateArrival() =>
            UsbChanged?.Invoke(this, new UsbChangeEvent(UsbChangeKind.DeviceArrived, DateTimeOffset.UtcNow, "test-arrival"));
    }

    private sealed class MultiToolProcessRunner : IProcessRunner
    {
        public List<string> AdbCalls { get; } = [];
        public List<string> FastbootCalls { get; } = [];
        public string? LastStandardInput { get; private set; }
        public bool IncludeWirelessDevice { get; set; }
        public string? ExtraUsbSerial { get; set; }
        public string? CompanionCertHex { get; set; }

        public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
        {
            var exe = Path.GetFileNameWithoutExtension(request.FileName).ToLowerInvariant();
            var args = string.Join(' ', request.Arguments);

            if (exe == "fastboot")
            {
                lock (FastbootCalls)
                {
                    FastbootCalls.Add(args);
                }

                return Task.FromResult(HandleFastboot(args));
            }

            lock (AdbCalls)
            {
                AdbCalls.Add(args);
                if (request.StandardInputText is not null)
                {
                    LastStandardInput = request.StandardInputText;
                }
            }

            return Task.FromResult(HandleAdb(args, request.StandardInputText));
        }

        private ProcessResult HandleAdb(string args, string? stdin)
        {
            if (args == "version")
            {
                return new ProcessResult { ExitCode = 0, StandardOutput = "Android Debug Bridge version 1.0.41\nVersion 37.0.0\n" };
            }

            if (args == "mdns check")
            {
                return new ProcessResult { ExitCode = 0, StandardOutput = "mdns daemon version [adb discovery 0.0.0]\n" };
            }

            if (args == "mdns services")
            {
                return new ProcessResult
                {
                    ExitCode = 0,
                    StandardOutput = "List of discovered mdns services\nadb-PIXEL-abc\t_adb-tls-pairing._tcp.\t192.168.1.88:39111\n",
                };
            }

            if (args == "pair 192.168.1.88:39111" && string.Equals(stdin?.Trim(), "918273", StringComparison.Ordinal))
            {
                return new ProcessResult { ExitCode = 0, StandardOutput = "Enter pairing code: Successfully paired to 192.168.1.88:39111 [guid=adb-PIXEL-abc]\n" };
            }

            if (args == "connect 192.168.1.88:42555")
            {
                return new ProcessResult { ExitCode = 0, StandardOutput = "connected to 192.168.1.88:42555\n" };
            }

            if (args == "disconnect 192.168.1.88:42555")
            {
                return new ProcessResult { ExitCode = 0, StandardOutput = "disconnected 192.168.1.88:42555\n" };
            }

            if (args == "devices -l")
            {
                var lines = "List of devices attached\nADBONLINE01 device usb:1-1 model:Pixel_8 transport_id:1\n";
                if (IncludeWirelessDevice)
                {
                    lines += "192.168.1.88:42555 offline transport_id:2\n";
                }

                if (ExtraUsbSerial is not null)
                {
                    lines += $"{ExtraUsbSerial} unauthorized usb:1-9 transport_id:3\n";
                }

                return new ProcessResult { ExitCode = 0, StandardOutput = lines };
            }

            return args switch
            {
                "-s ADBONLINE01 shell getprop" => new ProcessResult { ExitCode = 0, StandardOutput = "[ro.product.model]: [Pixel 8]\n[ro.boot.flash.locked]: [1]\n" },
                "-s ADBONLINE01 shell dumpsys battery" => new ProcessResult { ExitCode = 0, StandardOutput = "  level: 90\n  scale: 100\n" },
                "-s ADBONLINE01 shell df -k /data" => new ProcessResult { ExitCode = 0, StandardOutput = "Filesystem 1K-blocks Used Available Use% Mounted on\n/dev/dm-0 64000000 10000000 54000000 16% /data\n" },
                "-s ADBONLINE01 shell df -k /storage/emulated" => new ProcessResult { ExitCode = 0, StandardOutput = "Filesystem 1K-blocks Used Available Use% Mounted on\n/dev/fuse 64000000 12000000 52000000 19% /storage/emulated\n" },
                "-s ADBONLINE01 shell settings get global device_name" => new ProcessResult { ExitCode = 0, StandardOutput = "Pixel 8\n" },
                "-s ADBONLINE01 shell uname -r" => new ProcessResult { ExitCode = 0, StandardOutput = "6.1.75-android14\n" },
                "-s ADBONLINE01 shell cat /proc/uptime" => new ProcessResult { ExitCode = 0, StandardOutput = "1200.0 2400.0\n" },
                "-s ADBONLINE01 tcpip 5555" => new ProcessResult { ExitCode = 0, StandardOutput = "restarting in TCP mode port: 5555\n" },
                "-s ADBONLINE01 usb" => new ProcessResult { ExitCode = 0, StandardOutput = "restarting in USB mode\n" },
                "-s ADBONLINE01 shell pm path org.example.companion" => new ProcessResult { ExitCode = 0, StandardOutput = "package:/data/app/org.example.companion/base.apk\n" },
                "-s ADBONLINE01 shell dumpsys package org.example.companion" => new ProcessResult
                {
                    ExitCode = 0,
                    StandardOutput = CompanionCertHex is null
                        ? string.Empty
                        : $"Package [org.example.companion] (1):\n  versionCode=12 minSdk=24 targetSdk=35\n  versionName=1.2.0\n  apkSigningVersion=3\n  signatures:[{CompanionCertHex}]\n  User 0: installed=true hidden=false stopped=false\n",
                },
                "-s ADBONLINE01 shell dumpsys meminfo" => new ProcessResult
                {
                    ExitCode = 0,
                    StandardOutput = "Applications Memory Usage (in Kilobytes):\nTotal PSS by process:\n    256,000K: com.android.systemui (pid 2000)\nTotal RAM: 8,388,608K\n Free RAM: 2,097,152K\n Used RAM: 6,291,456K\n",
                },
                _ => new ProcessResult { ExitCode = 1, StandardError = "unhandled adb" },
            };
        }

        private static ProcessResult HandleFastboot(string args) => args switch
        {
            "--version" => new ProcessResult { ExitCode = 0, StandardOutput = "fastboot version 37.0.0\n" },
            "devices -l" => new ProcessResult { ExitCode = 0, StandardOutput = "FBBOOT001\tfastboot usb:1-7\n" },
            "-s FBBOOT001 getvar all" => new ProcessResult { ExitCode = 1, StandardError = "getvar:all FAILED (remote: 'unknown command')" },
            "-s FBBOOT001 getvar product" => new ProcessResult { ExitCode = 0, StandardError = "product: cheetah\nFinished. Total time: 0.001s" },
            "-s FBBOOT001 getvar unlocked" => new ProcessResult { ExitCode = 0, StandardError = "unlocked: no\nFinished. Total time: 0.001s" },
            "-s FBBOOT001 getvar is-userspace" => new ProcessResult { ExitCode = 0, StandardError = "is-userspace: yes\nFinished. Total time: 0.001s" },
            "-s FBBOOT001 getvar current-slot" => new ProcessResult { ExitCode = 0, StandardError = "current-slot: a\nFinished. Total time: 0.001s" },
            "-s FBBOOT001 reboot" => new ProcessResult { ExitCode = 0, StandardError = "Rebooting...\nFinished. Total time: 0.010s" },
            _ => new ProcessResult { ExitCode = 1, StandardError = "FAILED (remote: 'not supported')" },
        };
    }

    private sealed class TestPlatform(string dataDir, string binDir) : IPlatformService
    {
        public OperatingSystemKind OperatingSystem => OperatingSystemKind.Windows;
        public string OperatingSystemDescription => "Integration Host";
        public string ApplicationDataDirectory => dataDir;
        public string LogDirectory => Path.Combine(dataDir, "logs");
        public string DatabasePath => Path.Combine(dataDir, "droidforge.db");
        public string SettingsPath => Path.Combine(dataDir, "settings.json");

        public string GetExecutableFileName(string baseName) =>
            System.OperatingSystem.IsWindows() ? baseName + ".exe" : baseName;

        public IReadOnlyList<ToolSearchLocation> GetToolSearchLocations(ToolKind kind) =>
            [new ToolSearchLocation(binDir, ToolSource.SystemPath)];

        public IReadOnlyList<string> GetConnectionTroubleshootingHints() => ["Hint"];
        public IReadOnlyList<string> GetKnownLimitations() => ["Limitation"];
    }
}
