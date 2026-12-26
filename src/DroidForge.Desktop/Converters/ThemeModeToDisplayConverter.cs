using System.Globalization;
using Avalonia.Data.Converters;
using DroidForge.Core.Enums;
using DroidForge.Desktop.Localization;

namespace DroidForge.Desktop.Converters;

/// <summary>
/// Maps <see cref="AppThemeMode"/> enum values to localized UI labels for the Settings selector.
/// </summary>
public sealed class ThemeModeToDisplayConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not AppThemeMode mode)
        {
            return value?.ToString();
        }

        return mode switch
        {
            AppThemeMode.Dark => Strings.ThemeModeDark,
            AppThemeMode.Light => Strings.ThemeModeLight,
            AppThemeMode.System => Strings.ThemeModeSystem,
            _ => mode.ToString(),
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
