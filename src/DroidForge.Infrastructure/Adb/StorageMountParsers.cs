using DroidForge.Core.Models;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Infrastructure.Adb;

/// <summary>
/// Parses Android <c>/proc/mounts</c> (and fallback <c>mount</c> output) into typed <see cref="StorageMountInfo"/> records
/// and resolves the most-specific mount covering any <see cref="RemotePath"/>.
/// </summary>
public static class StorageMountParsers
{
    /// <summary>Parses lines in standard Linux <c>/proc/mounts</c> format: <c>device mountpoint fstype options dump pass</c>.</summary>
    public static IReadOnlyList<StorageMountInfo> ParseProcMounts(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return [];
        }

        var mounts = new List<StorageMountInfo>();
        foreach (var rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = rawLine.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4)
            {
                continue;
            }

            var mountPoint = UnescapeProcMountPath(parts[1]);
            if (!mountPoint.StartsWith('/') || mountPoint.Contains('\0') || mountPoint.Contains('\r') || mountPoint.Contains('\n'))
            {
                continue;
            }

            var options = ParseOptions(parts[3]);
            mounts.Add(new StorageMountInfo
            {
                Device = parts[0],
                MountPoint = NormalizeMountPoint(mountPoint),
                FilesystemType = parts[2],
                Options = options,
            });
        }

        return mounts;
    }

    /// <summary>Parses fallback <c>mount</c> format: <c>device on /path type fstype (ro,noexec,...)</c>.</summary>
    public static IReadOnlyList<StorageMountInfo> ParseMountCommandOutput(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return [];
        }

        var mounts = new List<StorageMountInfo>();
        foreach (var rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var onIdx = rawLine.IndexOf(" on ", StringComparison.Ordinal);
            var typeIdx = onIdx >= 0 ? rawLine.IndexOf(" type ", onIdx + 4, StringComparison.Ordinal) : -1;
            var openParen = typeIdx >= 0 ? rawLine.IndexOf('(', typeIdx + 6) : -1;
            var closeParen = openParen >= 0 ? rawLine.LastIndexOf(')') : -1;

            if (onIdx <= 0 || typeIdx <= onIdx + 4 || openParen <= typeIdx + 6 || closeParen <= openParen)
            {
                continue;
            }

            var device = rawLine[..onIdx].Trim();
            var mountPoint = rawLine[(onIdx + 4)..typeIdx].Trim();
            var fsType = rawLine[(typeIdx + 6)..openParen].Trim();
            var rawOpts = rawLine[(openParen + 1)..closeParen].Trim();

            if (!mountPoint.StartsWith('/'))
            {
                continue;
            }

            mounts.Add(new StorageMountInfo
            {
                Device = device,
                MountPoint = NormalizeMountPoint(mountPoint),
                FilesystemType = fsType,
                Options = ParseOptions(rawOpts),
            });
        }

        return mounts;
    }

    /// <summary>Finds the longest-prefix mount covering <paramref name="path"/> (preferring the last matching entry when mounts overlap).</summary>
    public static StorageMountInfo? FindMountForPath(IReadOnlyList<StorageMountInfo> mounts, RemotePath path)
    {
        ArgumentNullException.ThrowIfNull(mounts);

        StorageMountInfo? best = null;
        var bestLength = -1;
        var target = path.Value;

        foreach (var mount in mounts)
        {
            var mp = mount.MountPoint;
            var matches = mp == "/"
                || string.Equals(target, mp, StringComparison.Ordinal)
                || (target.Length > mp.Length && target.StartsWith(mp, StringComparison.Ordinal) && target[mp.Length] == '/');

            if (matches && mp.Length >= bestLength)
            {
                best = mount;
                bestLength = mp.Length;
            }
        }

        return best;
    }

    private static HashSet<string> ParseOptions(string rawOptions)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var token in rawOptions.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = token.IndexOf('=');
            var key = eq > 0 ? token[..eq] : token;
            if (key.Length > 0)
            {
                set.Add(key);
            }
        }

        return set;
    }

    internal static string UnescapeProcMountPath(string raw) =>
        raw.Replace(@"\040", " ", StringComparison.Ordinal)
            .Replace(@"\011", "\t", StringComparison.Ordinal)
            .Replace(@"\012", "\n", StringComparison.Ordinal)
            .Replace(@"\134", @"\", StringComparison.Ordinal);

    private static string NormalizeMountPoint(string raw)
    {
        if (raw == "/")
        {
            return "/";
        }

        var trimmed = raw.TrimEnd('/');
        return trimmed.Length == 0 ? "/" : trimmed;
    }
}
