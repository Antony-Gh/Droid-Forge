using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DroidForge.Application.UseCases;
using DroidForge.Application.Validators;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;

namespace DroidForge.Application.Services;

public interface IWorkstationPresetService
{
    WorkstationPresetDocument CreateFromCurrentSettings(
        string name,
        string? description = null,
        DeviceOnboardingRecipe? onboardingRecipe = null);

    string Serialize(WorkstationPresetDocument document);

    Result<WorkstationPresetDocument> ParseAndValidate(string json);

    Task<Result<string>> ExportToFileAsync(
        string filePath,
        WorkstationPresetDocument document,
        CancellationToken cancellationToken = default);

    Task<Result<WorkstationPresetDocument>> ImportFromFileAsync(
        string filePath,
        CancellationToken cancellationToken = default);

    Task<Result<WorkstationPresetApplyResult>> ApplyAsync(
        WorkstationPresetDocument document,
        bool applySettings = true,
        string? targetDeviceSerial = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Manages declarative allowlisted workstation preset export, validation, and application
/// reusing <see cref="SettingsValidator"/>, <see cref="ISettingsService"/>, and <see cref="IDeviceMaintenanceService"/>.
/// </summary>
public sealed class WorkstationPresetService(
    ISettingsService settingsService,
    IDeviceMaintenanceService maintenanceService,
    TimeProvider timeProvider) : IWorkstationPresetService
{
    public const int MaxPresetFileBytes = 256 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly JsonSerializerOptions ReadJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = false,
        ReadCommentHandling = JsonCommentHandling.Disallow,
    };

    public WorkstationPresetDocument CreateFromCurrentSettings(
        string name,
        string? description = null,
        DeviceOnboardingRecipe? onboardingRecipe = null)
    {
        var current = settingsService.Current;
        var cleanName = string.IsNullOrWhiteSpace(name) ? "DroidForge Workstation Preset" : name.Trim();
        return new WorkstationPresetDocument
        {
            SchemaVersion = WorkstationPresetDocument.CurrentSchemaVersion,
            Name = cleanName.Length > 100 ? cleanName[..100] : cleanName,
            Description = (description ?? string.Empty).Trim(),
            ExportedAtUtc = timeProvider.GetUtcNow(),
            Settings = new WorkstationSettingsPreset
            {
                AutoRefreshEnabled = current.AutoRefreshEnabled,
                AutoRefreshIntervalSeconds = current.AutoRefreshIntervalSeconds,
                CommandTimeoutSeconds = current.CommandTimeoutSeconds,
                MaskSerialNumbers = current.MaskSerialNumbers,
                StartInAdvancedMode = current.StartInAdvancedMode,
                VerboseDiagnosticsLogging = current.VerboseDiagnosticsLogging,
                ThemeMode = current.ThemeMode,
                UiLanguageCode = current.UiLanguageCode,
                LogRetentionDays = current.LogRetentionDays,
                HistoryRetentionDays = current.HistoryRetentionDays,
                PortForwardPresets = [.. current.PortForwardPresets],
                LogcatFilterPresets = [.. current.LogcatFilterPresets],
            },
            DeviceOnboarding = onboardingRecipe,
        };
    }

    public string Serialize(WorkstationPresetDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return JsonSerializer.Serialize(document, JsonOptions);
    }

    public Result<WorkstationPresetDocument> ParseAndValidate(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Result<WorkstationPresetDocument>.Failure(ErrorCode.ValidationFailed, "Preset JSON is empty.");
        }

        if (Encoding.UTF8.GetByteCount(json) > MaxPresetFileBytes)
        {
            return Result<WorkstationPresetDocument>.Failure(
                ErrorCode.ValidationFailed,
                $"Preset JSON exceeds {MaxPresetFileBytes / 1024} KB safety limit.");
        }

        WorkstationPresetDocument? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<WorkstationPresetDocument>(json, ReadJsonOptions);
        }
        catch (JsonException ex)
        {
            return Result<WorkstationPresetDocument>.Failure(ErrorCode.ValidationFailed, $"Malformed preset JSON: {ex.Message}");
        }

        if (parsed is null)
        {
            return Result<WorkstationPresetDocument>.Failure(ErrorCode.ValidationFailed, "Preset JSON deserialized to null.");
        }

