using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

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
            canonicalTarget = Path.TrimEndingDirectorySeparator(Path.GetFullPath(current));
        }
        catch (Exception ex)
        {
            error = $"Could not resolve destination path: {ex.Message}";
            return false;
        }

        var normalizedRoot = Path.TrimEndingDirectorySeparator(canonicalRoot);
        var rootWithSep = normalizedRoot.EndsWith(Path.DirectorySeparatorChar)
            || normalizedRoot.EndsWith(Path.AltDirectorySeparatorChar)
            ? normalizedRoot
            : normalizedRoot + Path.DirectorySeparatorChar;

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
    /// <paramref name="canonicalTarget"/> (and the target itself if it already exists, including dangling symlinks)
    /// and rejects any symbolic link, NTFS junction, or name-surrogate reparse point that could redirect writes
    /// outside the root, while permitting non-redirecting cloud-sync folders such as Windows OneDrive.
    /// </summary>
    public static bool TryEnsureNoReparsePointEscape(
        string canonicalRoot,
        string canonicalTarget,
        out string? error)
    {
        error = null;

        if (!TryValidateRootDirectory(canonicalRoot, out var validatedRoot, out error))
        {
            return false;
        }

        var root = Path.TrimEndingDirectorySeparator(validatedRoot);

        string target;
        try
        {
            target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(canonicalTarget));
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
            error = "Host destination root cannot be a symbolic link or junction.";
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

    /// <summary>
    /// Safely identifies and removes orphaned <c>&lt;dest&gt;.&lt;8hex&gt;.droidforge.part</c> files belonging
    /// strictly to <paramref name="validatedDestinationFilePath"/> after an interrupted download.
    /// Never touches the final destination file, unrelated files, or reparse points/symlinks.
    /// </summary>
    public static bool TryCleanupOrphanPartFiles(
        string validatedDestinationFilePath,
        out int deletedCount,
        out string summary)
    {
        deletedCount = 0;
        if (string.IsNullOrWhiteSpace(validatedDestinationFilePath) || !Path.IsPathFullyQualified(validatedDestinationFilePath))
        {
            summary = "Skipped orphan part cleanup: destination path is not fully qualified.";
            return false;
        }

        var dir = Path.GetDirectoryName(validatedDestinationFilePath);
        var fileName = Path.GetFileName(validatedDestinationFilePath);
        if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrWhiteSpace(fileName) || !Directory.Exists(dir))
        {
            summary = "No orphaned temporary part files found during recovery.";
            return true;
        }

        if (!TryEnsureNoReparsePointEscape(dir, validatedDestinationFilePath, out var reparseErr))
        {
            summary = $"Skipped orphan part cleanup due to reparse-point check ({reparseErr}).";
            return false;
        }

        var prefix = fileName + ".";
        var expectedLength = prefix.Length + 8 + AtomicPartExtension.Length;
        var failures = 0;

        try
        {
            foreach (var candidate in Directory.EnumerateFiles(dir, $"{prefix}????????{AtomicPartExtension}", SearchOption.TopDirectoryOnly))
            {
                var candidateName = Path.GetFileName(candidate);
                if (candidateName.Length != expectedLength
                    || !candidateName.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                    || !candidateName.EndsWith(AtomicPartExtension, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var hexSpan = candidateName.AsSpan(prefix.Length, 8);
                var allHex = true;
                foreach (var ch in hexSpan)
                {
                    if (!Uri.IsHexDigit(ch))
                    {
                        allHex = false;
                        break;
                    }
                }

                if (!allHex || IsReparsePointOrSymlink(candidate))
                {
                    continue;
                }

                try
                {
                    File.Delete(candidate);
                    deletedCount++;
                }
                catch
                {
                    failures++;
                }
            }
        }
        catch (Exception ex)
        {
            summary = $"Warning: could not scan destination directory for orphaned part files ({ex.Message}).";
            return false;
        }

        if (failures > 0)
        {
            summary = $"Removed {deletedCount} orphaned temporary part file(s); {failures} could not be deleted (file may be in use).";
            return false;
        }

        summary = deletedCount > 0
            ? $"Cleaned up {deletedCount} orphaned temporary part file(s) from interrupted transfer."
            : "No orphaned temporary part files remained after interruption.";
        return true;
    }

    /// <summary>
    /// Returns <c>true</c> if <paramref name="path"/> is a symbolic link (including dangling symlinks),
    /// an NTFS junction/mount point, or another path-redirecting (name-surrogate) reparse point.
    /// Non-redirecting Windows reparse points such as OneDrive Cloud Filter folders (<c>IO_REPARSE_TAG_CLOUD</c>)
    /// return <c>false</c>.
    /// </summary>
    public static bool IsReparsePointOrSymlink(string path)
    {
        try
        {
            var fileInfo = new FileInfo(path);
            if (fileInfo.LinkTarget is not null)
            {
                return true;
            }

            var dirInfo = new DirectoryInfo(path);
            if (dirInfo.LinkTarget is not null)
            {
                return true;
            }

            if (OperatingSystem.IsWindows())
            {
                return IsWindowsNameSurrogateReparsePoint(path);
            }

            if (Directory.Exists(path) || File.Exists(path))
            {
                return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
            }

            return false;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch
        {
            // Treat unreadable metadata conservatively as blocked.
            return true;
        }
    }

    private static bool IsWindowsNameSurrogateReparsePoint(string path)
    {
        const uint fileShareAll = 0x00000001 | 0x00000002 | 0x00000004;
        const uint openExisting = 3;
        const uint fileFlagBackupSemantics = 0x02000000;
        const uint fileFlagOpenReparsePoint = 0x00200000;
        const uint reparseTagNameSurrogateBit = 0x20000000;
        const int fileAttributeTagInfo = 9;
        const int errorFileNotFound = 2;
        const int errorPathNotFound = 3;

        using var handle = WindowsNative.CreateFileW(
            path,
            0,
            fileShareAll,
            IntPtr.Zero,
            openExisting,
            fileFlagBackupSemantics | fileFlagOpenReparsePoint,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            var err = Marshal.GetLastWin32Error();
            return err is not (errorFileNotFound or errorPathNotFound);
        }

        if (!WindowsNative.GetFileInformationByHandleEx(
                handle,
                fileAttributeTagInfo,
                out var tagInfo,
                (uint)Marshal.SizeOf<WindowsNative.FileAttributeTagInfo>()))
        {
            return true;
        }

        if ((tagInfo.FileAttributes & (uint)FileAttributes.ReparsePoint) == 0)
        {
            return false;
        }

        return (tagInfo.ReparseTag & reparseTagNameSurrogateBit) != 0;
    }

    private static class WindowsNative
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct FileAttributeTagInfo
        {
            public uint FileAttributes;
            public uint ReparseTag;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern SafeFileHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetFileInformationByHandleEx(
            SafeFileHandle hFile,
            int fileInformationClass,
            out FileAttributeTagInfo lpFileInformation,
            uint dwBufferSize);
    }
}
