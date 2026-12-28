using System.Runtime.InteropServices;
using DroidForge.Core.Enums;
using DroidForge.Platform.Abstractions;

namespace DroidForge.Platform;

/// <summary>Shared logic for all platform implementations, including legacy DroidLab data discovery.</summary>
public abstract class PlatformServiceBase : IPlatformService
{
    /// <summary>Primary environment variable overriding the per-user data directory.</summary>
    public const string DataDirectoryOverrideVariable = "DROIDFORGE_DATA_DIR";

    /// <summary>Legacy pre-rebranding environment variable honored as a fallback for existing installations.</summary>
    public const string LegacyDataDirectoryOverrideVariable = "DROIDLAB_DATA_DIR";

    public const string PrimaryDatabaseFileName = "droidforge.db";

    /// <summary>Legacy pre-rebranding database filename checked to avoid duplicate database creation.</summary>
    public const string LegacyDatabaseFileName = "droidlab.db";

    private readonly Lazy<(string Directory, bool FromLegacyEnv, bool HasExplicitOverride)> _dataDirectoryInfo;

    protected PlatformServiceBase(IPlatformEnvironment environment)
    {
        Environment = environment ?? throw new ArgumentNullException(nameof(environment));
        _dataDirectoryInfo = new Lazy<(string, bool, bool)>(ResolveDataDirectory);
    }

    protected IPlatformEnvironment Environment { get; }

    public abstract OperatingSystemKind OperatingSystem { get; }

    public virtual string OperatingSystemDescription => RuntimeInformation.OSDescription;

    public string ApplicationDataDirectory => _dataDirectoryInfo.Value.Directory;

    public string? LegacyApplicationDataDirectory =>
        _dataDirectoryInfo.Value.HasExplicitOverride ? null : GetLegacyDefaultDataDirectory();

    public bool UsingLegacyEnvironmentOverride => _dataDirectoryInfo.Value.FromLegacyEnv;

    public string LogDirectory => CombinePlatformPath(ApplicationDataDirectory, "logs");

    public string DatabasePath
    {
        get
        {
            var primary = CombinePlatformPath(ApplicationDataDirectory, PrimaryDatabaseFileName);
            if (File.Exists(primary))
            {
                return primary;
            }

            // If an explicit/existing directory already holds droidlab.db and no droidforge.db, reuse it to avoid duplicates.
            var legacyInSameDir = CombinePlatformPath(ApplicationDataDirectory, LegacyDatabaseFileName);
            return File.Exists(legacyInSameDir) ? legacyInSameDir : primary;
        }
    }

    public string SettingsPath => CombinePlatformPath(ApplicationDataDirectory, "settings.json");

    public virtual string GetExecutableFileName(string baseName) => baseName;

