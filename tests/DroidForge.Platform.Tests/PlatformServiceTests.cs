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
    public void WindowsPlatformService_UsesExeSuffixAndRejectsRelativePathEntries()
    {
        var env = new FakePlatformEnvironment
        {
            ApplicationBaseDirectory = @"C:\App\DroidLab",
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
        Assert.Equal(@"C:\Users\Test\AppData\Local\DroidLab", service.ApplicationDataDirectory);

        var locations = service.GetToolSearchLocations(ToolKind.Adb);
        Assert.DoesNotContain(locations, l => l.Directory.Contains("relative", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(locations, l => l.Directory.Contains("unsafe", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1, locations.Count(l => string.Equals(l.Directory, @"C:\Tools\PlatformTools", StringComparison.OrdinalIgnoreCase)));
        Assert.Contains(locations, l => l.Source == ToolSource.AndroidSdkEnvironment);
    }

    [Fact]
    public void LinuxAndMacOSPlatformServices_UseBareExecutableNamesAndRespectOverrides()
    {
        var linuxEnv = new FakePlatformEnvironment
        {
            ApplicationBaseDirectory = "/opt/droidlab",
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
        Assert.Contains("udev", string.Join(" ", linux.GetConnectionTroubleshootingHints()), StringComparison.OrdinalIgnoreCase);

        var macEnv = new FakePlatformEnvironment
        {
            ApplicationBaseDirectory = "/Applications/DroidForge.app/Contents/MacOS",
            PathListSeparator = ':',
            Variables =
            {
                [PlatformServiceBase.DataDirectoryOverrideVariable] = "/Volumes/Work/DroidLabData",
            },
            SpecialFolders =
            {
                [Environment.SpecialFolder.UserProfile] = "/Users/alex",
            },
        };

        var mac = new MacOSPlatformService(macEnv);
        Assert.Equal("fastboot", mac.GetExecutableFileName("fastboot"));
        Assert.Equal("/Volumes/Work/DroidLabData", mac.ApplicationDataDirectory);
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
