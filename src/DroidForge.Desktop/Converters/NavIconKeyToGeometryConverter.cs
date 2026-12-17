using System.Globalization;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace DroidForge.Desktop.Converters;

/// <summary>
/// Maps module navigation <c>IconKey</c> identifiers to theme-independent <see cref="Geometry"/>
/// resources registered in <c>FileManagerIcons.axaml</c>.
/// </summary>
public sealed class NavIconKeyToGeometryConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string iconKey || string.IsNullOrWhiteSpace(iconKey))
        {
            return null;
        }

        var resourceKey = ResolveResourceKey(iconKey);
        if (resourceKey is null)
        {
            return null;
        }

        return Avalonia.Application.Current?.TryFindResource(resourceKey, null, out var res) == true
            ? res as Geometry
            : null;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    private static string? ResolveResourceKey(string iconKey) => iconKey switch
    {
        "Dashboard" => "IconNavDashboard",
        "Devices" => "IconNavDevices",
        "Connection" => "IconNavConnection",
        "Files" => "IconNavFiles",
        "Apps" => "IconNavApps",
        "Backup" => "IconNavBackup",
        "Repair" => "IconNavRepair",
        "Firmware" => "IconNavFirmware",
        "Recovery" => "IconNavRecovery",
        "Unlock" => "IconNavUnlock",
        "History" => "IconNavHistory",
        "Settings" => "IconNavSettings",
        _ => null,
    };
}
