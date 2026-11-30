using DroidLab.Platform.Abstractions;
using DroidLab.Platform.Linux;
using DroidLab.Platform.MacOS;
using DroidLab.Platform.Windows;

namespace DroidLab.Platform;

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

        throw new PlatformNotSupportedException("DroidLab supports Windows, macOS and Linux only.");
    }
}
