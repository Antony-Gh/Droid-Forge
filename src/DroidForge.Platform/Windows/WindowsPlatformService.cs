using DroidForge.Core.Enums;
using DroidForge.Platform.Abstractions;

namespace DroidForge.Platform.Windows;

/// <summary>Windows 10/11 platform implementation.</summary>
public sealed class WindowsPlatformService(IPlatformEnvironment environment) : PlatformServiceBase(environment)
{
    private static readonly char[] InvalidWindowsPathChars = ['\0', '<', '>', '"', '|', '?', '*'];

    public override OperatingSystemKind OperatingSystem => OperatingSystemKind.Windows;

    public override string GetExecutableFileName(string baseName) => baseName + ".exe";

    protected override StringComparer PathComparer => StringComparer.OrdinalIgnoreCase;

    protected override char DirectorySeparatorChar => '\\';

    protected override string GetDefaultDataDirectory() =>
        CombinePlatformPath(Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "DroidForge");

    protected override string GetLegacyDefaultDataDirectory() =>
        CombinePlatformPath(Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "DroidLab");

    protected override IEnumerable<string> GetDefaultSdkPlatformToolsDirectories()
    {
        var localAppData = Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData);
        if (IsUsableAbsolutePath(localAppData))
        {
            yield return CombinePlatformPath(localAppData, "Android", "Sdk", "platform-tools");
        }
    }

    protected override IEnumerable<string> GetWellKnownToolDirectories()
    {
        var localAppData = Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData);
        if (IsUsableAbsolutePath(localAppData))
        {
            // winget (Google.PlatformTools / Genymobile.scrcpy) exposes command shims here.
            yield return CombinePlatformPath(localAppData, "Microsoft", "WinGet", "Links");
        }

        if (IsUsableAbsolutePath(Home))
        {
            yield return CombinePlatformPath(Home, "scoop", "shims");
        }

        var programData = Environment.GetFolderPath(System.Environment.SpecialFolder.CommonApplicationData);
        if (IsUsableAbsolutePath(programData))
        {
            yield return CombinePlatformPath(programData, "chocolatey", "bin");
        }

        var programFilesX86 = Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFilesX86);
        if (IsUsableAbsolutePath(programFilesX86))
        {
            // Legacy Visual Studio / Xamarin Android SDK location.
            yield return CombinePlatformPath(programFilesX86, "Android", "android-sdk", "platform-tools");
        }

        var programFiles = Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFiles);
        if (IsUsableAbsolutePath(programFiles))
        {
            yield return CombinePlatformPath(programFiles, "ffmpeg", "bin");
        }

        var systemDrive = Environment.GetEnvironmentVariable("SystemDrive");
        if (!string.IsNullOrWhiteSpace(systemDrive))
        {
            var ffmpegRoot = CombinePlatformPath(systemDrive.Trim().TrimEnd('\\', '/') + "\\", "ffmpeg", "bin");
            if (IsUsableAbsolutePath(ffmpegRoot))
            {
                yield return ffmpegRoot;
            }
        }
    }

    protected override bool IsUsableAbsolutePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)
            || path.IndexOfAny(InvalidWindowsPathChars) >= 0
            || path.Any(static ch => ch < 32))
        {
            return false;
        }

        // Drive-qualified path: e.g. C:\Tools or C:/Tools
        if (path.Length >= 3
            && char.IsAsciiLetter(path[0])
            && path[1] == ':'
            && (path[2] == '\\' || path[2] == '/'))
        {
            return path.IndexOf(':', 2) < 0;
        }

        // UNC path: e.g. \\server\share
        return path.Length >= 5
            && path.StartsWith(@"\\", StringComparison.Ordinal)
            && !char.IsWhiteSpace(path[2])
            && path.IndexOf(':', 2) < 0;
    }

    protected override string? NormalizeLocationPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)
            || path.IndexOfAny(InvalidWindowsPathChars) >= 0
            || path.Any(static ch => ch < 32))
        {
            return null;
        }

        var slashNormalized = path.Replace('/', '\\');

        if (slashNormalized.Length >= 3
            && char.IsAsciiLetter(slashNormalized[0])
            && slashNormalized[1] == ':'
            && slashNormalized[2] == '\\')
        {
            var root = slashNormalized[..3];
            var rest = NormalizeBackslashSegments(slashNormalized[3..]);
            return rest.Length == 0 ? root : root + rest;
        }

        if (slashNormalized.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var rest = NormalizeBackslashSegments(slashNormalized[2..]);
            return rest.Length == 0 ? null : @"\\" + rest;
        }

        return base.NormalizeLocationPath(path);
    }

    private static string NormalizeBackslashSegments(string remainder)
    {
        var stack = new List<string>();
        foreach (var part in remainder.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".")
            {
                continue;
            }

            if (part == "..")
            {
                if (stack.Count > 0)
                {
                    stack.RemoveAt(stack.Count - 1);
                }

                continue;
            }

            stack.Add(part);
        }

        return string.Join('\\', stack);
    }

    public override IReadOnlyList<string> GetConnectionTroubleshootingHints() =>
    [
        .. CommonHints,
        "Windows needs a USB driver for ADB: install the device manufacturer's OEM USB driver, or the Google USB Driver for Pixel devices.",
        "In Device Manager the phone should appear as \"Android Composite ADB Interface\" (or similar). A yellow warning icon means the driver is missing.",
        "Fastboot mode may require a separate bootloader interface driver from the manufacturer.",
    ];

    public override IReadOnlyList<string> GetKnownLimitations() =>
    [
        "ADB on Windows does not report the USB port path in 'adb devices -l', so USB connections are inferred from the serial format.",
        "USB hot-plug detection uses a Win32 WM_DEVICECHANGE device-interface listener paired with fallback polling; driver-blocked Fastboot devices still require an OEM/WinUSB bootloader driver.",
    ];
}