        return ValidateDocument(parsed);
    }

    public async Task<Result<string>> ExportToFileAsync(
        string filePath,
        WorkstationPresetDocument document,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!TryValidatePresetPath(filePath, out var validatedPath, out var pathError) || string.IsNullOrWhiteSpace(validatedPath))
        {
            return Result<string>.Failure(ErrorCode.ValidationFailed, pathError ?? "Invalid preset export path.");
        }

        var check = ValidateDocument(document);
        if (!check.IsSuccess)
        {
            return Result<string>.Failure(check.Error);
        }

        try
        {
            var parent = Path.GetDirectoryName(validatedPath);
            if (!string.IsNullOrWhiteSpace(parent))
            {
                Directory.CreateDirectory(parent);
            }

            var json = Serialize(check.Value);
            await File.WriteAllTextAsync(validatedPath, json, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            return Result<string>.Success(validatedPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return Result<string>.Failure(ErrorCode.StorageError, $"Failed to write preset file: {ex.Message}");
        }
    }

    public async Task<Result<WorkstationPresetDocument>> ImportFromFileAsync(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        if (!TryValidatePresetPath(filePath, out var validatedPath, out var pathError) || string.IsNullOrWhiteSpace(validatedPath))
        {
            return Result<WorkstationPresetDocument>.Failure(ErrorCode.ValidationFailed, pathError ?? "Invalid preset import path.");
        }

        if (!File.Exists(validatedPath))
        {
            return Result<WorkstationPresetDocument>.Failure(ErrorCode.ValidationFailed, $"Preset file not found: {validatedPath}");
        }

        var info = new FileInfo(validatedPath);
        if (info.Length > MaxPresetFileBytes)
        {
            return Result<WorkstationPresetDocument>.Failure(
                ErrorCode.ValidationFailed,
                $"Preset file exceeds {MaxPresetFileBytes / 1024} KB safety limit.");
        }

        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            return Result<WorkstationPresetDocument>.Failure(
                ErrorCode.ValidationFailed,
                "Refusing to import preset from a symbolic link / reparse point.");
        }

        try
        {
            var json = await File.ReadAllTextAsync(validatedPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            return ParseAndValidate(json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return Result<WorkstationPresetDocument>.Failure(ErrorCode.StorageError, $"Failed to read preset file: {ex.Message}");
        }
    }

    public async Task<Result<WorkstationPresetApplyResult>> ApplyAsync(
        WorkstationPresetDocument document,
        bool applySettings = true,
        string? targetDeviceSerial = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        var check = ValidateDocument(document);
        if (!check.IsSuccess)
        {
            return Result<WorkstationPresetApplyResult>.Failure(check.Error);
        }

        var validDoc = check.Value;
        var settingsUpdated = false;
        if (applySettings && validDoc.Settings is { } s)
        {
            // Strictly preserve existing local tool binary overrides and pinned Companion signer identity.
            var merged = settingsService.Current with
            {
                AutoRefreshEnabled = s.AutoRefreshEnabled,
                AutoRefreshIntervalSeconds = s.AutoRefreshIntervalSeconds,
                CommandTimeoutSeconds = s.CommandTimeoutSeconds,
                MaskSerialNumbers = s.MaskSerialNumbers,
                StartInAdvancedMode = s.StartInAdvancedMode,
                VerboseDiagnosticsLogging = s.VerboseDiagnosticsLogging,
                ThemeMode = s.ThemeMode,
                UiLanguageCode = s.UiLanguageCode,
                LogRetentionDays = s.LogRetentionDays,
                HistoryRetentionDays = s.HistoryRetentionDays,
                PortForwardPresets = [.. (s.PortForwardPresets ?? [])],
                LogcatFilterPresets = [.. (s.LogcatFilterPresets ?? [])],
            };

            var updateRes = await settingsService.UpdateAsync(merged, cancellationToken).ConfigureAwait(false);
            if (!updateRes.IsSuccess)
            {
                return Result<WorkstationPresetApplyResult>.Failure(updateRes.Error);
            }

            settingsUpdated = true;
        }

        var togglesApplied = 0;
        if (!string.IsNullOrWhiteSpace(targetDeviceSerial) && validDoc.DeviceOnboarding is { } recipe)
        {
            if (recipe.StayAwakeOnUsb is { } stayAwake)
            {
                var (_, res) = await maintenanceService.SetStayAwakeAsync(targetDeviceSerial, stayAwake, cancellationToken).ConfigureAwait(false);
                if (!res.IsSuccess)
                {
                    return Result<WorkstationPresetApplyResult>.Failure(res.Error);
                }

                togglesApplied++;
            }

            if (recipe.AnimationScale is { } animScale)
            {
                var (_, res) = await maintenanceService.SetAnimationScaleAsync(targetDeviceSerial, animScale, cancellationToken).ConfigureAwait(false);
                if (!res.IsSuccess)
                {
                    return Result<WorkstationPresetApplyResult>.Failure(res.Error);
                }

                togglesApplied++;
            }

            if (recipe.ShowLayoutBounds is { } showBounds)
            {
                var (_, res) = await maintenanceService.SetLayoutBoundsAsync(targetDeviceSerial, showBounds, cancellationToken).ConfigureAwait(false);
                if (!res.IsSuccess)
                {
                    return Result<WorkstationPresetApplyResult>.Failure(res.Error);
                }

                togglesApplied++;
            }
        }

        var summary = $"Applied preset '{validDoc.Name}' (Settings={(settingsUpdated ? "updated" : "skipped")}, DeviceToggles={togglesApplied}).";
        return Result<WorkstationPresetApplyResult>.Success(new WorkstationPresetApplyResult(settingsUpdated, togglesApplied, summary));
    }

    private Result<WorkstationPresetDocument> ValidateDocument(WorkstationPresetDocument doc)
    {
        if (doc.SchemaVersion != WorkstationPresetDocument.CurrentSchemaVersion)
        {
            return Result<WorkstationPresetDocument>.Failure(
                ErrorCode.ValidationFailed,
                $"Unsupported preset schemaVersion {doc.SchemaVersion}; expected {WorkstationPresetDocument.CurrentSchemaVersion}.");
        }

        var cleanName = (doc.Name ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(cleanName) || cleanName.Length > 100)
        {
            return Result<WorkstationPresetDocument>.Failure(
                ErrorCode.ValidationFailed,
                "Preset name must be between 1 and 100 characters.");
        }

        if ((doc.Description ?? string.Empty).Length > 500)
        {
            return Result<WorkstationPresetDocument>.Failure(
                ErrorCode.ValidationFailed,
                "Preset description must be 500 characters or fewer.");
        }

        if (doc.Settings is null && doc.DeviceOnboarding is null)
        {
            return Result<WorkstationPresetDocument>.Failure(
                ErrorCode.ValidationFailed,
                "Preset must specify settings, deviceOnboarding, or both.");
        }

        if (doc.Settings is { } s)
        {
            var probeSettings = settingsService.Current with
            {
                AutoRefreshEnabled = s.AutoRefreshEnabled,
                AutoRefreshIntervalSeconds = s.AutoRefreshIntervalSeconds,
                CommandTimeoutSeconds = s.CommandTimeoutSeconds,
                MaskSerialNumbers = s.MaskSerialNumbers,
                StartInAdvancedMode = s.StartInAdvancedMode,
                VerboseDiagnosticsLogging = s.VerboseDiagnosticsLogging,
                ThemeMode = s.ThemeMode,
                UiLanguageCode = s.UiLanguageCode,
                LogRetentionDays = s.LogRetentionDays,
                HistoryRetentionDays = s.HistoryRetentionDays,
                PortForwardPresets = [.. (s.PortForwardPresets ?? [])],
                LogcatFilterPresets = [.. (s.LogcatFilterPresets ?? [])],
            };

            var settingsCheck = SettingsValidator.Validate(probeSettings);
            if (!settingsCheck.IsSuccess)
            {
                return Result<WorkstationPresetDocument>.Failure(settingsCheck.Error);
            }
        }

        if (doc.DeviceOnboarding is { AnimationScale: { } scale } && !Enum.IsDefined(scale))
        {
            return Result<WorkstationPresetDocument>.Failure(
                ErrorCode.ValidationFailed,
                "Device onboarding recipe specifies an unsupported animation scale.");
        }

        return Result<WorkstationPresetDocument>.Success(doc with
        {
            Name = cleanName,
            Description = (doc.Description ?? string.Empty).Trim(),
        });
    }

    private static bool TryValidatePresetPath(string? rawPath, out string? validatedPath, out string? error)
    {
        validatedPath = null;
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            error = "Preset file path is required.";
            return false;
        }

        try
        {
            var trimmed = rawPath.Trim();
            if (trimmed.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            {
                error = "Preset path contains invalid path characters.";
                return false;
            }

            var full = Path.GetFullPath(trimmed);
            var dir = Path.GetDirectoryName(full);
            var file = Path.GetFileName(full);
            if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrWhiteSpace(file))
            {
                error = "Preset path must specify both directory and filename.";
                return false;
            }

            validatedPath = full;
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"Invalid preset path: {ex.Message}";
            return false;
        }
    }
}
