using System.Collections.Concurrent;
using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace DroidForge.Desktop.Converters;

/// <summary>
/// Lazily parses and caches SVG path-data strings into Avalonia <see cref="Geometry"/> instances
/// on the UI thread, keeping ViewModels completely decoupled from Avalonia's rendering platform.
/// </summary>
public sealed class PathDataToGeometryConverter : IValueConverter
{
    private static readonly ConcurrentDictionary<string, Geometry> Cache = new(StringComparer.Ordinal);

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string pathData || string.IsNullOrWhiteSpace(pathData))
        {
            return null;
        }

        return Cache.GetOrAdd(pathData, static data => StreamGeometry.Parse(data));
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
