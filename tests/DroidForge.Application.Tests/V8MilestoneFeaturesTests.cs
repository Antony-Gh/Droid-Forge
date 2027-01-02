using System.Security.Cryptography;
using System.Text;
using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using Xunit;

namespace DroidForge.Application.Tests;

public sealed class V8MilestoneFeaturesTests : IDisposable
{
    private readonly string _tempDir;

    public V8MilestoneFeaturesTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "df-v8-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public void DeviceDiffAdvisor_ComparesDevicesAndMarksDifferencesAccurately()
    {
        var left = new AndroidDevice
        {
            Serial = "SERIAL_ONE_111",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
            Info = new DeviceInfo
            {
                Manufacturer = "Google",
                Model = "Pixel 9",
                AndroidVersion = "15",
                SdkLevel = 35,
                SecurityPatch = "2026-12-05",
                BuildId = "AP4A.1",
                CpuAbi = "arm64-v8a",
                ActiveSlot = "_a",
                Battery = new BatteryInfo { Level = 85, Scale = 100, Status = BatteryChargingStatus.Charging, TemperatureCelsius = 30.2 },
                Storage = new StorageInfo { MountPoint = "/data", TotalBytes = 128L * 1024 * 1024 * 1024, UsedBytes = 64L * 1024 * 1024 * 1024, AvailableBytes = 64L * 1024 * 1024 * 1024 },
            },
        };

        var right = new AndroidDevice
        {
            Serial = "SERIAL_TWO_222",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.WirelessTls,
            Info = new DeviceInfo
            {
                Manufacturer = "Samsung",
                Model = "SM-S928B",
                AndroidVersion = "14",
                SdkLevel = 34,
                SecurityPatch = "2026-10-01",
                BuildId = "UP1A.2",
                CpuAbi = "arm64-v8a",
                ActiveSlot = "_a",
                Battery = new BatteryInfo { Level = 40, Scale = 100, Status = BatteryChargingStatus.Discharging, TemperatureCelsius = 28.0 },
                Storage = new StorageInfo { MountPoint = "/data", TotalBytes = 256L * 1024 * 1024 * 1024, UsedBytes = 136L * 1024 * 1024 * 1024, AvailableBytes = 120L * 1024 * 1024 * 1024 },
            },
        };

        var report = DeviceDiffAdvisor.Compare(left, right, maskSerials: true);
        Assert.Equal("Pixel 9", report.LeftTitle);
        Assert.Equal("SM-S928B", report.RightTitle);
        Assert.True(report.DifferenceCount >= 6);
        Assert.Contains(report.Rows, r => r.Field == "Manufacturer" && r.IsDifferent && r.LeftValue == "Google" && r.RightValue == "Samsung");
        Assert.Contains(report.Rows, r => r.Field == "CPU ABI" && !r.IsDifferent && r.LeftValue == "arm64-v8a");
        Assert.DoesNotContain(report.Rows, r => r.LeftValue.Contains("SERIAL_ONE_111", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BackupArchiveCrypto_StreamsMultiChunkEncryptionAndRejectsTamperingOrWrongKey()
    {
        var largePlain = new byte[(64 * 1024) + 1337]; // > 1 chunk so chunk-boundary AAD & EOF logic is exercised
        RandomNumberGenerator.Fill(largePlain);

        using var plainIn = new MemoryStream(largePlain);
        using var cipherOut = new MemoryStream();
        await BackupArchiveCrypto.EncryptStreamAsync(plainIn, cipherOut, "bkp-multi-1", "Passphrase#1", kdfIterations: 10_000);

        // Wrong passphrase throws CryptographicException
        cipherOut.Position = 0;
        using var wrongOut = new MemoryStream();
        await Assert.ThrowsAnyAsync<CryptographicException>(() =>
            BackupArchiveCrypto.DecryptStreamAsync(cipherOut, wrongOut, "bkp-multi-1", "WrongPass"));

        // Truncated ciphertext fails EOF AAD verification
        var bytes = cipherOut.ToArray();
        using var truncatedStream = new MemoryStream(bytes[..^10]);
        using var truncOut = new MemoryStream();
        await Assert.ThrowsAnyAsync<Exception>(() =>
            BackupArchiveCrypto.DecryptStreamAsync(truncatedStream, truncOut, "bkp-multi-1", "Passphrase#1"));

        // Valid decryption recovers byte-for-byte plaintext
        cipherOut.Position = 0;
        using var decryptedOut = new MemoryStream();
        await BackupArchiveCrypto.DecryptStreamAsync(cipherOut, decryptedOut, "bkp-multi-1", "Passphrase#1");
        Assert.Equal(largePlain, decryptedOut.ToArray());
    }

    [Fact]
    public async Task DynamicPartitionAndHashAdvisor_ParsesSuperLogicalPartitionsAndVerifiesSidecars()
    {
        var vars = new List<DeviceProperty>
        {
            new("super-partition-name", "super"),
            new("is-userspace", "yes"),
            new("current-slot", "a"),
            new("slot-count", "2"),
            new("slot-successful:a", "yes"),
            new("slot-unbootable:b", "no"),
            new("is-logical:system_a", "yes"),
            new("partition-size:system_a", "0x40000000"),
            new("partition-type:system_a", "ext4"),
            new("is-logical:boot_a", "no"),
            new("partition-size:boot_a", "67108864"),
        };

        var layout = DynamicPartitionAndHashAdvisor.ParseFromFastbootVariables("FBV8", vars);
        Assert.True(layout.IsUserspaceFastbootd);
        Assert.True(layout.HasDynamicPartitions);
        Assert.Equal("super", layout.SuperPartitionName);
        Assert.Equal("a", layout.CurrentSlot);
        Assert.Equal(2, layout.SlotCount);
        Assert.Equal(2, layout.Partitions.Count);
        var sysPart = Assert.Single(layout.Partitions, p => p.PartitionName == "system_a");
        Assert.True(sysPart.IsLogical);
        Assert.Equal(0x40000000L, sysPart.SizeBytes);
        Assert.Equal("ext4", sysPart.FilesystemType);

        var fwFile = Path.Combine(_tempDir, "ota_update.zip");
        var content = "OTA-PAYLOAD-DATA-V8"u8.ToArray();
        await File.WriteAllBytesAsync(fwFile, content);
        var sha = Convert.ToHexStringLower(SHA256.HashData(content));

        var manifestText = $"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa  other.zip\n{sha} *ota_update.zip\n";
        var okRes = await DynamicPartitionAndHashAdvisor.VerifyFileAgainstChecksumTextAsync(fwFile, manifestText);
        Assert.True(okRes.IsMatch);
        Assert.Equal("SHA-256", okRes.Algorithm);
        Assert.Equal(sha, okRes.ActualHex);

        var badRes = await DynamicPartitionAndHashAdvisor.VerifyFileAgainstChecksumTextAsync(fwFile, new string('0', 64));
        Assert.False(badRes.IsMatch);
    }

    [Fact]
    public void AppProfilerAndUiParser_ParsesProfilerTelemetryXxeSafeUiXmlAndValidatesDeepLinks()
    {
        var meminfo = """
            ** MEMINFO in pid 4210 [com.example.shop] **
                   Java Heap:    18432
                 Native Heap:    12288
                   TOTAL PSS:    51200       TOTAL RSS:    92160
                       Views:      148        Activities:        2
            """;
        var cpu = "  12% 4210/com.example.shop: 8.1% user + 3.9% kernel";
        var net = "  uid=10245 pkg=com.example.shop rb=1048576 tb=262144";

        var prof = AppProfilerAndUiParser.ParseAppRuntimeProfile("com.example.shop", meminfo, cpu, net, DateTimeOffset.UtcNow);
        Assert.Equal(51200L, prof.TotalPssKilobytes);
        Assert.Equal(18432L, prof.JavaHeapKilobytes);
        Assert.Equal(12288L, prof.NativeHeapKilobytes);
        Assert.Equal(148, prof.ViewCount);
        Assert.Equal(2, prof.ActivityCount);
        Assert.Contains("12% 4210/com.example.shop", prof.CpuSummaryLine, StringComparison.Ordinal);

        var uiXml = """
            <hierarchy rotation="0">
              <node index="0" text="" resource-id="" class="android.widget.FrameLayout" bounds="[0,0][1080,2400]" clickable="false">
                <node index="0" text="Checkout" resource-id="com.example.shop:id/btn_checkout" class="android.widget.Button" bounds="[48,1800][1032,1940]" clickable="true" enabled="true" />
              </node>
            </hierarchy>
            """;
        var uiDump = AppProfilerAndUiParser.ParseUiHierarchyXml("PIX9V8", uiXml, DateTimeOffset.UtcNow);
        Assert.Equal(2, uiDump.NodeCount);
        Assert.Equal(1, uiDump.ClickableCount);
        Assert.Contains(uiDump.Nodes, n => n.Clickable && n.Text == "Checkout" && n.Bounds == "[48,1800][1032,1940]");

        // XXE DTD is strictly prohibited
        var xxeXml = """
            <!DOCTYPE foo [<!ENTITY xxe SYSTEM "file:///etc/passwd">]>
            <hierarchy><node text="&xxe;" /></hierarchy>
            """;
        Assert.ThrowsAny<Exception>(() => AppProfilerAndUiParser.ParseUiHierarchyXml("PIX9V8", xxeXml, DateTimeOffset.UtcNow));

        // Deep-link URI validation blocks shell injection while allowing standard & custom schemes
        Assert.True(AppProfilerAndUiParser.ValidateDeepLinkUri("myapp://product/42?ref=cli", out var okUri, out _));
        Assert.Equal("myapp", okUri!.Scheme);
        Assert.False(AppProfilerAndUiParser.ValidateDeepLinkUri("https://evil.com;rm -rf /", out _, out _));
        Assert.False(AppProfilerAndUiParser.ValidateDeepLinkUri("not a uri", out _, out _));

        // Bounds center parser computes exact tap point and rejects inverted/malformed rects
        Assert.True(AppProfilerAndUiParser.TryParseBoundsCenter("[48,1800][1032,1940]", out var cx, out var cy, out var bw, out var bh));
        Assert.Equal(540, cx);
        Assert.Equal(1870, cy);
        Assert.Equal(984, bw);
        Assert.Equal(140, bh);
        Assert.False(AppProfilerAndUiParser.TryParseBoundsCenter("[200,200][100,100]", out _, out _, out _, out _));
        Assert.False(AppProfilerAndUiParser.TryParseBoundsCenter("[0,0][200,100];whoami", out _, out _, out _, out _));

        // Frame jank parser (dumpsys gfxinfo framestats)
        var gfx = """
            Total frames rendered: 120
            Janky frames: 18 (15.00%)
            50th percentile: 7ms
            90th percentile: 14ms
            95th percentile: 22ms
            99th percentile: 39ms
            Number Missed Vsync: 4
            Number High input latency: 1
            Number Slow UI thread: 5
            Number Slow bitmap uploads: 2
            Number Slow issue draw commands: 6
            """;
        var jank = AppProfilerAndUiParser.ParseFrameJankReport("com.example.shop", gfx, DateTimeOffset.UtcNow);
        Assert.Equal(120, jank.TotalFrames);
        Assert.Equal(18, jank.JankyFrames);
        Assert.Equal(15.0, jank.JankyPercent, 2);
        Assert.Equal(7, jank.Percentile50Ms);
        Assert.Equal(22, jank.Percentile95Ms);
        Assert.Equal(39, jank.Percentile99Ms);
        Assert.Equal(4, jank.MissedVsyncCount);
        Assert.Equal(5, jank.SlowUiThreadCount);

        Assert.Contains("gfx", AppProfilerAndUiParser.GetAllowlistedPerfettoCategories(PerfettoTracePreset.UiRendering));
        Assert.Contains("sched", AppProfilerAndUiParser.GetAllowlistedPerfettoCategories(PerfettoTracePreset.CpuScheduling));
    }
}
