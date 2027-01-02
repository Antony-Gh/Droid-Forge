using DroidForge.Core.Enums;
using DroidForge.Infrastructure.Companion;
using DroidForge.Infrastructure.Mirror;
using DroidForge.Platform.Abstractions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DroidForge.Infrastructure.Tests;

public sealed class CompanionApkLocatorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "droidforge-apkloc-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public void DiscoverLocalApks_PrioritizesOverrideAndReleaseBuildsAcrossWorkspaceAndAppDirs()
    {
        var baseDir = Path.Combine(_root, "publish");
        var dataDir = Path.Combine(_root, "appdata");
        var repoRoot = Path.Combine(_root, "workspace");
        var subDir = Path.Combine(repoRoot, "src", "DroidForge.Desktop");

        var overrideApk = Path.Combine(_root, "custom", "my-companion.apk");
        var packagedReleaseApk = Path.Combine(baseDir, "companion", "DroidForgeCompanion-8.6.0-release.apk");
        var gradleReleaseApk = Path.Combine(repoRoot, "android", "DroidForgeCompanion", "app", "build", "outputs", "apk", "release", "app-release.apk");
        var gradleDebugApk = Path.Combine(repoRoot, "android", "DroidForgeCompanion", "app", "build", "outputs", "apk", "debug", "app-debug.apk");
        var unrelatedApk = Path.Combine(baseDir, "other-app.apk");

        foreach (var path in new[] { overrideApk, packagedReleaseApk, gradleReleaseApk, gradleDebugApk, unrelatedApk })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, [0x50, 0x4B, 0x03, 0x04]);
        }

        Directory.CreateDirectory(subDir);

        var locator = new CompanionApkLocator(
            new FakePlatformService(dataDir, []),
            applicationBaseDirectory: baseDir,
            currentDirectory: subDir,
            getEnvVar: name => name == CompanionApkLocator.EnvOverrideVariable ? overrideApk : null);

        var discovered = locator.DiscoverLocalApks();

        Assert.Equal(4, discovered.Count);
        Assert.Equal(Path.GetFullPath(overrideApk), discovered[0].FilePath);
        Assert.Equal(Path.GetFullPath(packagedReleaseApk), discovered[1].FilePath);
        Assert.Equal(Path.GetFullPath(gradleReleaseApk), discovered[2].FilePath);
        Assert.True(discovered[2].IsReleaseBuild);
        Assert.Equal(Path.GetFullPath(gradleDebugApk), discovered[3].FilePath);
        Assert.False(discovered[3].IsReleaseBuild);
        Assert.DoesNotContain(discovered, c => c.FilePath.EndsWith("other-app.apk", StringComparison.OrdinalIgnoreCase));

        // macOS .app bundle stores companion APKs in Contents/Resources/tools/companion rather than Contents/MacOS
        var macAppMacOsDir = Path.Combine(_root, "DroidForge.app", "Contents", "MacOS");
        var macResourceApk = Path.Combine(_root, "DroidForge.app", "Contents", "Resources", "tools", "companion", "DroidForgeCompanion-8.6.0-release.apk");
        Directory.CreateDirectory(macAppMacOsDir);
        Directory.CreateDirectory(Path.GetDirectoryName(macResourceApk)!);
        File.WriteAllBytes(macResourceApk, [0x50, 0x4B, 0x03, 0x04]);
        var macLocator = new CompanionApkLocator(
            new FakePlatformService(dataDir, []),
            applicationBaseDirectory: macAppMacOsDir,
            currentDirectory: _root,
            getEnvVar: _ => null);
        Assert.Contains(macLocator.DiscoverLocalApks(), c => c.FilePath == Path.GetFullPath(macResourceApk));
    }

    [Fact]
    public void FfmpegToolManager_DetectsFfmpegUsingToolKindFfmpegSearchLocations()
    {
        var dataDir = Path.Combine(_root, "appdata-ff");
        var customBin = Path.Combine(_root, "ffmpeg-bin");
        Directory.CreateDirectory(customBin);
        var platform = new FakePlatformService(dataDir, [new ToolSearchLocation(customBin, ToolSource.WellKnownLocation)]);
        var exePath = Path.Combine(customBin, platform.GetExecutableFileName("ffmpeg"));
        File.WriteAllText(exePath, "stub-ffmpeg");

        using var mgr = new FfmpegToolManager(platform, NullLogger<FfmpegToolManager>.Instance);
        var status = mgr.DetectInstalled();

        Assert.True(status.IsAvailable);
        Assert.Equal(exePath, status.ExecutablePath);
        Assert.Equal(ToolKind.Ffmpeg, platform.LastRequestedKind);
    }

    private sealed class FakePlatformService(string dataDir, IReadOnlyList<ToolSearchLocation> ffmpegLocations) : IPlatformService
    {
        public ToolKind? LastRequestedKind { get; private set; }
        public OperatingSystemKind OperatingSystem => OperatingSystemKind.Windows;
        public string OperatingSystemDescription => "Test Host";
        public string ApplicationDataDirectory => dataDir;
        public string LogDirectory => Path.Combine(dataDir, "logs");
        public string DatabasePath => Path.Combine(dataDir, "droidforge.db");
        public string SettingsPath => Path.Combine(dataDir, "settings.json");

        public string GetExecutableFileName(string baseName) =>
            System.OperatingSystem.IsWindows() ? baseName + ".exe" : baseName;

        public IReadOnlyList<ToolSearchLocation> GetToolSearchLocations(ToolKind kind)
        {
            LastRequestedKind = kind;
            return kind == ToolKind.Ffmpeg ? ffmpegLocations : [];
        }

        public IReadOnlyList<string> GetConnectionTroubleshootingHints() => [];
        public IReadOnlyList<string> GetKnownLimitations() => [];
    }
}
