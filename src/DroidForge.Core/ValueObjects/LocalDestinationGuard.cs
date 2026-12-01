using System.Diagnostics.CodeAnalysis;

namespace DroidForge.Core.ValueObjects;

/// <summary>
/// Validates host destination directories and resolves safe local file targets independently of Android
/// <see cref="RemotePath"/> validation. Prevents path traversal, illegal host characters, Windows reserved
/// device names, and escaping outside the chosen destination root.
/// </summary>
public static class LocalDestinationGuard
{
    public const string AtomicPartExtension = ".droidforge.part";

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private static readonly char[] CrossPlatformInvalidFileNameChars =
    [
        '/', '\\', ':', '*', '?', '"', '<', '>', '|', '\0', '\r', '\n',
    ];

    /// <summary>
    /// Validates that <paramref name="destinationRoot"/> is a fully qualified host path containing no NUL
    /// or newline characters and resolves its canonical full path.
    /// </summary>
    public static bool TryValidateRootDirectory(
        string? destinationRoot,
        [NotNullWhen(true)] out string? fullRootPath,
        out string? error)
    {
        fullRootPath = null;
        error = null;

        if (string.IsNullOrWhiteSpace(destinationRoot))
        {
            error = "Host destination directory cannot be empty.";
            return false;
        }

        foreach (var ch in destinationRoot)
        {
            if (ch == '\0' || ch == '\r' || ch == '\n')
            {
                error = "Host destination directory contains illegal control characters.";
                return false;
            }
        }

        if (!Path.IsPathFullyQualified(destinationRoot))
        {
            error = "Host destination directory must be a fully qualified path.";
            return false;
        }

        try
        {
            fullRootPath = Path.GetFullPath(destinationRoot);
            return true;
        }
        catch (Exception ex)
        {
            error = $"Host destination directory is invalid: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Validates a single remote entry name for safe creation on the host filesystem without mutating it.
    /// Rejects path separators, traversal segments, control chars, cross-platform illegal characters,
    /// trailing dots/spaces (Windows hazard), and Windows reserved device names.
    /// </summary>
    public static bool TryValidateHostEntryName(string? entryName, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(entryName))
        {
            error = "Target file name cannot be empty.";
            return false;
        }

        if (entryName is "." or "..")
        {
            error = "Target file name cannot be a traversal segment ('.' or '..').";
            return false;
        }

        if (entryName.IndexOfAny(CrossPlatformInvalidFileNameChars) >= 0)
        {
            error = "Target file name contains characters not allowed on the host filesystem.";
            return false;
        }

        foreach (var ch in entryName)
        {
            if (ch < 0x20)
            {
                error = "Target file name contains illegal control characters.";
                return false;
            }
        }

        if (entryName.EndsWith('.') || entryName.EndsWith(' '))
        {
            error = "Target file name must not end with a space or dot.";
            return false;
        }

        var stem = Path.GetFileNameWithoutExtension(entryName);
        if (WindowsReservedNames.Contains(entryName) || WindowsReservedNames.Contains(stem))
        {
            error = $"Target file name '{entryName}' conflicts with a reserved OS device name.";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Resolves <paramref name="relativeSegments"/> beneath <paramref name="destinationRoot"/> and guarantees
    /// the resulting canonical path stays strictly inside <paramref name="destinationRoot"/>.
    /// </summary>
    public static bool TryResolveContainedPath(
        string destinationRoot,
        IReadOnlyList<string> relativeSegments,
        [NotNullWhen(true)] out string? resolvedFullPath,
        out string? error)
    {
        resolvedFullPath = null;
        if (!TryValidateRootDirectory(destinationRoot, out var canonicalRoot, out error))
        {
            return false;
        }

        if (relativeSegments is null || relativeSegments.Count == 0)
        {
            error = "At least one destination path segment is required.";
            return false;
        }

        var current = canonicalRoot;
        foreach (var segment in relativeSegments)
        {
            if (!TryValidateHostEntryName(segment, out error))
            {
                return false;
            }

            current = Path.Combine(current, segment);
        }

        string canonicalTarget;
        try
        {
            canonicalTarget = Path.GetFullPath(current);
        }
        catch (Exception ex)
        {
            error = $"Could not resolve destination path: {ex.Message}";
            return false;
        }

        var rootWithSep = canonicalRoot.EndsWith(Path.DirectorySeparatorChar)
            || canonicalRoot.EndsWith(Path.AltDirectorySeparatorChar)
            ? canonicalRoot
            : canonicalRoot + Path.DirectorySeparatorChar;

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!canonicalTarget.StartsWith(rootWithSep, comparison))
        {
            error = "Resolved destination path escapes the selected host directory.";
            return false;
        }

        resolvedFullPath = canonicalTarget;
        return true;
    }

    /// <summary>
    /// Walks every existing directory component from <paramref name="canonicalRoot"/> down to
    /// <paramref name="canonicalTarget"/> (and the target itself if it already exists) and rejects
    /// any symbolic link, NTFS junction, or OS reparse point that could redirect writes outside the root.
    /// </summary>
    public static bool TryEnsureNoReparsePointEscape(
        string canonicalRoot,
        string canonicalTarget,
        out string? error)
    {
        error = null;

        if (!TryValidateRootDirectory(canonicalRoot, out var root, out error))
        {
            return false;
        }

        string target;
        try
        {
            target = Path.GetFullPath(canonicalTarget);
        }
        catch (Exception ex)
        {
            error = $"Invalid target path: {ex.Message}";
            return false;
        }

        var rootWithSep = root.EndsWith(Path.DirectorySeparatorChar)
            || root.EndsWith(Path.AltDirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!string.Equals(target, root, comparison) && !target.StartsWith(rootWithSep, comparison))
        {
            error = "Target path escapes the selected host directory.";
            return false;
        }

        // Check root itself if it exists.
        if (IsReparsePointOrSymlink(root))
        {
            error = "Host destination root cannot be a symbolic link or reparse point.";
            return false;
        }

        if (string.Equals(target, root, comparison))
        {
            return true;
        }

        var relative = target[rootWithSep.Length..];
        var parts = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        var current = root;

        foreach (var part in parts)
        {
            current = Path.Combine(current, part);
            if (IsReparsePointOrSymlink(current))
            {
                error = $"Host destination path component '{part}' is a symbolic link or reparse point, which is blocked to prevent directory escape.";
                return false;
            }
        }

        return true;
    }

    /// <summary>Resolves a unique atomic temporary part-file path alongside a validated host destination file.</summary>
    public static string BuildAtomicPartPath(string validatedDestinationFilePath, Guid? attemptId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(validatedDestinationFilePath);
        var suffix = (attemptId ?? Guid.NewGuid()).ToString("N")[..8];
        return $"{validatedDestinationFilePath}.{suffix}{AtomicPartExtension}";
    }

    private static bool IsReparsePointOrSymlink(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                var info = new DirectoryInfo(path);
                return (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null;
            }

            if (File.Exists(path))
            {
                var info = new FileInfo(path);
                return (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null;
            }

            return false;
        }
        catch
        {
            // Treat unreadable metadata conservatively as blocked.
            return true;
        }
    }
}
