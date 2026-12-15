namespace DroidForge.Core.Models;

/// <summary>Provider-agnostic configuration for detecting an optional, separately maintained Android companion helper.</summary>
public sealed record CompanionHelperProfile
{
    public string DisplayName { get; init; } = string.Empty;

    public string PackageName { get; init; } = string.Empty;

    /// <summary>Optional SHA-256 signing certificate fingerprint (64 uppercase hex characters).</summary>
    public string? ExpectedSignerSha256 { get; init; }

    /// <summary>Optional minimum required Android <c>versionCode</c>.</summary>
    public long? MinVersionCode { get; init; }

    /// <summary>
    /// Opt-in flag allowing DroidForge to pull <c>base.apk</c> for local X.509 verification
    /// when <c>dumpsys package</c> does not expose sufficient certificate bytes.
    /// </summary>
    public bool AllowBaseApkPullFallback { get; init; }

    public static bool TryNormalizeSha256Fingerprint(string? raw, out string? normalized)
    {
        normalized = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        Span<char> hex = stackalloc char[64];
        var len = 0;
        foreach (var ch in raw)
        {
            if (ch is ':' or '-' or ' ' or '\t')
            {
                continue;
            }

            if (!Uri.IsHexDigit(ch) || len >= 64)
            {
                return false;
            }

            hex[len++] = char.ToUpperInvariant(ch);
        }

        if (len != 64)
        {
            return false;
        }

        normalized = new string(hex);
        return true;
    }
}

public enum CompanionVerificationState
{
    NotConfigured = 0,
    NotInstalled = 1,
    Verified = 2,
    PartiallyVerified = 3,
    Mismatch = 4,
    Unverifiable = 5,
}

public enum CompanionVerificationSource
{
    None = 0,
    PackageMetadataOnly = 1,
    DumpsysSignatures = 2,
    PulledBaseApk = 3,
}

public sealed record CompanionVerificationResult(
    CompanionVerificationState State,
    CompanionVerificationSource Source,
    string Summary,
    IReadOnlyList<string> Details,
    long? InstalledVersionCode = null,
    string? InstalledVersionName = null,
    string? ObservedSignerSha256 = null,
    string? ApkSigningVersion = null);
