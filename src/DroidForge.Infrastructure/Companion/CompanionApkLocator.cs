using DroidForge.Core.Interfaces;
using DroidForge.Platform.Abstractions;

namespace DroidForge.Infrastructure.Companion;

/// <summary>
/// Cross-platform filesystem locator for local first-party <c>DroidForgeCompanion</c> APKs.
/// Searches explicit override env var, packaged directories adjacent to the executable,
/// per-user <c>tools/companion</c>, and workspace Gradle/release artifact folders, prioritizing Release APKs.
/// </summary>
public sealed class CompanionApkLocator : ICompanionApkLocator
{
    public const string EnvOverrideVariable = "DROIDFORGE_COMPANION_APK";
    private const int MaxAncestorDepth = 6;

    private readonly IPlatformService _platformService;
    private readonly string _applicationBaseDirectory;
    private readonly string _currentDirectory;
    private readonly Func<string, string?> _getEnvVar;

    public CompanionApkLocator(
        IPlatformService platformService,
        string? applicationBaseDirectory = null,
        string? currentDirectory = null,
        Func<string, string?>? getEnvVar = null)
    {
        _platformService = platformService ?? throw new ArgumentNullException(nameof(platformService));
        _applicationBaseDirectory = string.IsNullOrWhiteSpace(applicationBaseDirectory)
            ? AppContext.BaseDirectory
            : applicationBaseDirectory;
        _currentDirectory = string.IsNullOrWhiteSpace(currentDirectory)
            ? Directory.GetCurrentDirectory()
            : currentDirectory;
        _getEnvVar = getEnvVar ?? Environment.GetEnvironmentVariable;
    }

    public IReadOnlyList<CompanionApkCandidate> DiscoverLocalApks()
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seen = new HashSet<string>(comparer);
        var candidates = new List<CompanionApkCandidate>();

        void TryAddFile(string path, bool isReleaseBuild, string source)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Contains('\0', StringComparison.Ordinal))
            {
                return;
            }

            try
            {
                var full = Path.GetFullPath(path);
                if (!full.EndsWith(".apk", StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
                {
                    return;
                }

                if (seen.Add(full))
                {
                    candidates.Add(new CompanionApkCandidate(full, isReleaseBuild, source));
                }
            }
            catch
            {
            }
        }

        void ScanDirectory(string dir, string sourceLabel, bool onlyMatchingCompanionNames)
        {
            try
            {
                if (!Directory.Exists(dir))
                {
                    return;
                }

                var apks = Directory.EnumerateFiles(dir, "*.apk", SearchOption.TopDirectoryOnly)
                    .OrderByDescending(p => Path.GetFileName(p).Contains("release", StringComparison.OrdinalIgnoreCase))
                    .ThenBy(Path.GetFileName, comparer);

                foreach (var apk in apks)
                {
                    var name = Path.GetFileName(apk);
                    if (onlyMatchingCompanionNames
                        && !name.Contains("droidforge", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(name, "app-release.apk", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(name, "app-debug.apk", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var isRelease = name.Contains("release", StringComparison.OrdinalIgnoreCase)
                        || !name.Contains("debug", StringComparison.OrdinalIgnoreCase);
                    TryAddFile(apk, isRelease, sourceLabel);
                }
            }
            catch
            {
            }
        }

        // 1. Explicit env override
        var envPath = _getEnvVar(EnvOverrideVariable)?.Trim().Trim('"');
        if (!string.IsNullOrWhiteSpace(envPath) && Path.IsPathFullyQualified(envPath))
        {
            var isRel = !Path.GetFileName(envPath).Contains("debug", StringComparison.OrdinalIgnoreCase);
            TryAddFile(envPath, isRel, "Environment Override");
        }

        // 2. Application base directory & adjacent companion folders
        if (!string.IsNullOrWhiteSpace(_applicationBaseDirectory))
        {
            ScanDirectory(_applicationBaseDirectory, "Application Directory", onlyMatchingCompanionNames: true);
            ScanDirectory(Path.Combine(_applicationBaseDirectory, "companion"), "Packaged Companion Folder", onlyMatchingCompanionNames: false);
            ScanDirectory(Path.Combine(_applicationBaseDirectory, "tools"), "Packaged Tools Folder", onlyMatchingCompanionNames: true);
            ScanDirectory(Path.Combine(_applicationBaseDirectory, "tools", "companion"), "Packaged Tools Companion Folder", onlyMatchingCompanionNames: false);
            try
            {
                var macResourcesDir = Path.GetFullPath(Path.Combine(_applicationBaseDirectory, "..", "Resources"));
                ScanDirectory(Path.Combine(macResourcesDir, "companion"), "macOS Bundle Resources Companion Folder", onlyMatchingCompanionNames: false);
                ScanDirectory(Path.Combine(macResourcesDir, "tools", "companion"), "macOS Bundle Resources Tools Companion Folder", onlyMatchingCompanionNames: false);
            }
            catch
            {
            }
        }

        // 3. Per-user DroidForge companion directory
        var userCompanionDir = Path.Combine(_platformService.ApplicationDataDirectory, "tools", "companion");
        ScanDirectory(userCompanionDir, "User Data Tools Folder", onlyMatchingCompanionNames: false);

        // 4. Repository / Gradle build & release artifact paths (ancestors of base & working directories)
        var roots = new List<string>();
        if (!string.IsNullOrWhiteSpace(_currentDirectory))
        {
            roots.Add(_currentDirectory);
        }

        if (!string.IsNullOrWhiteSpace(_applicationBaseDirectory))
        {
            roots.Add(_applicationBaseDirectory);
        }

        foreach (var startRoot in roots)
        {
            var dir = TryGetFullDirectoryInfo(startRoot);
            for (var depth = 0; dir is not null && depth <= MaxAncestorDepth; depth++, dir = dir.Parent)
            {
                ScanDirectory(
                    Path.Combine(dir.FullName, "artifacts", "release", "android"),
                    "Workspace Release Artifacts",
                    onlyMatchingCompanionNames: true);

                TryAddFile(
                    Path.Combine(dir.FullName, "android", "DroidForgeCompanion", "app", "build", "outputs", "apk", "release", "app-release.apk"),
                    isReleaseBuild: true,
                    "Gradle R8 Release Build");

                TryAddFile(
                    Path.Combine(dir.FullName, "android", "DroidForgeCompanion", "app", "build", "outputs", "apk", "debug", "app-debug.apk"),
                    isReleaseBuild: false,
                    "Gradle Debug Build");
            }
        }

        return candidates;
    }

    private static DirectoryInfo? TryGetFullDirectoryInfo(string path)
    {
        try
        {
            return new DirectoryInfo(Path.GetFullPath(path));
        }
        catch
        {
            return null;
        }
    }
}
