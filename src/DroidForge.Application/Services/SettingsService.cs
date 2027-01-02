using DroidForge.Application.Validators;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using Microsoft.Extensions.Logging;

namespace DroidForge.Application.Services;

public interface ISettingsService
{
    AppSettings Current { get; }

    event EventHandler<AppSettings>? SettingsChanged;

    Task InitializeAsync(CancellationToken cancellationToken = default);

    void InitializeSynchronously() { }

    Task<Result> UpdateAsync(AppSettings updated, CancellationToken cancellationToken = default);
}

public sealed class SettingsService(ISettingsStore store, ILogger<SettingsService> logger) : ISettingsService
{
    private AppSettings _current = new();

    public AppSettings Current => Volatile.Read(ref _current);

    public event EventHandler<AppSettings>? SettingsChanged;

    public void InitializeSynchronously()
    {
        var loaded = store.TryLoadSync();
        if (loaded is null)
        {
            return;
        }

        var normalized = SettingsValidator.Normalize(loaded);
        if (SettingsValidator.Validate(normalized).IsSuccess)
        {
            Volatile.Write(ref _current, normalized);
        }
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        var loaded = await store.LoadAsync(cancellationToken).ConfigureAwait(false);
        var normalized = SettingsValidator.Normalize(loaded);
        var validation = SettingsValidator.Validate(normalized);
        if (!validation.IsSuccess)
        {
            logger.LogWarning("Persisted settings were invalid ({Error}); falling back to safe defaults.", validation.Error);
            normalized = new AppSettings();
        }

        Volatile.Write(ref _current, normalized);
    }

    public async Task<Result> UpdateAsync(AppSettings updated, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(updated);

        var normalized = SettingsValidator.Normalize(updated);
        var validation = SettingsValidator.Validate(normalized);
        if (!validation.IsSuccess)
        {
            return validation;
        }

        try
        {
            await store.SaveAsync(normalized, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to persist application settings.");
            return Result.Failure(ErrorCode.StorageError, "Failed to save settings to disk.", ex.Message);
        }

        Volatile.Write(ref _current, normalized);
        SettingsChanged?.Invoke(this, normalized);
        logger.LogInformation("Application settings updated and persisted.");
        return Result.Success();
    }
}
