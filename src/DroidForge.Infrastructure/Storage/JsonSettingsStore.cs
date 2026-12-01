using System.Text.Json;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Platform.Abstractions;
using Microsoft.Extensions.Logging;

namespace DroidForge.Infrastructure.Storage;

/// <summary>Persists <see cref="AppSettings"/> atomically as JSON in the effective runtime data directory.</summary>
public sealed class JsonSettingsStore : ISettingsStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly Func<string> _settingsPathProvider;
    private readonly ILogger<JsonSettingsStore> _logger;

    public JsonSettingsStore(IRuntimeStoragePaths runtimeStoragePaths, ILogger<JsonSettingsStore> logger)
    {
        ArgumentNullException.ThrowIfNull(runtimeStoragePaths);
        _settingsPathProvider = () => runtimeStoragePaths.EffectiveSettingsPath;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public JsonSettingsStore(IPlatformService platformService, ILogger<JsonSettingsStore> logger)
    {
        ArgumentNullException.ThrowIfNull(platformService);
        _settingsPathProvider = () => platformService.SettingsPath;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public JsonSettingsStore(string settingsPath, ILogger<JsonSettingsStore> logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(settingsPath);
        _settingsPathProvider = () => settingsPath;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        var path = _settingsPathProvider();
        if (!File.Exists(path))
        {
            return new AppSettings();
        }

        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var settings = await JsonSerializer.DeserializeAsync<AppSettings>(stream, SerializerOptions, cancellationToken)
                .ConfigureAwait(false);
            return settings ?? new AppSettings();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not parse settings file at {Path}; returning safe defaults.", path);
            return new AppSettings();
        }
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var path = _settingsPathProvider();
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tempPath = path + ".tmp";
        await using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            await JsonSerializer.SerializeAsync(stream, settings, SerializerOptions, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        File.Move(tempPath, path, overwrite: true);
    }
}
