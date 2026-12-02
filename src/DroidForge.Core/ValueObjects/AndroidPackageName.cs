using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace DroidForge.Core.ValueObjects;

/// <summary>
/// Strictly validated Android application package name (e.g. <c>com.example.app</c>).
/// Rejects shell metacharacters, whitespace, path separators, and malformed identifiers before
/// any <c>adb</c> or <c>pm</c> invocation.
/// </summary>
public readonly partial record struct AndroidPackageName
{
    public const int MaxLength = 255;

    public string Value { get; }

    private AndroidPackageName(string value) => Value = value;

    public static AndroidPackageName Create(string raw)
    {
        if (!TryCreate(raw, out var packageName, out var error))
        {
            throw new ArgumentException(error ?? $"Invalid Android package name '{raw}'.", nameof(raw));
        }

        return packageName.Value;
    }

    public static bool TryCreate(
        string? raw,
        [NotNullWhen(true)] out AndroidPackageName? packageName,
        out string? error)
    {
        packageName = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "Package name cannot be empty.";
            return false;
        }

        var trimmed = raw.Trim();
        if (trimmed.Length > MaxLength)
        {
            error = $"Package name exceeds maximum length of {MaxLength} characters.";
            return false;
        }

        if (!PackagePattern().IsMatch(trimmed))
        {
            error = $"'{trimmed}' is not a valid Android package name (expected dot-separated segments like 'com.example.app').";
            return false;
        }

        packageName = new AndroidPackageName(trimmed);
        error = null;
        return true;
    }

    public override string ToString() => Value;

    // Android package names have at least two dot-separated Java-like identifier segments (allow '-' for some vendor APEX/overlay packages).
    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z0-9_][A-Za-z0-9_\-]*)+$", RegexOptions.CultureInvariant)]
    private static partial Regex PackagePattern();
}
