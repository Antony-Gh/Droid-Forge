using System.Runtime.InteropServices;
using DroidForge.Core.Enums;
using DroidForge.Platform.Abstractions;

namespace DroidForge.Platform;

/// <summary>Shared logic for all platform implementations.</summary>
public abstract class PlatformServiceBase : IPlatformService
{
    /// <summary>Environment variable that overrides the data directory (portable installs, tests).</summary>
    public const string DataDirectoryOverrideVariable = "DROIDLAB_DATA_DIR";

    private readonly Lazy<string> _dataDirectory;

    protected PlatformServiceBase(IPlatformEnvironment environment)
    {
        Environment = environment ?? throw new ArgumentNullException(nameof(environment));
        _dataDirectory = new Lazy<string>(ResolveDataDirectory);
    }

    protected IPlatformEnvironment Environment { get; }

    public abstract OperatingSystemKind OperatingSystem { get; }

    public virtual string OperatingSystemDescription => RuntimeInformation.OSDescription;

    public string ApplicationDataDirectory => _dataDirectory.Value;

    public string LogDirectory => Path.Combine(ApplicationDataDirectory, "logs");

    public string DatabasePath => Path.Combine(ApplicationDataDirectory, "droidlab.db");

    public string SettingsPath => Path.Combine(ApplicationDataDirectory, "settings.json");

    public virtual string GetExecutableFileName(string baseName) => baseName;

    public IReadOnlyList<ToolSearchLocation> GetToolSearchLocations(ToolKind kind)
    {
        var locations = new List<ToolSearchLocation>();
        var toolFolder = kind == ToolKind.Adb ? "adb" : "fastboot";

        // 1. Tools bundled next to the application.
        var baseDir = Environment.ApplicationBaseDirectory;
        locations.Add(new(Path.Combine(baseDir, "tools", toolFolder), ToolSource.Bundled));
        locations.Add(new(Path.Combine(baseDir, "tools", "platform-tools"), ToolSource.Bundled));

        // 2. Android SDK environment variables.
        foreach (var variable in new[] { "ANDROID_HOME", "ANDROID_SDK_ROOT" })
        {
            var sdk = Environment.GetEnvironmentVariable(variable);
            if (IsUsableAbsolutePath(sdk))
            {
                locations.Add(new(Path.Combine(sdk!, "platform-tools"), ToolSource.AndroidSdkEnvironment));
            }
        }

        // 3. PATH entries. Relative entries are ignored to prevent current-directory hijacking.
        var path = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(path))
        {
            foreach (var entry in path.Split(Environment.PathListSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var cleaned = entry.Trim('"');
                if (IsUsableAbsolutePath(cleaned))
                {
                    locations.Add(new(cleaned, ToolSource.SystemPath));
                }
            }
        }

        // 4. Default Android Studio SDK location and other well-known locations.
        locations.AddRange(GetDefaultSdkPlatformToolsDirectories().Select(d => new ToolSearchLocation(d, ToolSource.DefaultSdkLocation)));
        locations.AddRange(GetWellKnownToolDirectories().Select(d => new ToolSearchLocation(d, ToolSource.WellKnownLocation)));

        return Deduplicate(locations);
    }

    public abstract IReadOnlyList<string> GetConnectionTroubleshootingHints();

    public abstract IReadOnlyList<string> GetKnownLimitations();

    /// <summary>The default per-user data directory for this platform.</summary>
    protected abstract string GetDefaultDataDirectory();

    protected abstract IEnumerable<string> GetDefaultSdkPlatformToolsDirectories();

    protected virtual IEnumerable<string> GetWellKnownToolDirectories() => [];

    protected virtual StringComparer PathComparer => StringComparer.Ordinal;

    protected string Home => Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);

    protected static IReadOnlyList<string> CommonHints { get; } =
    [
        "Enable Developer options on the device (Settings > About phone > tap Build number seven times).",
        "Enable USB debugging in Developer options.",
        "Use a data-capable USB cable and connect directly to the computer rather than through an unpowered hub.",
        "When the device shows \"Allow USB debugging?\", verify the RSA key fingerprint and tap Allow.",
        "If the device stays unauthorized, use \"Revoke USB debugging authorizations\" in Developer options and reconnect.",
        "If the device is offline, unplug and reconnect it, or restart the ADB server from the Connection Center.",
    ];

    private string ResolveDataDirectory()
    {
        var overrideDir = Environment.GetEnvironmentVariable(DataDirectoryOverrideVariable);
        return IsUsableAbsolutePath(overrideDir) ? overrideDir! : GetDefaultDataDirectory();
    }

    protected virtual bool IsUsableAbsolutePath(string? path) =>
        !string.IsNullOrWhiteSpace(path)
        && path.IndexOfAny(Path.GetInvalidPathChars()) < 0
        && Path.IsPathFullyQualified(path);

    private IReadOnlyList<ToolSearchLocation> Deduplicate(List<ToolSearchLocation> locations)
    {
        var seen = new HashSet<string>(PathComparer);
        var result = new List<ToolSearchLocation>(locations.Count);
        foreach (var location in locations)
        {
            string normalized;
            try
            {
                normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(location.Directory));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            if (seen.Add(normalized))
            {
                result.Add(location with { Directory = normalized });
            }
        }

        return result;
    }
}
