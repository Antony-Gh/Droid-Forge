using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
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
    /// system/disabled membership sets from <c>pm list packages -s</c>, <c>pm list packages -d</c>,
    /// and optional launchable home-screen packages from <c>cmd package query-activities</c>.
    /// Packages present in both <paramref name="disabledPackages"/> and <paramref name="launchablePackages"/>
    /// are classified as <c>IsSleeping</c> (<c>DISABLED_UNTIL_USED</c>, e.g. Samsung Deep Sleeping) rather than disabled.
    /// </summary>
    public static IReadOnlyList<AndroidPackageSummary> ParsePackageList(
        string? listWithPathAndInstallerOutput,
        IReadOnlySet<string> systemPackages,
        IReadOnlySet<string> disabledPackages,
        IReadOnlySet<string>? launchablePackages = null,
        IReadOnlySet<string>? archivedPackages = null)
    {
        if (string.IsNullOrWhiteSpace(listWithPathAndInstallerOutput) && (archivedPackages is null || archivedPackages.Count == 0))
        {
            return [];
        }

        var results = new Dictionary<string, AndroidPackageSummary>(StringComparer.Ordinal);
        foreach (var rawLine in (listWithPathAndInstallerOutput ?? string.Empty).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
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
            var inDisabledList = disabledPackages.Contains(pkgName.Value.Value);
            var isSleeping = inDisabledList && launchablePackages is not null && launchablePackages.Contains(pkgName.Value.Value);
            var isDisabled = inDisabledList && !isSleeping;

            var isArchived = archivedPackages is not null && archivedPackages.Contains(pkgName.Value.Value);

            results[pkgName.Value.Value] = new AndroidPackageSummary
            {
                PackageName = pkgName.Value,
                BaseApkPath = string.IsNullOrWhiteSpace(apkPath) ? null : apkPath,
                InstallerPackage = installer,
                IsSystemApp = isSystem,
                IsDisabled = isDisabled,
                IsSleeping = isSleeping,
                IsArchived = isArchived,
            };
        }

        if (archivedPackages is { Count: > 0 })
        {
            foreach (var archivedPkg in archivedPackages)
            {
                if (results.ContainsKey(archivedPkg))
                {
                    continue;
                }

                if (AndroidPackageName.TryCreate(archivedPkg, out var pkgName, out _))
                {
                    results[pkgName.Value.Value] = new AndroidPackageSummary
                    {
                        PackageName = pkgName.Value,
                        IsSystemApp = systemPackages.Contains(pkgName.Value.Value),
                        IsDisabled = disabledPackages.Contains(pkgName.Value.Value),
                        IsArchived = true,
                    };
                }
            }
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

    /// <summary>
    /// Extracts package names that expose a launchable home-screen activity from
    /// <c>cmd package query-activities --brief -a android.intent.action.MAIN -c android.intent.category.LAUNCHER</c>.
    /// </summary>
    public static HashSet<string> ParseLaunchablePackages(string? queryActivitiesOutput)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(queryActivitiesOutput))
        {
            return set;
        }

        foreach (var rawLine in queryActivitiesOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.Contains(' ') || line.Contains(':'))
            {
                continue;
            }

            var slashIdx = line.IndexOf('/');
            if (slashIdx <= 0 || slashIdx >= line.Length - 1)
            {
                continue;
            }

            var pkg = line[..slashIdx].Trim();
            if (AndroidPackageName.TryCreate(pkg, out var validated, out _))
            {
                set.Add(validated.Value.Value);
            }
        }

        return set;
    }

    /// <summary>
    /// Extracts a validated Android <c>package/activity</c> component name from
    /// <c>cmd package resolve-activity --brief</c> or <c>cmd package query-activities --brief</c>.
    /// </summary>
    public static IReadOnlyList<string> ParseResolvedComponents(string? output, string? expectedPackageName = null)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return [];
        }

        var results = new List<string>();
        foreach (var rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0
                || line.Contains(' ')
                || line.Contains(':')
                || line.Contains("No activity", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Error", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var slashIdx = line.IndexOf('/');
            if (slashIdx <= 0 || slashIdx >= line.Length - 1)
            {
                continue;
            }

            var pkg = line[..slashIdx];
            if (!AndroidPackageName.TryCreate(pkg, out _, out _))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(expectedPackageName)
                && !string.Equals(pkg, expectedPackageName, StringComparison.Ordinal))
            {
                continue;
            }

            if (!results.Contains(line, StringComparer.Ordinal))
            {
                results.Add(line);
            }
        }

        return results;
    }

    /// <summary>
    /// Parses <c>dumpsys package &lt;pkg&gt;</c> Activity Resolver Table to locate the primary
    /// <c>android.intent.action.MAIN</c> + <c>android.intent.category.LAUNCHER</c> component.
    /// </summary>
    public static IReadOnlyList<string> ParseMainLauncherComponentsFromDumpsys(string? dumpsysOutput, string packageName)
    {
        if (string.IsNullOrWhiteSpace(dumpsysOutput) || string.IsNullOrWhiteSpace(packageName))
        {
            return [];
        }

        var results = new List<string>();
        var inMainBlock = false;
        string? currentComponent = null;
        var hasMainAction = false;
        var hasLauncherCategory = false;

        void CommitIfLauncher()
        {
            if (currentComponent is not null && hasMainAction && hasLauncherCategory
                && !results.Contains(currentComponent, StringComparer.Ordinal))
            {
                results.Add(currentComponent);
            }
        }

        foreach (var rawLine in dumpsysOutput.Split(['\r', '\n']))
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (trimmed.Equals("android.intent.action.MAIN:", StringComparison.Ordinal))
            {
                CommitIfLauncher();
                inMainBlock = true;
                currentComponent = null;
                hasMainAction = false;
                hasLauncherCategory = false;
                continue;
            }

            if (!inMainBlock)
            {
                continue;
            }

            if (trimmed.EndsWith(':') && !trimmed.StartsWith("Action:", StringComparison.Ordinal) && !trimmed.StartsWith("Category:", StringComparison.Ordinal))
            {
                CommitIfLauncher();
                inMainBlock = false;
                currentComponent = null;
                continue;
            }

            if (trimmed.Contains(" filter ", StringComparison.Ordinal) && trimmed.Contains('/'))
            {
                CommitIfLauncher();
                currentComponent = null;
                hasMainAction = false;
                hasLauncherCategory = false;

                var tokens = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var comp = tokens.FirstOrDefault(t => t.StartsWith(packageName + "/", StringComparison.Ordinal));
                if (!string.IsNullOrWhiteSpace(comp))
                {
                    currentComponent = comp;
                }

                continue;
            }

            if (currentComponent is not null)
            {
                if (trimmed.Contains("android.intent.action.MAIN", StringComparison.Ordinal))
                {
                    hasMainAction = true;
                }

                if (trimmed.Contains("android.intent.category.LAUNCHER", StringComparison.Ordinal)
                    || trimmed.Contains("android.intent.category.LEANBACK_LAUNCHER", StringComparison.Ordinal))
                {
                    hasLauncherCategory = true;
                }
            }
        }

        CommitIfLauncher();
        return results;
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
        var isSleeping = false;
        var isStopped = false;
        var isSuspended = false;
        var isArchived = false;
        var isDebuggable = false;
        var sawPrimaryUser = false;

        var requestedPerms = new List<string>();
        var grantedPerms = new List<string>();
        var signingDigests = new List<string>();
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
                else
                {
                    ExtractDumpsysSigningDigests(trimmed, signingDigests);
                }

                if (userId is null && trimmed.StartsWith("userId=", StringComparison.Ordinal))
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
                    // Prefer User 0 (primary profile) so secondary profiles (e.g. Samsung Dual Messenger User 95)
                    // do not overwrite User 0's enabled/sleeping/stopped state.
                    var isUser0 = trimmed.StartsWith("User 0:", StringComparison.Ordinal);
                    if (isUser0 || !sawPrimaryUser)
                    {
                        if (isUser0 && trimmed.Contains("installed=", StringComparison.Ordinal))
                        {
                            sawPrimaryUser = true;
                        }

                        if (trimmed.Contains("stopped=true", StringComparison.OrdinalIgnoreCase))
                        {
                            isStopped = true;
                        }

                        if (trimmed.Contains("suspended=true", StringComparison.OrdinalIgnoreCase))
                        {
                            isSuspended = true;
                        }

                        if (trimmed.Contains("archived=true", StringComparison.OrdinalIgnoreCase))
                        {
                            isArchived = true;
                        }

                        if (trimmed.Contains("enabled=4", StringComparison.Ordinal))
                        {
                            isSleeping = true;
                            isDisabled = false;
                        }
                        else if (trimmed.Contains("enabled=2", StringComparison.Ordinal)
                                 || trimmed.Contains("enabled=3", StringComparison.Ordinal))
                        {
                            isDisabled = true;
                            isSleeping = false;
                        }
                        else if (trimmed.Contains("enabled=0", StringComparison.Ordinal)
                                 || trimmed.Contains("enabled=1", StringComparison.Ordinal))
                        {
                            isDisabled = false;
                            isSleeping = false;
                        }
                    }
                }
                else if (!sawPrimaryUser)
                {
                    if (trimmed.Contains("enabled=4", StringComparison.Ordinal))
                    {
                        isSleeping = true;
                        isDisabled = false;
                    }
                    else if (trimmed.Contains("enabled=2", StringComparison.Ordinal)
                             || trimmed.Contains("enabled=3", StringComparison.Ordinal))
                    {
                        isDisabled = true;
                        isSleeping = false;
                    }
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
            SigningCertSha256Digests = signingDigests.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            IsSystemApp = isSystem,
            IsDisabled = isDisabled,
            IsSleeping = isSleeping,
            IsStopped = isStopped,
            IsSuspended = isSuspended,
            IsArchived = isArchived,
            IsDebuggable = isDebuggable,
            FirstInstallTime = firstInstall,
            LastUpdateTime = lastUpdate,
            DataDir = dataDir,
            UserId = userId,
            RequestedPermissions = requestedPerms.Distinct(StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal).ToArray(),
            GrantedPermissions = grantedPerms.Distinct(StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal).ToArray(),
        };
    }

    /// <summary>
    /// Parses read-only <c>adb shell cmd appops get &lt;package&gt;</c> output into structured AppOps mode entries.
    /// </summary>
    public static IReadOnlyList<PackageAppOpEntry> ParseAppOpsOutput(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return [];
        }

        var entries = new List<PackageAppOpEntry>();
        var lines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var line in lines)
        {
            if (line.Equals("No operations.", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("Uid mode:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var colonIdx = line.IndexOf(':');
            if (colonIdx <= 0 || colonIdx >= line.Length - 1)
            {
                continue;
            }

            var op = line[..colonIdx].Trim();
            if (op.Length == 0 || op.Contains(' '))
            {
                continue;
            }

            var rest = line[(colonIdx + 1)..].Trim();
            var semiIdx = rest.IndexOf(';');
            var mode = (semiIdx >= 0 ? rest[..semiIdx] : rest).Trim();
            var detail = semiIdx >= 0 && semiIdx + 1 < rest.Length
                ? rest[(semiIdx + 1)..].Trim()
                : null;

            if (mode.Length == 0)
            {
                continue;
            }

            entries.Add(new PackageAppOpEntry(op, mode, string.IsNullOrWhiteSpace(detail) ? null : detail));
        }

        return entries;
    }

    private static void ExtractDumpsysSigningDigests(string trimmedLine, List<string> digests)
    {
        // 1. Explicit SHA-256 certificate digest lines exposed by some Android/OEM dumpsys formats.
        if (trimmedLine.Contains("sha-256", StringComparison.OrdinalIgnoreCase)
            || trimmedLine.Contains("sha256", StringComparison.OrdinalIgnoreCase)
            || trimmedLine.Contains("certDigest", StringComparison.OrdinalIgnoreCase))
        {
            foreach (Match m in Sha256HexCandidateRegex().Matches(trimmedLine))
            {
                if (CompanionHelperProfile.TryNormalizeSha256Fingerprint(m.Value, out var normalized)
                    && normalized is not null)
                {
                    digests.Add(normalized);
                }
            }
        }

        // 2. Hex-encoded DER X.509 certificates embedded in signatures:[3082...] or indented Signing Details blocks.
        if (trimmedLine.Contains("3082", StringComparison.Ordinal))
        {
            foreach (Match m in DerCertHexRegex().Matches(trimmedLine))
            {
                try
                {
                    var derBytes = Convert.FromHexString(m.Value);
                    using var cert = X509CertificateLoader.LoadCertificate(derBytes);
                    digests.Add(Convert.ToHexString(SHA256.HashData(cert.RawData)));
                }
                catch
                {
                    // Ignore non-DER tokens or short Java signature hashCodes (never treat hashCodes as crypto digests).
                }
            }
        }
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

    [GeneratedRegex(@"[0-9A-Fa-f]{2}(?:[:\-]?[0-9A-Fa-f]{2}){31}", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256HexCandidateRegex();

    [GeneratedRegex(@"\b3082(?:[0-9A-Fa-f]{2}){64,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex DerCertHexRegex();
}
