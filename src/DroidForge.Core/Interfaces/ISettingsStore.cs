using DroidForge.Core.Models;

namespace DroidForge.Core.Interfaces;

/// <summary>Loads and saves <see cref="AppSettings"/>.</summary>
public interface ISettingsStore
{
    /// <summary>Loads settings. Returns defaults when no file exists or the file is unreadable.</summary>
    Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default);

    /// <summary>Optional synchronous read for pre-window startup hydration; null falls back to defaults.</summary>
    AppSettings? TryLoadSync() => null;

    Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default);
}
