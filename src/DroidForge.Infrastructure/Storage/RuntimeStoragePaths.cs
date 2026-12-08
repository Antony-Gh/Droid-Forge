using DroidForge.Platform.Abstractions;

namespace DroidForge.Infrastructure.Storage;

/// <summary>
/// Provides the effective runtime paths for database and settings storage, allowing safe fallback
/// to a legacy DroidLab directory if automated copy-migration fails.
/// </summary>
public interface IRuntimeStoragePaths
{
    string EffectiveDataDirectory { get; }

    string EffectiveDatabasePath { get; }

    string EffectiveSettingsPath { get; }

    string EffectiveLogDirectory { get; }

    bool UsingLegacyFallback { get; }

    event EventHandler? PathsChanged
    {
        add { }
        remove { }
    }

    void UseLegacyPaths(string legacyDataDirectory, string legacyDatabasePath, string legacySettingsPath);
}

public sealed class RuntimeStoragePaths(IPlatformService platformService) : IRuntimeStoragePaths
{
    private readonly Lock _sync = new();
    private string? _overrideDataDir;
    private string? _overrideDbPath;
    private string? _overrideSettingsPath;

    public event EventHandler? PathsChanged;

    public string EffectiveDataDirectory
    {
        get
        {
            lock (_sync)
            {
                return _overrideDataDir ?? platformService.ApplicationDataDirectory;
            }
        }
    }

    public string EffectiveDatabasePath
    {
        get
        {
            lock (_sync)
            {
                return _overrideDbPath ?? platformService.DatabasePath;
            }
        }
    }

    public string EffectiveSettingsPath
    {
        get
        {
            lock (_sync)
            {
                return _overrideSettingsPath ?? platformService.SettingsPath;
            }
        }
    }

    public string EffectiveLogDirectory
    {
        get
        {
            lock (_sync)
            {
                return _overrideDataDir is not null
                    ? Path.Combine(_overrideDataDir, "logs")
                    : platformService.LogDirectory;
            }
        }
    }

    public bool UsingLegacyFallback
    {
        get
        {
            lock (_sync)
            {
                return _overrideDataDir is not null;
            }
        }
    }

    public void UseLegacyPaths(string legacyDataDirectory, string legacyDatabasePath, string legacySettingsPath)
    {
        lock (_sync)
        {
            _overrideDataDir = legacyDataDirectory;
            _overrideDbPath = legacyDatabasePath;
            _overrideSettingsPath = legacySettingsPath;
        }

        PathsChanged?.Invoke(this, EventArgs.Empty);
    }
}
