using System.Text.RegularExpressions;
using DroidForge.Core.Models;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Infrastructure.Adb;

/// <summary>
/// Pure, deterministic parsers for Android Package Manager (<c>pm</c>) and <c>dumpsys package</c> output.
/// </summary>
public static partial class AdbPackageParsers
{
    /// <summary>
    /// Parses output from <c>pm list packages -f -i</c> or <c>pm list packages -f</c> and merges
    /// system/disabled membership sets from <c>pm list packages -s</c> and <c>pm list packages -d</c>.
    /// </summary>
    public static IReadOnlyList<AndroidPackageSummary> ParsePackageList(
        string? listWithPathAndInstallerOutput,
        IReadOnlySet<string> systemPackages,
        IReadOnlySet<string> disabledPackages)
    {
        if (string.IsNullOrWhiteSpace(listWithPathAndInstallerOutput))
        {
            return [];
        }

        var results = new Dictionary<string, AndroidPackageSummary>(StringComparer.Ordinal);
        foreach (var rawLine in listWithPathAndInstallerOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (!line.StartsWith("package:", StringComparison.Ordinal))
            {
                continue;
            }

            var body = line["package:".Length..].Trim();
            string? installer = null;

            // Optional trailing "  installer=com.android.vending" (or "installer=null")
            var installerIdx = body.LastIndexOf("installer=", StringComparison.Ordinal);
            if (installerIdx > 0 && char.IsWhiteSpace(body[installerIdx - 1]))
            {
                var rawInstaller = body[(installerIdx + "installer=".Length)..].Trim();
                if (!string.IsNullOrWhiteSpace(rawInstaller) && !string.Equals(rawInstaller, "null", StringComparison.OrdinalIgnoreCase))
                {
                    installer = rawInstaller;
                }

                body = body[..installerIdx].TrimEnd();
            }

            // Paths on Android 11+ contain base64 '==' segments (e.g. /data/app/~~abc==/com.foo-xyz==/base.apk=com.foo),
            // so we MUST split on the LAST '='!
            string? apkPath = null;
            string packageToken;
            var lastEq = body.LastIndexOf('=');
            if (lastEq > 0 && lastEq < body.Length - 1)
            {
                apkPath = body[..lastEq].Trim();
                packageToken = body[(lastEq + 1)..].Trim();
            }
            else
            {
                packageToken = body;
            }

            if (!AndroidPackageName.TryCreate(packageToken, out var pkgName, out _))
            {
                continue;
            }

            var isSystem = systemPackages.Contains(pkgName.Value.Value)
                || (apkPath is not null && IsSystemPartitionPath(apkPath));
            var isDisabled = disabledPackages.Contains(pkgName.Value.Value);

            results[pkgName.Value.Value] = new AndroidPackageSummary
            {
                PackageName = pkgName.Value,
                BaseApkPath = string.IsNullOrWhiteSpace(apkPath) ? null : apkPath,
                InstallerPackage = installer,
                IsSystemApp = isSystem,
                IsDisabled = isDisabled,
            };
        }

        return results.Values
            .OrderBy(p => p.IsSystemApp)
            .ThenBy(p => p.PackageName.Value, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>Parses simple <c>pm list packages [-s|-d|-3]</c> output into a package name set.</summary>
    public static HashSet<string> ParseSimplePackageSet(string? output)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(output))
        {
            return set;
        }

        foreach (var rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (!line.StartsWith("package:", StringComparison.Ordinal))
            {
                continue;
            }

            var token = line["package:".Length..].Trim();
            var spaceIdx = token.IndexOf(' ');
            if (spaceIdx > 0)
            {
                token = token[..spaceIdx];
            }

            if (!string.IsNullOrWhiteSpace(token))
            {
                set.Add(token);
            }
        }

        return set;
    }

    /// <summary>Parses <c>pm path &lt;package&gt;</c> output into all base and split APK paths.</summary>
    public static IReadOnlyList<string> ParsePackagePaths(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return [];
        }