    public IReadOnlyList<ToolSearchLocation> GetToolSearchLocations(ToolKind kind)
    {
        var locations = new List<ToolSearchLocation>();
        var isPlatformTools = kind is ToolKind.Adb or ToolKind.Fastboot;

        if (kind == ToolKind.Ffmpeg)
        {
            var ffmpegOverride = Environment.GetEnvironmentVariable("DROIDFORGE_FFMPEG_PATH");
            if (IsUsableAbsolutePath(ffmpegOverride))
            {
                var trimmed = ffmpegOverride!.Trim().Trim('"');
                var sepIdx = trimmed.LastIndexOfAny(['/', '\\']);
                var fileName = sepIdx >= 0 ? trimmed[(sepIdx + 1)..] : trimmed;
                var expectedExe = GetExecutableFileName("ffmpeg");
                var dir = PathComparer.Equals(fileName, expectedExe) && sepIdx > 0
                    ? trimmed[..sepIdx]
                    : trimmed;
                if (IsUsableAbsolutePath(dir))
                {
                    locations.Add(new(dir, ToolSource.UserConfigured));
                }
            }

            locations.Add(new(CombinePlatformPath(Environment.ApplicationBaseDirectory, "tools", "ffmpeg"), ToolSource.Bundled));
            locations.Add(new(CombinePlatformPath(ApplicationDataDirectory, "tools", "ffmpeg"), ToolSource.DefaultSdkLocation));
        }

        if (kind == ToolKind.Heimdall)
        {
            locations.Add(new(CombinePlatformPath(Environment.ApplicationBaseDirectory, "tools", "heimdall"), ToolSource.Bundled));
            locations.Add(new(CombinePlatformPath(ApplicationDataDirectory, "tools", "heimdall"), ToolSource.DefaultSdkLocation));
        }

        if (isPlatformTools)
        {
            var toolFolder = kind == ToolKind.Adb ? "adb" : "fastboot";

            // 1. Tools bundled next to the application.
            var baseDir = Environment.ApplicationBaseDirectory;
            locations.Add(new(CombinePlatformPath(baseDir, "tools", toolFolder), ToolSource.Bundled));
            locations.Add(new(CombinePlatformPath(baseDir, "tools", "platform-tools"), ToolSource.Bundled));

            // 1b. Guided per-user downloaded platform-tools directory.
            locations.Add(new(CombinePlatformPath(ApplicationDataDirectory, "tools", "platform-tools"), ToolSource.DefaultSdkLocation));

            // 2. Android SDK environment variables.
            foreach (var variable in new[] { "ANDROID_HOME", "ANDROID_SDK_ROOT" })
            {
                var sdk = Environment.GetEnvironmentVariable(variable);
                if (IsUsableAbsolutePath(sdk))
                {
                    locations.Add(new(CombinePlatformPath(sdk!, "platform-tools"), ToolSource.AndroidSdkEnvironment));
                }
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

        // 4. Default Android Studio SDK location (for ADB/Fastboot) and well-known OS package-manager directories.
        if (isPlatformTools)
        {
            locations.AddRange(GetDefaultSdkPlatformToolsDirectories().Select(d => new ToolSearchLocation(d, ToolSource.DefaultSdkLocation)));
        }

        locations.AddRange(GetWellKnownToolDirectories().Select(d => new ToolSearchLocation(d, ToolSource.WellKnownLocation)));

        return Deduplicate(locations);
    }

    public abstract IReadOnlyList<string> GetConnectionTroubleshootingHints();

    public abstract IReadOnlyList<string> GetKnownLimitations();

    /// <summary>The default per-user DroidForge data directory for this platform.</summary>
    protected abstract string GetDefaultDataDirectory();

    /// <summary>The legacy pre-rebranding per-user DroidLab data directory for safe migration.</summary>
    protected abstract string GetLegacyDefaultDataDirectory();

    protected abstract IEnumerable<string> GetDefaultSdkPlatformToolsDirectories();

    protected virtual IEnumerable<string> GetWellKnownToolDirectories() => [];

    protected virtual StringComparer PathComparer => StringComparer.Ordinal;

    protected virtual char DirectorySeparatorChar => '/';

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

    private (string Directory, bool FromLegacyEnv, bool HasExplicitOverride) ResolveDataDirectory()
    {
        var primaryOverride = Environment.GetEnvironmentVariable(DataDirectoryOverrideVariable);
        if (IsUsableAbsolutePath(primaryOverride))
        {
            return (primaryOverride!, false, true);
        }

        var legacyOverride = Environment.GetEnvironmentVariable(LegacyDataDirectoryOverrideVariable);
        if (IsUsableAbsolutePath(legacyOverride))
        {
            return (legacyOverride!, true, true);
        }

        return (GetDefaultDataDirectory(), false, false);
    }

    protected virtual bool IsUsableAbsolutePath(string? path) =>
        !string.IsNullOrWhiteSpace(path)
        && path.IndexOfAny(Path.GetInvalidPathChars()) < 0
        && Path.IsPathFullyQualified(path);

    protected string CombinePlatformPath(string root, params string[] segments)
    {
        if (string.IsNullOrEmpty(root))
        {
            return string.Join(DirectorySeparatorChar, segments.Where(s => !string.IsNullOrEmpty(s)));
        }

        var trimmedRoot = root == "/"
            ? "/"
            : root.TrimEnd('\\', '/');

        var cleanedSegments = segments
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim('\\', '/'))
            .Where(s => s.Length > 0);

        var joined = string.Join(DirectorySeparatorChar, cleanedSegments);
        if (joined.Length == 0)
        {
            return root;
        }

        return trimmedRoot == "/"
            ? "/" + joined
            : trimmedRoot + DirectorySeparatorChar + joined;
    }

    protected virtual string? NormalizeLocationPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0', StringComparison.Ordinal))
        {
            return null;
        }

        if (path.StartsWith('/'))
        {
            return NormalizePosixPath(path);
        }

        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static string NormalizePosixPath(string path)
    {
        var stack = new List<string>();
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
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

        return stack.Count == 0 ? "/" : "/" + string.Join('/', stack);
    }

    private IReadOnlyList<ToolSearchLocation> Deduplicate(List<ToolSearchLocation> locations)
    {
        var seen = new HashSet<string>(PathComparer);
        var result = new List<ToolSearchLocation>(locations.Count);
        foreach (var location in locations)
        {
            var normalized = NormalizeLocationPath(location.Directory);
            if (normalized is null)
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
