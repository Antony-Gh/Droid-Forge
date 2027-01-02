using System.Diagnostics.CodeAnalysis;

namespace DroidForge.Core.ValueObjects;

/// <summary>
/// Validated, normalized absolute POSIX path on an Android device.
/// Rejects relative paths, NUL/control characters, and unnormalized traversal segments.
/// </summary>
public readonly record struct RemotePath
{
    public const int MaxLength = 4096;

    private static readonly HashSet<string> ProtectedRoots = new(StringComparer.Ordinal)
    {
        "/",
        "/acct",
        "/apex",
        "/bin",
        "/boot",
        "/cache",
        "/config",
        "/data",
        "/data/adb",
        "/data/adb/modules",
        "/data/data",
        "/data/user",
        "/data/user/0",
        "/dev",
        "/etc",
        "/mnt",
        "/odm",
        "/oem",
        "/proc",
        "/product",
        "/sbin",
        "/sdcard",
        "/storage",
        "/storage/emulated",
        "/storage/emulated/0",
        "/storage/self",
        "/storage/self/primary",
        "/sys",
        "/system",
        "/system/bin",
        "/system_ext",
        "/vendor",
    };

    private RemotePath(string value) => Value = value;

    public static RemotePath Root { get; } = new("/");

    public string Value { get; }

    public bool IsRoot => string.Equals(Value, "/", StringComparison.Ordinal);

    /// <summary>
    /// True when the path targets a critical Android partition or primary storage root
    /// that must never be deleted or renamed.
    /// </summary>
    public bool IsProtectedSystemRoot => ProtectedRoots.Contains(Value);

    /// <summary>
    /// True when the path is a protected root or core OS state directory (such as <c>/data/system</c>)
    /// that must never be modified or deleted even under root privileges.
    /// </summary>
    public bool IsProtectedRootTarget =>
        IsProtectedSystemRoot || string.Equals(Value, "/data/system", StringComparison.Ordinal);

    /// <summary>Final path segment name, or "/" when <see cref="IsRoot"/> is true.</summary>
    public string FileName
    {
        get
        {
            if (IsRoot)
            {
                return "/";
            }

            var slash = Value.LastIndexOf('/');
            return slash < 0 ? Value : Value[(slash + 1)..];
        }
    }

    /// <summary>Parent directory path, or <see cref="Root"/> when already at root.</summary>
    public RemotePath Parent
    {
        get
        {
            if (IsRoot)
            {
                return Root;
            }

            var slash = Value.LastIndexOf('/');
            return slash <= 0 ? Root : new RemotePath(Value[..slash]);
        }
    }

    public static bool TryCreate(string? raw, [NotNullWhen(true)] out RemotePath? result) =>
        TryCreate(raw, out result, out _);

    public static bool TryCreate(
        string? raw,
        [NotNullWhen(true)] out RemotePath? result,
        out string? error)
    {
        result = null;
        error = null;

        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "Device path cannot be empty.";
            return false;
        }

        if (raw.Length > MaxLength)
        {
            error = $"Device path exceeds maximum length of {MaxLength} characters.";
            return false;
        }

        foreach (var ch in raw)
        {
            if (ch == '\0' || ch == '\r' || ch == '\n')
            {
                error = "Device path must not contain NUL or newline control characters.";
                return false;
            }
        }

        if (!raw.StartsWith('/'))
        {
            error = "Device path must be an absolute POSIX path starting with '/'.";
            return false;
        }

        var segments = raw.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
        {
            if (segment is "." or "..")
            {
                error = "Device path must not contain '.' or '..' traversal segments.";
                return false;
            }
        }

        var normalized = segments.Length == 0 ? "/" : "/" + string.Join('/', segments);
        if (normalized.Length > MaxLength)
        {
            error = $"Normalized device path exceeds maximum length of {MaxLength} characters.";
            return false;
        }

        result = new RemotePath(normalized);
        return true;
    }

    public static RemotePath Create(string raw)
    {
        if (!TryCreate(raw, out var path, out var error))
        {
            throw new ArgumentException(error ?? "Invalid Android device path.", nameof(raw));
        }

        return path.Value;
    }

    public static bool TryValidateChildName(string? childName, out string? error)
    {
        error = null;
        if (string.IsNullOrEmpty(childName))
        {
            error = "Entry name cannot be empty.";
            return false;
        }

        if (childName is "." or "..")
        {
            error = "Entry name cannot be '.' or '..'.";
            return false;
        }

        foreach (var ch in childName)
        {
            if (ch == '/' || ch == '\0' || ch == '\r' || ch == '\n')
            {
                error = "Entry name must not contain '/', NUL, or newline characters.";
                return false;
            }
        }

        return true;
    }

    public bool TryCombine(string childName, [NotNullWhen(true)] out RemotePath? combined, out string? error)
    {
        combined = null;
        if (!TryValidateChildName(childName, out error))
        {
            return false;
        }

        var candidate = IsRoot ? "/" + childName : Value + "/" + childName;
        return TryCreate(candidate, out combined, out error);
    }

    public RemotePath Combine(string childName)
    {
        if (!TryCombine(childName, out var combined, out var error))
        {
            throw new ArgumentException(error ?? "Invalid child entry name.", nameof(childName));
        }

        return combined.Value;
    }

    public override string ToString() => Value;
}
