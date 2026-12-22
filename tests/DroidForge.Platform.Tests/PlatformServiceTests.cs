using DroidForge.Core.Enums;
using DroidForge.Platform;
using DroidForge.Platform.Abstractions;
using DroidForge.Platform.Linux;
using DroidForge.Platform.MacOS;
using DroidForge.Platform.Windows;
using Xunit;

namespace DroidForge.Platform.Tests;

public sealed class PlatformServiceTests
{
    [Fact]
    public void WindowsPlatformService_UsesDroidForgeDataDirWithLegacyDroidLabFallbackAndRejectsRelativePath()
    {
        var env = new FakePlatformEnvironment
        {
            ApplicationBaseDirectory = @"C:\App\DroidForge",
            PathListSeparator = ';',
            Variables =
            {
                ["ANDROID_HOME"] = @"C:\Android\Sdk",
                ["PATH"] = @".\relative;C:\Tools\PlatformTools;..\unsafe;C:\Tools\PlatformTools",
            },
            SpecialFolders =
            {
                [Environment.SpecialFolder.LocalApplicationData] = @"C:\Users\Test\AppData\Local",
                [Environment.SpecialFolder.ProgramFilesX86] = @"C:\Program Files (x86)",
                [Environment.SpecialFolder.UserProfile] = @"C:\Users\Test",
            },
        };

        var service = new WindowsPlatformService(env);

        Assert.Equal(OperatingSystemKind.Windows, service.OperatingSystem);
        Assert.Equal("adb.exe", service.GetExecutableFileName("adb"));
        Assert.Equal(@"C:\Users\Test\AppData\Local\DroidForge", service.ApplicationDataDirectory);
        Assert.Equal(@"C:\Users\Test\AppData\Local\DroidLab", service.LegacyApplicationDataDirectory);
        Assert.Equal(@"C:\Users\Test\AppData\Local\DroidForge\logs", service.LogDirectory);
        Assert.Equal(@"C:\Users\Test\AppData\Local\DroidForge\droidforge.db", service.DatabasePath);

        var locations = service.GetToolSearchLocations(ToolKind.Adb);
        Assert.DoesNotContain(locations, l => l.Directory.Contains("relative", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(locations, l => l.Directory.Contains("unsafe", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1, locations.Count(l => string.Equals(l.Directory, @"C:\Tools\PlatformTools", StringComparison.OrdinalIgnoreCase)));
        Assert.Contains(locations, l => l.Source == ToolSource.AndroidSdkEnvironment && l.Directory == @"C:\Android\Sdk\platform-tools");
    }

    [Fact]
    public void LinuxAndMacOSPlatformServices_SupportPrimaryAndLegacyDataDirectoryOverrides()
    {
        var linuxEnv = new FakePlatformEnvironment
        {
            ApplicationBaseDirectory = "/opt/droidforge",
            PathListSeparator = ':',
            Variables =
            {
                ["XDG_DATA_HOME"] = "/home/alex/.xdg-data",
            },
            SpecialFolders =
            {
                [Environment.SpecialFolder.UserProfile] = "/home/alex",
            },
        };

        var linux = new LinuxPlatformService(linuxEnv);
        Assert.Equal("adb", linux.GetExecutableFileName("adb"));
        Assert.EndsWith("droidforge", linux.ApplicationDataDirectory, StringComparison.Ordinal);
        Assert.EndsWith("droidlab", linux.LegacyApplicationDataDirectory ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("udev", string.Join(" ", linux.GetConnectionTroubleshootingHints()), StringComparison.OrdinalIgnoreCase);

        // Primary DROIDFORGE_DATA_DIR override takes precedence over legacy DROIDLAB_DATA_DIR
        var macEnvPrimary = new FakePlatformEnvironment
        {
            ApplicationBaseDirectory = "/Applications/DroidForge.app/Contents/MacOS",
            PathListSeparator = ':',
            Variables =
            {
                [PlatformServiceBase.DataDirectoryOverrideVariable] = "/Volumes/Work/DroidForgeData",
                [PlatformServiceBase.LegacyDataDirectoryOverrideVariable] = "/Volumes/Work/OldDroidLabData",
            },
            SpecialFolders =
            {
                [Environment.SpecialFolder.UserProfile] = "/Users/alex",
            },
        };

        var macPrimary = new MacOSPlatformService(macEnvPrimary);
        Assert.Equal("fastboot", macPrimary.GetExecutableFileName("fastboot"));
        Assert.Equal("/Volumes/Work/DroidForgeData", macPrimary.ApplicationDataDirectory);
        Assert.False(macPrimary.UsingLegacyEnvironmentOverride);
        Assert.Null(macPrimary.LegacyApplicationDataDirectory);

        // Legacy DROIDLAB_DATA_DIR override remains honored when DROIDFORGE_DATA_DIR is absent
        var macEnvLegacy = new FakePlatformEnvironment
        {
            ApplicationBaseDirectory = "/Applications/DroidForge.app/Contents/MacOS",
            PathListSeparator = ':',
            Variables =
            {
                [PlatformServiceBase.LegacyDataDirectoryOverrideVariable] = "/Volumes/Work/OldDroidLabData",
            },
            SpecialFolders =
            {
                [Environment.SpecialFolder.UserProfile] = "/Users/alex",
            },
        };

        var macLegacy = new MacOSPlatformService(macEnvLegacy);
        Assert.Equal("/Volumes/Work/OldDroidLabData", macLegacy.ApplicationDataDirectory);
        Assert.True(macLegacy.UsingLegacyEnvironmentOverride);
        var macLimitations = string.Join(" ", macLegacy.GetKnownLimitations());
        Assert.Contains("IOKit", macLimitations, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("v0.1.0", macLimitations, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("remain planned", macLimitations, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PlatformServiceFactory_CreatesCurrentOsService_AndRejectsRelativeEnvOverrides()
    {
        var current = PlatformServiceFactory.CreateForCurrentPlatform();
        Assert.NotEmpty(current.ApplicationDataDirectory);
        Assert.NotEmpty(current.GetConnectionTroubleshootingHints());
        Assert.NotEmpty(current.GetKnownLimitations());

        var relativeEnv = new FakePlatformEnvironment
        {
            ApplicationBaseDirectory = "/opt/droidforge",
            PathListSeparator = ':',
            Variables =
            {
                [PlatformServiceBase.DataDirectoryOverrideVariable] = "relative/data",
                [PlatformServiceBase.LegacyDataDirectoryOverrideVariable] = "../legacy",
            },
            SpecialFolders =
            {
                [Environment.SpecialFolder.UserProfile] = "/home/alex",
            },
        };

        var linux = new LinuxPlatformService(relativeEnv);
        Assert.False(linux.UsingLegacyEnvironmentOverride);
        Assert.EndsWith("droidforge", linux.ApplicationDataDirectory, StringComparison.Ordinal);
        Assert.NotNull(linux.LegacyApplicationDataDirectory);

        var winMixedEnv = new FakePlatformEnvironment
        {
            ApplicationBaseDirectory = @"C:\App\DroidForge",
            PathListSeparator = ';',
            Variables =
            {
                ["PATH"] = @"C:\Tools\PlatformTools;C:/Tools/PlatformTools/;\\buildbox\tools\platform-tools;/posix/only",
            },
            SpecialFolders =
            {
                [Environment.SpecialFolder.LocalApplicationData] = @"C:\Users\Test\AppData\Local",
            },
        };

        var winMixed = new WindowsPlatformService(winMixedEnv);
        var mixedLocations = winMixed.GetToolSearchLocations(ToolKind.Adb);
        Assert.Equal(1, mixedLocations.Count(l => string.Equals(l.Directory, @"C:\Tools\PlatformTools", StringComparison.OrdinalIgnoreCase)));
        Assert.Contains(mixedLocations, l => string.Equals(l.Directory, @"\\buildbox\tools\platform-tools", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(mixedLocations, l => string.Equals(l.Directory, "/posix/only", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void PlatformServices_SearchToolKindFfmpegWithOverrideAppDataAndWellKnownLocations()
    {
        var winEnv = new FakePlatformEnvironment
        {
            ApplicationBaseDirectory = @"C:\App\DroidForge",
            PathListSeparator = ';',
            Variables =
            {
                ["DROIDFORGE_FFMPEG_PATH"] = @"D:\Tools\ffmpeg-lgpl\bin\ffmpeg.exe",
                ["SystemDrive"] = "C:",
            },
            SpecialFolders =
            {
                [Environment.SpecialFolder.LocalApplicationData] = @"C:\Users\Test\AppData\Local",
                [Environment.SpecialFolder.ProgramFiles] = @"C:\Program Files",
            },
        };

        var win = new WindowsPlatformService(winEnv);
        var winFfmpeg = win.GetToolSearchLocations(ToolKind.Ffmpeg);
        Assert.Contains(winFfmpeg, l => l.Source == ToolSource.UserConfigured && l.Directory == @"D:\Tools\ffmpeg-lgpl\bin");
        Assert.Contains(winFfmpeg, l => l.Source == ToolSource.DefaultSdkLocation && l.Directory == @"C:\Users\Test\AppData\Local\DroidForge\tools\ffmpeg");
        Assert.Contains(winFfmpeg, l => l.Source == ToolSource.WellKnownLocation && l.Directory == @"C:\ffmpeg\bin");

        var macEnv = new FakePlatformEnvironment
        {
            ApplicationBaseDirectory = "/Applications/DroidForge.app/Contents/MacOS",
            PathListSeparator = ':',
            Variables =
            {
                ["DROIDFORGE_FFMPEG_PATH"] = "/opt/custom-ffmpeg/bin",
            },
            SpecialFolders =
            {
                [Environment.SpecialFolder.UserProfile] = "/Users/alex",
            },
        };

        var mac = new MacOSPlatformService(macEnv);
        var macFfmpeg = mac.GetToolSearchLocations(ToolKind.Ffmpeg);
        Assert.Contains(macFfmpeg, l => l.Source == ToolSource.UserConfigured && l.Directory == "/opt/custom-ffmpeg/bin");
        Assert.Contains(macFfmpeg, l => l.Source == ToolSource.WellKnownLocation && l.Directory == "/opt/homebrew/bin");
    }

    private sealed class FakePlatformEnvironment : IPlatformEnvironment
    {
        public Dictionary<string, string> Variables { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<Environment.SpecialFolder, string> SpecialFolders { get; } = [];

        public string ApplicationBaseDirectory { get; init; } = AppContext.BaseDirectory;

        public char PathListSeparator { get; init; } = Path.PathSeparator;

        public string? GetEnvironmentVariable(string name) =>
            Variables.GetValueOrDefault(name);

        public string GetFolderPath(Environment.SpecialFolder folder) =>
            SpecialFolders.GetValueOrDefault(folder) ?? string.Empty;
    }
}
