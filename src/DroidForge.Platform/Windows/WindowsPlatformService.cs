using DroidForge.Core.Enums;
using DroidForge.Platform.Abstractions;

namespace DroidForge.Platform.Windows;

/// <summary>Windows 10/11 platform implementation.</summary>
public sealed class WindowsPlatformService(IPlatformEnvironment environment) : PlatformServiceBase(environment)
{
    public override OperatingSystemKind OperatingSystem => OperatingSystemKind.Windows;

    public override string GetExecutableFileName(string baseName) => baseName + ".exe";

    protected override StringComparer PathComparer => StringComparer.OrdinalIgnoreCase;

    protected override string GetDefaultDataDirectory() =>
        CombineWindowsPath(Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "DroidForge");

    protected override string GetLegacyDefaultDataDirectory() =>
        CombineWindowsPath(Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "DroidLab");

    protected override IEnumerable<string> GetDefaultSdkPlatformToolsDirectories()
    {
        var localAppData = Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData);
        if (IsUsableAbsolutePath(localAppData))
        {
            yield return CombineWindowsPath(localAppData, "Android", "Sdk", "platform-tools");
        }
    }

    protected override IEnumerable<string> GetWellKnownToolDirectories()
    {
        var localAppData = Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData);
        if (IsUsableAbsolutePath(localAppData))
        {
            // winget (Google.PlatformTools / Genymobile.scrcpy) exposes command shims here.
            yield return CombineWindowsPath(localAppData, "Microsoft", "WinGet", "Links");
        }

        if (IsUsableAbsolutePath(Home))
        {
            yield return CombineWindowsPath(Home, "scoop", "shims");
        }

        var programData = Environment.GetFolderPath(System.Environment.SpecialFolder.CommonApplicationData);
        if (IsUsableAbsolutePath(programData))
        {
            yield return CombineWindowsPath(programData, "chocolatey", "bin");
        }

        var programFilesX86 = Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFilesX86);
        if (IsUsableAbsolutePath(programFilesX86))
        {
            // Legacy Visual Studio / Xamarin Android SDK location.
            yield return CombineWindowsPath(programFilesX86, "Android", "android-sdk", "platform-tools");
        }
    }

    private static string CombineWindowsPath(string root, params string[] segments)
    {
        var trimmed = root.TrimEnd('\\', '/');
        return trimmed + "\\" + string.Join('\\', segments);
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
