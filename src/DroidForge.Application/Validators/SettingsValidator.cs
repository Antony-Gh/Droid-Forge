using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using DroidForge.Core.Results;

namespace DroidForge.Application.Validators;

/// <summary>Validates <see cref="AppSettings"/> values before they are persisted or applied.</summary>
public static class SettingsValidator
{
    public static Result Validate(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (settings.AutoRefreshIntervalSeconds is < 2 or > 300)
        {
            return Result.Failure(
                ErrorCode.ValidationFailed,
                "Auto-refresh interval must be between 2 and 300 seconds.");
        }

        if (settings.CommandTimeoutSeconds is < 3 or > 300)
        {
            return Result.Failure(
                ErrorCode.ValidationFailed,
                "Command timeout must be between 3 and 300 seconds.");
        }

        if (settings.LogRetentionDays is < 1 or > 365)
        {
            return Result.Failure(
                ErrorCode.ValidationFailed,
                "Log retention must be between 1 and 365 days.");
        }

        if (settings.HistoryRetentionDays is < 1 or > 3650)
        {
            return Result.Failure(
                ErrorCode.ValidationFailed,
                "Operation history retention must be between 1 and 3650 days.");
        }

        if (!Enum.IsDefined(settings.ThemeMode))
        {
            return Result.Failure(
                ErrorCode.ValidationFailed,
                "Theme mode must be Dark, Light, or System.");
        }

        if (!string.IsNullOrWhiteSpace(settings.AdbPathOverride) && !IsAbsolutePath(settings.AdbPathOverride))
        {
            return Result.Failure(
                ErrorCode.ValidationFailed,
                "ADB path override must be an absolute path to the adb executable.");
        }

        if (!string.IsNullOrWhiteSpace(settings.FastbootPathOverride) && !IsAbsolutePath(settings.FastbootPathOverride))
        {
            return Result.Failure(
                ErrorCode.ValidationFailed,
                "Fastboot path override must be an absolute path to the fastboot executable.");
        }

        if (!string.IsNullOrWhiteSpace(settings.ScrcpyPathOverride) && !IsAbsolutePath(settings.ScrcpyPathOverride))
        {
            return Result.Failure(
                ErrorCode.ValidationFailed,
                "scrcpy path override must be an absolute path to the scrcpy executable.");
        }

        return Result.Success();
    }

    public static AppSettings Normalize(AppSettings settings) => settings with
    {
        SchemaVersion = AppSettings.CurrentSchemaVersion,
        ThemeMode = Enum.IsDefined(settings.ThemeMode) ? settings.ThemeMode : AppThemeMode.Dark,
        AdbPathOverride = string.IsNullOrWhiteSpace(settings.AdbPathOverride) ? null : settings.AdbPathOverride.Trim(),
        FastbootPathOverride = string.IsNullOrWhiteSpace(settings.FastbootPathOverride) ? null : settings.FastbootPathOverride.Trim(),
        ScrcpyPathOverride = string.IsNullOrWhiteSpace(settings.ScrcpyPathOverride) ? null : settings.ScrcpyPathOverride.Trim(),
    };

    private static bool IsAbsolutePath(string path) =>
        path.IndexOfAny(Path.GetInvalidPathChars()) < 0 && Path.IsPathFullyQualified(path.Trim());
}
