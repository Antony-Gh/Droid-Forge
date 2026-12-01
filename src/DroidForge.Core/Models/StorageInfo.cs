namespace DroidForge.Core.Models;

/// <summary>Partition / user storage summary parsed from <c>df -k</c>.</summary>
public sealed record StorageInfo
{
    public required string MountPoint { get; init; }

    public string? Filesystem { get; init; }

    public required long TotalBytes { get; init; }

    public required long UsedBytes { get; init; }

    public required long AvailableBytes { get; init; }

    public double? UsedPercent =>
        TotalBytes > 0 && UsedBytes >= 0
            ? Math.Round(UsedBytes * 100.0 / TotalBytes, 1)
            : null;
}
