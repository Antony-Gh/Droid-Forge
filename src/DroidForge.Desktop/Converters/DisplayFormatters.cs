using System.Globalization;

namespace DroidForge.Desktop.Converters;

/// <summary>Formatting helpers for human-readable byte counts, durations, and timestamps.</summary>
public static class DisplayFormatters
{
    public static string FormatBytes(long bytes)
    {
        if (bytes < 0)
        {
            return "Unavailable";
        }

        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unitIdx = 0;
        while (value >= 1024.0 && unitIdx < units.Length - 1)
        {
            value /= 1024.0;
            unitIdx++;
        }

        return unitIdx == 0
            ? string.Create(CultureInfo.InvariantCulture, $"{bytes} B")
            : string.Create(CultureInfo.InvariantCulture, $"{value:0.0} {units[unitIdx]}");
    }

    public static string FormatDuration(TimeSpan? duration)
    {
        if (duration is null)
        {
            return "Unavailable";
        }

        var d = duration.Value;
        if (d.TotalDays >= 1)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{(int)d.TotalDays}d {d.Hours}h {d.Minutes}m");
        }

        if (d.TotalHours >= 1)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{(int)d.TotalHours}h {d.Minutes}m");
        }

        if (d.TotalMinutes >= 1)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{(int)d.TotalMinutes}m {d.Seconds}s");
        }

        if (d.TotalSeconds >= 1)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{d.TotalSeconds:0.0}s");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{Math.Max(1, (int)d.TotalMilliseconds)} ms");
    }

    public static string FormatTimestamp(DateTimeOffset? timestamp) =>
        timestamp is null
            ? "Never"
            : timestamp.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    public static string OrUnavailable(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "Unavailable" : value;
}
