using System.Text.Json;
using DroidForge.Application.Services;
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

    public AppSettings? TryLoadSync()
    {
        var path = _settingsPathProvider();
        if (!File.Exists(path))
        {
            return new AppSettings();
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return JsonSerializer.Deserialize<AppSettings>(stream, SerializerOptions) ?? new AppSettings();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not parse settings file synchronously at {Path}; returning safe defaults.", path);
            return new AppSettings();
        }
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

    public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var path = _settingsPathProvider();
        return AtomicFileWriter.WriteWithStreamAsync(
            path,
            (stream, ct) => JsonSerializer.SerializeAsync(stream, settings, SerializerOptions, ct),
            overwrite: true,
            cancellationToken);
    }
}
