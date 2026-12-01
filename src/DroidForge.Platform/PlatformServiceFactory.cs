using DroidForge.Platform.Abstractions;
using DroidForge.Platform.Linux;
using DroidForge.Platform.MacOS;
using DroidForge.Platform.Windows;

namespace DroidForge.Platform;

/// <summary>Creates the <see cref="IPlatformService"/> for the running operating system.</summary>
public static class PlatformServiceFactory
{
    public static IPlatformService CreateForCurrentPlatform(IPlatformEnvironment? environment = null)
    {
        environment ??= new SystemPlatformEnvironment();

        if (OperatingSystem.IsWindows())
        {
            return new WindowsPlatformService(environment);
        }

        if (OperatingSystem.IsMacOS())
        {
            return new MacOSPlatformService(environment);
        }

        if (OperatingSystem.IsLinux())
        {
            return new LinuxPlatformService(environment);
        }

        throw new PlatformNotSupportedException("DroidForge supports Windows, macOS and Linux only.");
    }
}