        var paths = new List<string>();
        foreach (var rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("package:", StringComparison.Ordinal))
            {
                var path = line["package:".Length..].Trim();
                if (path.StartsWith('/'))
                {
                    paths.Add(path);
                }
            }
        }

        return paths;
    }

    /// <summary>Parses detailed metadata from <c>dumpsys package &lt;package&gt;</c> combined with <c>pm path</c>.</summary>
    public static AndroidPackageDetails ParsePackageDetails(
        AndroidPackageName packageName,
        string? dumpsysOutput,
        IReadOnlyList<string> apkPaths,
        bool? knownIsSystem = null,
        bool? knownIsDisabled = null)
    {
        string? versionName = null;
        long? versionCode = null;
        int? minSdk = null;
        int? targetSdk = null;
        string? installer = null;
        string? firstInstall = null;
        string? lastUpdate = null;
        string? dataDir = null;
        string? codePath = null;
        string? nativeLibPath = null;
        string? primaryCpuAbi = null;
        string? signingVersion = null;
        int? userId = null;
        var isSystem = knownIsSystem ?? false;
        var isDisabled = knownIsDisabled ?? false;
        var isStopped = false;
        var isSuspended = false;
        var isDebuggable = false;

        var requestedPerms = new List<string>();
        var grantedPerms = new List<string>();
        var section = ParseSection.None;

        if (!string.IsNullOrWhiteSpace(dumpsysOutput))
        {
            foreach (var rawLine in dumpsysOutput.Split(['\r', '\n']))
            {
                var trimmed = rawLine.Trim();
                if (trimmed.Length == 0)
                {
                    continue;
                }

                // Track permission sub-sections cleanly
                if (trimmed.Equals("requested permissions:", StringComparison.OrdinalIgnoreCase))
                {
                    section = ParseSection.RequestedPermissions;
                    continue;
                }

                if (trimmed.Equals("install permissions:", StringComparison.OrdinalIgnoreCase)
                    || trimmed.Equals("runtime permissions:", StringComparison.OrdinalIgnoreCase))
                {
                    section = ParseSection.GrantedPermissions;
                    continue;
                }

                if (trimmed.EndsWith(':') && !trimmed.Contains('='))
                {
                    section = ParseSection.None;
                    continue;
                }

                if (section == ParseSection.RequestedPermissions)
                {
                    if (trimmed.Contains('.') && !trimmed.Contains(' '))
                    {
                        requestedPerms.Add(trimmed);
                    }
                    else if (trimmed.Contains(':'))
                    {
                        section = ParseSection.None;
                    }

                    continue;
                }

                if (section == ParseSection.GrantedPermissions)
                {
                    var colonIdx = trimmed.IndexOf(':');
                    if (colonIdx > 0 && trimmed.Contains("granted=true", StringComparison.OrdinalIgnoreCase))
                    {
                        var permName = trimmed[..colonIdx].Trim();
                        if (permName.Contains('.'))
                        {
                            grantedPerms.Add(permName);
                        }
                    }

                    continue;
                }

                if (versionCode is null && trimmed.StartsWith("versionCode=", StringComparison.Ordinal))
                {
                    var vcMatch = VersionCodeRegex().Match(trimmed);
                    if (vcMatch.Success && long.TryParse(vcMatch.Groups[1].Value, out var vc))
                    {
                        versionCode = vc;
                    }

                    var minMatch = MinSdkRegex().Match(trimmed);
                    if (minMatch.Success && int.TryParse(minMatch.Groups[1].Value, out var min))
                    {
                        minSdk = min;
                    }

                    var targetMatch = TargetSdkRegex().Match(trimmed);
                    if (targetMatch.Success && int.TryParse(targetMatch.Groups[1].Value, out var tgt))
                    {
                        targetSdk = tgt;
                    }
                }
                else if (versionName is null && trimmed.StartsWith("versionName=", StringComparison.Ordinal))
                {
                    versionName = trimmed["versionName=".Length..].Trim();
                }
                else if (installer is null && trimmed.StartsWith("installerPackageName=", StringComparison.Ordinal))
                {
                    var val = trimmed["installerPackageName=".Length..].Trim();
                    if (!string.Equals(val, "null", StringComparison.OrdinalIgnoreCase))
                    {
                        installer = val;
                    }
                }
                else if (firstInstall is null && trimmed.StartsWith("firstInstallTime=", StringComparison.Ordinal))
                {
                    firstInstall = trimmed["firstInstallTime=".Length..].Trim();
                }
                else if (lastUpdate is null && trimmed.StartsWith("lastUpdateTime=", StringComparison.Ordinal))
                {
                    lastUpdate = trimmed["lastUpdateTime=".Length..].Trim();
                }
                else if (dataDir is null && trimmed.StartsWith("dataDir=", StringComparison.Ordinal))
                {
                    dataDir = trimmed["dataDir=".Length..].Trim();
                }
                else if (codePath is null && trimmed.StartsWith("codePath=", StringComparison.Ordinal))
                {
                    codePath = trimmed["codePath=".Length..].Trim();
                }
                else if (nativeLibPath is null && (trimmed.StartsWith("legacyNativeLibraryDir=", StringComparison.Ordinal) || trimmed.StartsWith("nativeLibraryPath=", StringComparison.Ordinal)))
                {
                    var eq = trimmed.IndexOf('=');
                    if (eq > 0)
                    {
                        nativeLibPath = trimmed[(eq + 1)..].Trim();
                    }
                }
                else if (primaryCpuAbi is null && trimmed.StartsWith("primaryCpuAbi=", StringComparison.Ordinal))
                {
                    var abi = trimmed["primaryCpuAbi=".Length..].Trim();
                    if (!string.Equals(abi, "null", StringComparison.OrdinalIgnoreCase))
                    {
                        primaryCpuAbi = abi;
                    }
                }
                else if (signingVersion is null && trimmed.StartsWith("apkSigningVersion=", StringComparison.Ordinal))
                {
                    signingVersion = trimmed["apkSigningVersion=".Length..].Trim();
                }
                else if (userId is null && trimmed.StartsWith("userId=", StringComparison.Ordinal))
                {
                    var uidToken = trimmed["userId=".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                    if (int.TryParse(uidToken, out var uid))
                    {
                        userId = uid;
                    }
                }
                else if (trimmed.StartsWith("pkgFlags=", StringComparison.Ordinal) || trimmed.StartsWith("flags=", StringComparison.Ordinal))
                {
                    if (trimmed.Contains(" SYSTEM", StringComparison.Ordinal) || trimmed.Contains("[ SYSTEM", StringComparison.Ordinal))
                    {
                        isSystem = true;
                    }

                    if (trimmed.Contains(" DEBUGGABLE", StringComparison.Ordinal) || trimmed.Contains("[ DEBUGGABLE", StringComparison.Ordinal))
                    {
                        isDebuggable = true;
                    }
                }
                else if (trimmed.StartsWith("User ", StringComparison.Ordinal))
                {
                    if (trimmed.Contains("stopped=true", StringComparison.OrdinalIgnoreCase))
                    {
                        isStopped = true;
                    }

                    if (trimmed.Contains("suspended=true", StringComparison.OrdinalIgnoreCase))
                    {
                        isSuspended = true;
                    }

                    if (trimmed.Contains("enabled=2", StringComparison.Ordinal)
                        || trimmed.Contains("enabled=3", StringComparison.Ordinal)
                        || trimmed.Contains("enabled=4", StringComparison.Ordinal))
                    {
                        isDisabled = true;
                    }
                }
                else if (trimmed.Contains("enabled=2", StringComparison.Ordinal)
                         || trimmed.Contains("enabled=3", StringComparison.Ordinal)
                         || trimmed.Contains("enabled=4", StringComparison.Ordinal))
                {
                    isDisabled = true;
                }
            }
        }

        var baseApk = apkPaths.FirstOrDefault(p => p.EndsWith("/base.apk", StringComparison.OrdinalIgnoreCase))
            ?? apkPaths.FirstOrDefault();

        if (!isSystem && baseApk is not null && IsSystemPartitionPath(baseApk))
        {
            isSystem = true;
        }

        return new AndroidPackageDetails
        {
            PackageName = packageName,
            VersionName = versionName,
            VersionCode = versionCode,
            MinSdk = minSdk,
            TargetSdk = targetSdk,
            InstallerPackage = installer,
            BaseApkPath = baseApk,
            ApkPaths = apkPaths,
            CodePath = codePath,
            NativeLibraryPath = nativeLibPath,
            PrimaryCpuAbi = primaryCpuAbi,
            ApkSigningVersion = signingVersion,
            IsSystemApp = isSystem,
            IsDisabled = isDisabled,
            IsStopped = isStopped,
            IsSuspended = isSuspended,
            IsDebuggable = isDebuggable,
            FirstInstallTime = firstInstall,
            LastUpdateTime = lastUpdate,
            DataDir = dataDir,
            UserId = userId,
            RequestedPermissions = requestedPerms.Distinct(StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal).ToArray(),
            GrantedPermissions = grantedPerms.Distinct(StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal).ToArray(),
        };
    }

    private static bool IsSystemPartitionPath(string path) =>
        path.StartsWith("/system/", StringComparison.Ordinal)
        || path.StartsWith("/system_ext/", StringComparison.Ordinal)
        || path.StartsWith("/product/", StringComparison.Ordinal)
        || path.StartsWith("/vendor/", StringComparison.Ordinal)
        || path.StartsWith("/apex/", StringComparison.Ordinal);

    private enum ParseSection
    {
        None = 0,
        RequestedPermissions,
        GrantedPermissions,
    }

    [GeneratedRegex(@"versionCode=(\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex VersionCodeRegex();

    [GeneratedRegex(@"minSdk=(\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex MinSdkRegex();

    [GeneratedRegex(@"targetSdk=(\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex TargetSdkRegex();
}
