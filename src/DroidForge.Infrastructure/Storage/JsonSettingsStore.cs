using System.Text.Json;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Platform.Abstractions;
using Microsoft.Extensions.Logging;

namespace DroidForge.Infrastructure.Storage;

/// <summary>Persists <see cref="AppSettings"/> atomically as JSON in the platform data directory.</summary>
public sealed class JsonSettingsStore : ISettingsStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly string _settingsPath;
    private readonly ILogger<JsonSettingsStore> _logger;

    public JsonSettingsStore(IPlatformService platformService, ILogger<JsonSettingsStore> logger)
        : this((platformService ?? throw new ArgumentNullException(nameof(platformService))).SettingsPath, logger)
    {
    }

    public JsonSettingsStore(string settingsPath, ILogger<JsonSettingsStore> logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(settingsPath);
        _settingsPath = settingsPath;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_settingsPath))
        {
            return new AppSettings();
        }

        try
        {
            await using var stream = new FileStream(_settingsPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var settings = await JsonSerializer.DeserializeAsync<AppSettings>(stream, SerializerOptions, cancellationToken)
                .ConfigureAwait(false);
            return settings ?? new AppSettings();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not parse settings file at {Path}; returning safe defaults.", _settingsPath);
            return new AppSettings();
        }
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var dir = Path.GetDirectoryName(_settingsPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tempPath = _settingsPath + ".tmp";
        await using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            await JsonSerializer.SerializeAsync(stream, settings, SerializerOptions, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        File.Move(tempPath, _settingsPath, overwrite: true);
    }
}
