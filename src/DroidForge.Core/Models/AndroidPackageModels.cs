using DroidForge.Core.ValueObjects;

namespace DroidForge.Core.Models;

/// <summary>Filter scope for Android package enumeration.</summary>
public enum PackageListScope
{
    User = 0,
    System,
    Disabled,
    Archived,
    All,
}

/// <summary>Detected local Android package or bundle archive format prior to installation.</summary>
public enum LocalApkPackageKind
{
    SingleApk = 0,
    SplitApkSet,
    ApksBundle,
    XapkBundle,
    ApkmBundle,
}

/// <summary>Individual APK component inside a local split-APK selection or packed bundle.</summary>
public sealed record LocalApkSplitEntry(
    string FileName,
    string? EntryPath,
    long SizeBytes,
    string? DetectedAbi,
    bool IsBase,
    bool MatchesTargetDevice = true);

/// <summary>Signing certificate metadata extracted locally from APK v1 or v2/v3 signatures.</summary>
public sealed record LocalApkSigningSummary(
    string SchemeSummary,
    string? Subject,
    string? Issuer,
    string? Sha256Fingerprint,
    DateTimeOffset? NotBefore,
    DateTimeOffset? NotAfter);

/// <summary>Pure-.NET local pre-install inspection summary for single APKs, split sets, and packed bundles.</summary>
public sealed record LocalApkInspection
{
    public required IReadOnlyList<string> SourcePaths { get; init; }

    public required LocalApkPackageKind Kind { get; init; }

    public required string DisplayTitle { get; init; }

    public string? PackageName { get; init; }

    public string? VersionName { get; init; }

    public long? VersionCode { get; init; }

    public int? MinSdk { get; init; }

    public int? TargetSdk { get; init; }

    public bool IsDebuggable { get; init; }

    public bool IsTestOnly { get; init; }

    public long TotalSizeBytes { get; init; }

    public byte[]? IconBytes { get; init; }

    public IReadOnlyList<string> DetectedAbis { get; init; } = [];

    public IReadOnlyList<string> RequestedPermissions { get; init; } = [];

    public IReadOnlyList<LocalApkSplitEntry> Splits { get; init; } = [];

    public LocalApkSigningSummary? Signing { get; init; }

    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>Lightweight summary of an installed Android package returned by <c>pm list packages</c>.</summary>
public sealed record AndroidPackageSummary
{
    public required AndroidPackageName PackageName { get; init; }

    public string? BaseApkPath { get; init; }

    public string? InstallerPackage { get; init; }

    public bool IsSystemApp { get; init; }

    public bool IsDisabled { get; init; }

    /// <summary>
    /// True when the package is in Android 15+ archived state (<c>pm list packages --archived</c>),
    /// where the app icon and user data remain on device while the APK binaries are offloaded.
    /// </summary>
    public bool IsArchived { get; init; }

    /// <summary>
    /// True when the package is in Android <c>COMPONENT_ENABLED_STATE_DISABLED_UNTIL_USED</c> (<c>enabled=4</c>),
    /// such as Samsung Deep Sleeping or Android App Hibernation. These apps remain visible on the home screen
    /// and wake automatically when launched.
    /// </summary>
    public bool IsSleeping { get; init; }

    public bool IsProtectedSystemPackage =>
        IsSystemApp && IsCriticalAndroidPackage(PackageName.Value);

