using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using DroidForge.Infrastructure.Adb;
using DroidForge.Infrastructure.Usb;
using DroidForge.Platform;
using DroidForge.Platform.Abstractions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DroidForge.Infrastructure.Tests;

public sealed class PlatformToolsAndUsbMonitorTests : IDisposable
{
    private readonly string _tempDir;

    public PlatformToolsAndUsbMonitorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "droidforge-ptools-tests-" + Guid.NewGuid().ToString("N"));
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
        }
    }

    [Fact]
    public void LinuxUsbMonitor_ParsesKernelKobjectUeventPayloadsCleanly()
    {
        var addPayload = Encoding.UTF8.GetBytes("add@/devices/pci/usb1/1-1\0ACTION=add\0DEVPATH=/devices/pci/usb1/1-1\0SUBSYSTEM=usb\0DEVTYPE=usb_device\0");
        Assert.Equal(UsbChangeKind.DeviceArrived, LinuxUsbMonitor.ParseUeventPayload(addPayload, out var addPath));
        Assert.Equal("/devices/pci/usb1/1-1", addPath);

        var removePayload = Encoding.UTF8.GetBytes("remove@/devices/pci/usb1/1-1\0ACTION=remove\0DEVPATH=/devices/pci/usb1/1-1\0SUBSYSTEM=usb\0DEVTYPE=usb_device\0");
        Assert.Equal(UsbChangeKind.DeviceRemoved, LinuxUsbMonitor.ParseUeventPayload(removePayload, out _));

        var diskPayload = Encoding.UTF8.GetBytes("add@/devices/block/sda\0ACTION=add\0SUBSYSTEM=block\0");
        Assert.Null(LinuxUsbMonitor.ParseUeventPayload(diskPayload, out _));
    }

    [Fact]
    public void PlatformToolsDownloader_ParsesOfficialXmlCatalogForCurrentHost()
    {
        const string sampleXml = """
            <sdk:sdk-repository xmlns:sdk="http://schemas.android.com/sdk/android/repo/repository2/03">
              <remotePackage path="platform-tools">
                <revision><major>35</major><minor>0</minor><micro>2</micro></revision>
                <archives>
                  <archive>
                    <complete>
                      <size>6200000</size>
                      <checksum type="sha1">1234567890abcdef1234567890abcdef12345678</checksum>
                      <url>platform-tools_r35.0.2-windows.zip</url>
                    </complete>
                    <host-os>windows</host-os>
                  </archive>
                  <archive>
                    <complete>
                      <size>5900000</size>
                      <checksum type="sha1">abcdef1234567890abcdef1234567890abcdef12</checksum>
                      <url>platform-tools_r35.0.2-linux.zip</url>
                    </complete>
                    <host-os>linux</host-os>
                  </archive>
                </archives>
              </remotePackage>
            </sdk:sdk-repository>
            """;

        var win = PlatformToolsDownloader.ParseManifestForHost(sampleXml, OperatingSystemKind.Windows);
        Assert.True(win.IsSuccess);
        Assert.Equal("35.0.2", win.Value.Version);
        Assert.Equal("https://dl.google.com/android/repository/platform-tools_r35.0.2-windows.zip", win.Value.DownloadUrl);

        var linux = PlatformToolsDownloader.ParseManifestForHost(sampleXml, OperatingSystemKind.Linux);
        Assert.True(linux.IsSuccess);
        Assert.Equal("https://dl.google.com/android/repository/platform-tools_r35.0.2-linux.zip", linux.Value.DownloadUrl);
    }

    [Fact]
    public async Task PlatformToolsDownloader_VerifiesLicenseChecksumAndZipSlipAndPreservesExistingToolsOnFailure()
    {
        var platform = new FakePlatformService(_tempDir);
        var adbName = platform.GetExecutableFileName("adb");
        var fbName = platform.GetExecutableFileName("fastboot");

        var validZip = BuildZipBytes([
            ($"platform-tools/{adbName}", Encoding.UTF8.GetBytes("FAKE-ADB-35")),
            ($"platform-tools/{fbName}", Encoding.UTF8.GetBytes("FAKE-FB-35")),
        ]);
        var validSha256 = Convert.ToHexString(SHA256.HashData(validZip)).ToLowerInvariant();
        var validSha1 = Convert.ToHexString(SHA1.HashData(validZip)).ToLowerInvariant();

        var handler = new StubHttpHandler
        {
            ZipBytes = validZip,
        };

        var downloader = new PlatformToolsDownloader(platform, NullLogger<PlatformToolsDownloader>.Instance, handler);
        var manifest = new PlatformToolsReleaseInfo(
            "35.0.2",
            "https://dl.google.com/android/repository/platform-tools_r35.0.2-test.zip",
            validZip.Length,
            validSha1,
            "sha1");

        // 1. Must reject without explicit license acceptance
        var unaccepted = await downloader.DownloadAndInstallAsync(androidSdkLicenseAccepted: false, expectedManifest: manifest);
        Assert.False(unaccepted.IsSuccess);
        Assert.Equal(ErrorCode.ConfirmationDeclined, unaccepted.Error.Code);

        // 2. Seed existing install and ensure bad SHA-256 leaves existing executable untouched
        Directory.CreateDirectory(downloader.InstallDirectory);
        var existingAdb = Path.Combine(downloader.InstallDirectory, adbName);
        await File.WriteAllTextAsync(existingAdb, "ORIGINAL-ADB");

        var badChecksum = await downloader.DownloadAndInstallAsync(
            androidSdkLicenseAccepted: true,
            expectedManifest: manifest,
            explicitExpectedSha256Hex: new string('0', 64));
        Assert.False(badChecksum.IsSuccess);
        Assert.Equal(ErrorCode.VerificationFailed, badChecksum.Error.Code);
        Assert.Equal("ORIGINAL-ADB", await File.ReadAllTextAsync(existingAdb));

        // 3. Zip Slip archive must be rejected safely
        var zipSlipBytes = BuildZipBytes([("../escape.txt", Encoding.UTF8.GetBytes("evil"))]);
        handler.ZipBytes = zipSlipBytes;
        var slipManifest = manifest with
        {
            ExpectedSizeBytes = zipSlipBytes.Length,
            ExpectedChecksumHex = Convert.ToHexString(SHA1.HashData(zipSlipBytes)).ToLowerInvariant(),
        };
        var slipRes = await downloader.DownloadAndInstallAsync(androidSdkLicenseAccepted: true, expectedManifest: slipManifest);
        Assert.False(slipRes.IsSuccess);
        Assert.False(File.Exists(Path.Combine(_tempDir, "escape.txt")));
        Assert.Equal("ORIGINAL-ADB", await File.ReadAllTextAsync(existingAdb));

        // 4. Valid archive + matching SHA-256 swaps atomically and returns verified executables
        handler.ZipBytes = validZip;
        var okRes = await downloader.DownloadAndInstallAsync(
            androidSdkLicenseAccepted: true,
            expectedManifest: manifest,
            explicitExpectedSha256Hex: validSha256);

        Assert.True(okRes.IsSuccess);
        Assert.Equal(validSha256, okRes.Value.ArchiveSha256Hex);
        Assert.True(File.Exists(okRes.Value.AdbPath));
        Assert.True(File.Exists(okRes.Value.FastbootPath));
        Assert.Equal("FAKE-ADB-35", await File.ReadAllTextAsync(okRes.Value.AdbPath));
    }

    private static byte[] BuildZipBytes((string EntryName, byte[] Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = archive.CreateEntry(name);
                using var es = entry.Open();
                es.Write(content, 0, content.Length);
            }
        }

        return ms.ToArray();
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        public byte[] ZipBytes { get; set; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(ZipBytes),
            };
            return Task.FromResult(resp);
        }
    }

    private sealed class FakePlatformService(string dataDir) : IPlatformService
    {
        public OperatingSystemKind OperatingSystem => OperatingSystemKind.Windows;
        public string OperatingSystemDescription => "TestHost";
        public string ApplicationDataDirectory => dataDir;
        public string? LegacyApplicationDataDirectory => null;
        public bool UsingLegacyEnvironmentOverride => false;
        public string LogDirectory => Path.Combine(dataDir, "logs");
        public string DatabasePath => Path.Combine(dataDir, "droidforge.db");
        public string SettingsPath => Path.Combine(dataDir, "settings.json");
        public string GetExecutableFileName(string baseName) => baseName + ".exe";
        public IReadOnlyList<ToolSearchLocation> GetToolSearchLocations(ToolKind kind) => [];
        public IReadOnlyList<string> GetConnectionTroubleshootingHints() => [];
        public IReadOnlyList<string> GetKnownLimitations() => [];
    }
}
