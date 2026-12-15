using System.Globalization;
using System.Resources;

namespace DroidForge.Desktop.Localization;

/// <summary>
/// Cross-platform strongly-typed wrapper over <c>Resources/Strings.resx</c> and satellite
/// <c>Strings.&lt;culture&gt;.resx</c> assemblies for UI localization.
/// </summary>
public static class Strings
{
    public static ResourceManager ResourceManager { get; } =
        new("DroidForge.Desktop.Resources.Strings", typeof(Strings).Assembly);

    /// <summary>Optional explicit UI culture override; null uses <see cref="CultureInfo.CurrentUICulture"/>.</summary>
    public static CultureInfo? Culture { get; set; }

    public static string AppTitle => Get(nameof(AppTitle));

    public static string AppTagline => Get(nameof(AppTagline));

    public static string ModeNormal => Get(nameof(ModeNormal));

    public static string ModeAdvanced => Get(nameof(ModeAdvanced));

    public static string ActionSave => Get(nameof(ActionSave));

    public static string ActionCancel => Get(nameof(ActionCancel));

    public static string ActionClear => Get(nameof(ActionClear));

    public static string ActionResetDefaults => Get(nameof(ActionResetDefaults));

    public static string SettingsPlatformToolsTitle => Get(nameof(SettingsPlatformToolsTitle));

    public static string SettingsPreferencesTitle => Get(nameof(SettingsPreferencesTitle));

    public static string SettingsAppearanceTheme => Get(nameof(SettingsAppearanceTheme));

    public static string SettingsAppearanceThemeHint => Get(nameof(SettingsAppearanceThemeHint));

    public static string SettingsDataRetentionTitle => Get(nameof(SettingsDataRetentionTitle));

    public static string SettingsCompanionTitle => Get(nameof(SettingsCompanionTitle));

    public static string SettingsStorageTitle => Get(nameof(SettingsStorageTitle));

    public static string SettingsAboutTitle => Get(nameof(SettingsAboutTitle));

    public static void ApplyLanguage(string? languageCode)
    {
        if (string.IsNullOrWhiteSpace(languageCode))
        {
            Culture = null;
            return;
        }

        try
        {
            Culture = CultureInfo.GetCultureInfo(languageCode.Trim());
        }
        catch (CultureNotFoundException)
        {
            Culture = null;
        }
    }

    public static string Get(string key, CultureInfo? culture = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return ResourceManager.GetString(key, culture ?? Culture ?? CultureInfo.CurrentUICulture) ?? key;
    }
}