    public static bool IsCriticalAndroidPackage(string packageName)
    {
        if (string.IsNullOrWhiteSpace(packageName))
        {
            return false;
        }

        return packageName.Equals("android", StringComparison.OrdinalIgnoreCase)
            || packageName.Equals("com.android.systemui", StringComparison.OrdinalIgnoreCase)
            || packageName.Equals("com.android.settings", StringComparison.OrdinalIgnoreCase)
            || packageName.Equals("com.android.phone", StringComparison.OrdinalIgnoreCase)
            || packageName.Equals("com.android.server.telecom", StringComparison.OrdinalIgnoreCase)
            || packageName.Equals("com.android.providers.settings", StringComparison.OrdinalIgnoreCase)
            || packageName.Equals("com.android.providers.telephony", StringComparison.OrdinalIgnoreCase)
            || packageName.Equals("com.android.permissioncontroller", StringComparison.OrdinalIgnoreCase)
            || packageName.Equals("com.google.android.permissioncontroller", StringComparison.OrdinalIgnoreCase)
            || packageName.Equals("com.android.packageinstaller", StringComparison.OrdinalIgnoreCase)
            || packageName.Equals("com.google.android.packageinstaller", StringComparison.OrdinalIgnoreCase)
            || packageName.Equals("com.android.keychain", StringComparison.OrdinalIgnoreCase)
            || packageName.Equals("com.android.shell", StringComparison.OrdinalIgnoreCase)
            || packageName.Equals("com.google.android.gms", StringComparison.OrdinalIgnoreCase)
            || packageName.Equals("com.google.android.gsf", StringComparison.OrdinalIgnoreCase)
            || packageName.Equals("com.android.vending", StringComparison.OrdinalIgnoreCase)
            || packageName.StartsWith("com.android.internal.", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Detailed Android package inspection parsed from <c>dumpsys package</c>.</summary>
public sealed record AndroidPackageDetails
{
    public required AndroidPackageName PackageName { get; init; }

    public string? VersionName { get; init; }

    public long? VersionCode { get; init; }

    public int? MinSdk { get; init; }

    public int? TargetSdk { get; init; }

    public string? InstallerPackage { get; init; }

    public string? BaseApkPath { get; init; }

    public IReadOnlyList<string> ApkPaths { get; init; } = [];

    public string? CodePath { get; init; }

    public string? NativeLibraryPath { get; init; }

    public string? PrimaryCpuAbi { get; init; }

    public string? ApkSigningVersion { get; init; }

    /// <summary>Full X.509 SHA-256 certificate digests explicitly exposed by <c>dumpsys package</c> (uppercase hex).</summary>
    public IReadOnlyList<string> SigningCertSha256Digests { get; init; } = [];

    public long? BaseApkSizeBytes { get; init; }

    public bool IsSystemApp { get; init; }

    public bool IsDisabled { get; init; }

    /// <summary>
    /// True when the package is in Android <c>COMPONENT_ENABLED_STATE_DISABLED_UNTIL_USED</c> (<c>enabled=4</c>),
    /// such as Samsung Deep Sleeping or Android App Hibernation. These apps remain visible on the home screen
    /// and wake automatically when launched.
    /// </summary>
    public bool IsSleeping { get; init; }

    public bool IsStopped { get; init; }

    public bool IsSuspended { get; init; }

    public bool IsArchived { get; init; }

    public bool IsDebuggable { get; init; }

    public string? FirstInstallTime { get; init; }

    public string? LastUpdateTime { get; init; }

    public string? DataDir { get; init; }

    public int? UserId { get; init; }

    public IReadOnlyList<string> RequestedPermissions { get; init; } = [];

    public IReadOnlyList<string> GrantedPermissions { get; init; } = [];

    public static bool IsValidPermissionName(string? permissionName)
    {
        if (string.IsNullOrWhiteSpace(permissionName) || permissionName.Length > 256)
        {
            return false;
        }

        var parts = permissionName.Split('.');
        if (parts.Length < 2)
        {
            return false;
        }

        foreach (var part in parts)
        {
            if (part.Length == 0)
            {
                return false;
            }

            foreach (var ch in part)
            {
                if (!char.IsAsciiLetterOrDigit(ch) && ch != '_')
                {
                    return false;
                }
            }
        }

        return true;
    }
}

/// <summary>Options controlling APK or split APK installation via <c>adb install</c> / <c>adb install-multiple</c>.</summary>
public sealed record ApkInstallOptions
{
    /// <summary>Reinstall an existing app, keeping its data (<c>-r</c>).</summary>
    public bool ReplaceExisting { get; init; } = true;

    /// <summary>Allow version code downgrade (<c>-d</c>, only honored for debuggable builds on non-root devices).</summary>
    public bool AllowDowngrade { get; init; }

    /// <summary>Grant all runtime permissions listed in the manifest (<c>-g</c>).</summary>
    public bool GrantRuntimePermissions { get; init; }

    /// <summary>Allow installing test-only APKs (<c>-t</c>).</summary>
    public bool AllowTestPackages { get; init; }

    /// <summary>
    /// Bypass Android 14+ low targetSdkVersion (&lt; API 23/24) installation block
    /// (<c>--bypass-low-target-sdk-block</c>). Gated in Advanced Mode with explicit risk confirmation.
    /// </summary>
    public bool BypassLowTargetSdkBlock { get; init; }
}

/// <summary>Translates Android <c>INSTALL_FAILED_*</c> failure tokens into clear, actionable messages.</summary>
public static class ApkInstallErrorTranslator
{
    private static readonly (string Code, string Explanation)[] KnownErrors =
    [
        ("INSTALL_FAILED_ALREADY_EXISTS", "The application is already installed. Enable 'Replace existing' to update it in place."),
        ("INSTALL_FAILED_VERSION_DOWNGRADE", "A newer version of this app is already installed on the device. Uninstall it first or enable downgrade (debuggable builds only)."),
        ("INSTALL_FAILED_UPDATE_INCOMPATIBLE", "The APK is signed with a different certificate than the currently installed version. Uninstall the existing app first."),
        ("INSTALL_FAILED_INSUFFICIENT_STORAGE", "Not enough free storage space on the Android device to install this package."),
        ("INSTALL_FAILED_NO_MATCHING_ABIS", "This APK does not contain native libraries compatible with the device's CPU architecture (ABI)."),
        ("INSTALL_FAILED_OLDER_SDK", "This APK requires a newer Android version (higher minSdk) than this device runs."),
        ("INSTALL_FAILED_TEST_ONLY", "This APK is marked android:testOnly=\"true\". Enable 'Allow test APKs' to install it."),
        ("INSTALL_FAILED_INVALID_APK", "The APK file is corrupted, incomplete, or not a valid Android package archive."),
        ("INSTALL_FAILED_MISSING_SPLIT", "This is a split APK bundle missing one or more required split APKs. Select all split .apk files together."),
        ("INSTALL_FAILED_USER_RESTRICTED", "Installation was blocked by the device user or Android Developer Options (check 'Install via USB')."),
        ("INSTALL_PARSE_FAILED_NO_CERTIFICATES", "The APK is unsigned or has an invalid v1/v2/v3 signature."),
        ("INSTALL_PARSE_FAILED_INCONSISTENT_CERTIFICATES", "APK splits or update signatures do not match."),
        ("INSTALL_FAILED_CONFLICTING_PROVIDER", "Another installed app already defines the same Android ContentProvider authority."),
        ("INSTALL_FAILED_DUPLICATE_PERMISSION", "Another installed app already declares the same custom permission."),
        ("INSTALL_FAILED_VERIFICATION_FAILURE", "Google Play Protect or the device's package verifier blocked installation."),
        ("INSTALL_FAILED_DEPRECATED_SDK_VERSION", "Android 14+ blocked this APK because its targetSdkVersion is below the supported minimum (< API 23/24). Switch to Advanced Mode and enable 'Bypass low targetSdk block' only if you trust this legacy package."),
        ("Unknown option: --bypass-low-target-sdk-block", "Connected device or ADB version does not recognize '--bypass-low-target-sdk-block' (requires Android 14+ / Platform-Tools 34+)."),
    ];

    public static string Translate(string? rawOutput)
    {
        if (string.IsNullOrWhiteSpace(rawOutput))
        {
            return "APK installation failed with no diagnostic message from Android Package Manager.";
        }

        foreach (var (code, explanation) in KnownErrors)
        {
            if (rawOutput.Contains(code, StringComparison.OrdinalIgnoreCase))
            {
                return $"{explanation} ({code})";
            }
        }

        var firstLine = rawOutput
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(l => l.Contains("Failure", StringComparison.OrdinalIgnoreCase)
                || l.Contains("INSTALL_", StringComparison.OrdinalIgnoreCase)
                || l.Contains("Exception", StringComparison.OrdinalIgnoreCase))
            ?? rawOutput.Trim();

        return $"APK installation failed: {firstLine}";
    }
}
