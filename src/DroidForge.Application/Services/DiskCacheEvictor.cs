namespace DroidForge.Application.Services;

/// <summary>
/// Enforces a bounded on-disk cache budget using least-recently-used file eviction
/// (based on last-access/last-write UTC timestamps) while skipping active <c>.part</c> files.
/// </summary>
internal static class DiskCacheEvictor
{
    public static void TouchLastAccessQuietly(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
            {
                File.SetLastAccessTimeUtc(filePath, DateTime.UtcNow);
            }
        }
        catch
        {
        }
    }

    public static void EnforceMaxSize(string cacheDirectory, long maxBytes, string? keepFilePath = null)
    {
        if (maxBytes <= 0 || string.IsNullOrWhiteSpace(cacheDirectory) || !Directory.Exists(cacheDirectory))
        {
            return;
        }

        try
        {
            var keepFull = string.IsNullOrWhiteSpace(keepFilePath) ? null : Path.GetFullPath(keepFilePath);
            var files = new List<(string FullPath, long Length, DateTime LastTouchedUtc)>();
            long totalBytes = 0;

            foreach (var file in Directory.EnumerateFiles(cacheDirectory, "*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    var info = new FileInfo(file);
                    if (!info.Exists)
                    {
                        continue;
                    }

                    var len = Math.Max(0, info.Length);
                    totalBytes += len;
                    var touched = info.LastAccessTimeUtc > info.LastWriteTimeUtc
                        ? info.LastAccessTimeUtc
                        : info.LastWriteTimeUtc;
                    files.Add((info.FullName, len, touched));
                }
                catch
                {
                }
            }

            if (totalBytes <= maxBytes)
            {
                return;
            }

            // Evict oldest files first until total size drops to <= 85% of budget (avoids thrashing on every single write).
            var targetBytes = (long)(maxBytes * 0.85);
            foreach (var entry in files.OrderBy(f => f.LastTouchedUtc))
            {
                if (totalBytes <= targetBytes)
                {
                    break;
                }

                if (keepFull is not null && string.Equals(entry.FullPath, keepFull, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    File.Delete(entry.FullPath);
                    totalBytes -= entry.Length;
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
    }
}
