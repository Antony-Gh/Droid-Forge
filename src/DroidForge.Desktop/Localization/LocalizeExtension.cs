using Avalonia.Data;
using Avalonia.Markup.Xaml;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Markup.Xaml.MarkupExtensions.CompiledBindings;

namespace DroidForge.Desktop.Localization;

/// <summary>
/// Avalonia XAML markup extension (<c>{loc:Localize Key}</c>) returning a zero-reflection
/// reactive <see cref="IBinding"/> backed by <see cref="LocalizationService.Instance"/>
/// for AOT/compiled-binding compatible live UI localization.
/// </summary>
public sealed class LocalizeExtension : MarkupExtension
{
    private static readonly CompiledBindingPath StreamObservablePath =
        new CompiledBindingPathBuilder().StreamObservable<string>().Build();

    public LocalizeExtension()
    {
    }

    public LocalizeExtension(string key) => Key = key;

    [ConstructorArgument("key")]
    public string Key { get; set; } = string.Empty;

    public override IBinding ProvideValue(IServiceProvider serviceProvider) =>
        new CompiledBindingExtension(StreamObservablePath)
        {
            Source = new LocalizedStringObservable(Key),
            Mode = BindingMode.OneWay,
        };

    private sealed class LocalizedStringObservable(string key) : IObservable<string>
    {
        public IDisposable Subscribe(IObserver<string> observer)
        {
            ArgumentNullException.ThrowIfNull(observer);
            return new Subscription(observer, key);
        }

        private sealed class Subscription : IDisposable
        {
            private readonly string _key;
            private IObserver<string>? _observer;

            public Subscription(IObserver<string> observer, string key)
            {
                _key = key;
                _observer = observer;
                LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
                observer.OnNext(ResolveValue());
            }

            private string ResolveValue() =>
                string.IsNullOrWhiteSpace(_key) ? string.Empty : Strings.Get(_key);

            private void OnLanguageChanged(object? sender, EventArgs e)
            {
                var observer = Volatile.Read(ref _observer);
                observer?.OnNext(ResolveValue());
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _observer, null) is not null)
                {
                    LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
                }
            }
        }
    }
}
