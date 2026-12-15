using Avalonia.Markup.Xaml;

namespace DroidForge.Desktop.Localization;

/// <summary>
/// Avalonia XAML markup extension (<c>{loc:Localize Key}</c>) backed by <see cref="Strings.ResourceManager"/>
/// for AOT/compiled-binding compatible UI localization.
/// </summary>
public sealed class LocalizeExtension : MarkupExtension
{
    public LocalizeExtension()
    {
    }

    public LocalizeExtension(string key) => Key = key;

    [ConstructorArgument("key")]
    public string Key { get; set; } = string.Empty;

    public override object ProvideValue(IServiceProvider serviceProvider) =>
        string.IsNullOrWhiteSpace(Key) ? string.Empty : Strings.Get(Key);
}
