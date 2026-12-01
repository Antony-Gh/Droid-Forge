using DroidForge.Core.Models;

namespace DroidForge.Core.ValueObjects;

/// <summary>
/// Single source of truth for Android storage path classification, protected system hierarchies,
/// mount matching, and filesystem limits shared across File Manager browsing/mutations and Transfer Queue.
/// </summary>
public static class AndroidStoragePolicy
{
    /// <summary>Maximum single-file size on FAT32/vfat volumes (4 GiB - 1 byte).</summary>
    public const long Fat32MaxFileBytes = 4_294_967_295L;

    /// <summary>Finds the deepest mount entry covering <paramref name="path"/> on exact path-segment boundaries.</summary>
    public static StorageMountInfo? FindMountForPath(IReadOnlyList<StorageMountInfo> mounts, RemotePath path)
    {
        StorageMountInfo? best = null;
        var bestLen = -1;
        var target = path.Value;

        foreach (var mount in mounts)
        {
            var mp = mount.MountPoint;
            var matches = mp == "/"
                || string.Equals(target, mp, StringComparison.Ordinal)
                || (target.Length > mp.Length && target.StartsWith(mp, StringComparison.Ordinal) && target[mp.Length] == '/');
            if (matches && mp.Length >= bestLen)
            {
                best = mount;
                bestLen = mp.Length;
            }
        }

        return best;
    }

    public static bool IsKnownSharedStoragePath(RemotePath path) =>
        string.Equals(path.Value, "/storage/emulated/0", StringComparison.Ordinal)
        || path.Value.StartsWith("/storage/emulated/0/", StringComparison.Ordinal)
        || string.Equals(path.Value, "/sdcard", StringComparison.Ordinal)
        || path.Value.StartsWith("/sdcard/", StringComparison.Ordinal);

    public static bool IsScopedStoragePath(RemotePath path) =>
        path.Value.StartsWith("/storage/emulated/0/Android/data", StringComparison.OrdinalIgnoreCase)
        || path.Value.StartsWith("/storage/emulated/0/Android/obb", StringComparison.OrdinalIgnoreCase)
        || path.Value.StartsWith("/sdcard/Android/data", StringComparison.OrdinalIgnoreCase)
        || path.Value.StartsWith("/sdcard/Android/obb", StringComparison.OrdinalIgnoreCase)
        || IsAppSandboxRestricted(path);

    public static bool IsAppSandboxRestricted(RemotePath path) =>
        string.Equals(path.Value, "/data/data", StringComparison.Ordinal)
        || path.Value.StartsWith("/data/data/", StringComparison.Ordinal)
        || string.Equals(path.Value, "/data/user", StringComparison.Ordinal)
        || path.Value.StartsWith("/data/user/", StringComparison.Ordinal);

    public static bool IsSystemReadOnlyHierarchy(RemotePath path) =>
        string.Equals(path.Value, "/system", StringComparison.Ordinal)
        || path.Value.StartsWith("/system/", StringComparison.Ordinal)
        || string.Equals(path.Value, "/vendor", StringComparison.Ordinal)
        || path.Value.StartsWith("/vendor/", StringComparison.Ordinal)
        || string.Equals(path.Value, "/product", StringComparison.Ordinal)
        || path.Value.StartsWith("/product/", StringComparison.Ordinal)
        || string.Equals(path.Value, "/system_ext", StringComparison.Ordinal)
        || path.Value.StartsWith("/system_ext/", StringComparison.Ordinal)
        || string.Equals(path.Value, "/apex", StringComparison.Ordinal)
        || path.Value.StartsWith("/apex/", StringComparison.Ordinal);
}
