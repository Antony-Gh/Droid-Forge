using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;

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

        var lang = (settings.UiLanguageCode ?? string.Empty).Trim().ToLowerInvariant();
        if (lang is not ("" or "en" or "es" or "fr" or "de" or "ar"))
        {
            return Result.Failure(
                ErrorCode.ValidationFailed,
                "UI language code must be system default (empty) or one of: en, es, fr, de, ar.");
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

        if (!string.IsNullOrWhiteSpace(settings.HeimdallPathOverride) && !IsAbsolutePath(settings.HeimdallPathOverride))
        {
            return Result.Failure(
                ErrorCode.ValidationFailed,
                "Heimdall path override must be an absolute path to the heimdall executable.");
        }

        if (settings.CompanionProfile is { } cp && !string.IsNullOrWhiteSpace(cp.PackageName))
        {
            if (!AndroidPackageName.TryCreate(cp.PackageName.Trim(), out _, out var pkgErr))
            {
                return Result.Failure(
                    ErrorCode.ValidationFailed,
                    pkgErr ?? "Companion helper package ID is invalid.");
            }

            if (cp.DisplayName.Trim().Length > 120)
            {
                return Result.Failure(
                    ErrorCode.ValidationFailed,
                    "Companion helper display name must be 120 characters or fewer.");
            }

            if (!CompanionHelperProfile.TryNormalizeSha256Fingerprint(cp.ExpectedSignerSha256, out _))
            {
                return Result.Failure(
                    ErrorCode.ValidationFailed,
                    "Companion helper signer SHA-256 must be empty or 64 hexadecimal characters.");
            }

            if (cp.MinVersionCode is < 0)
            {
                return Result.Failure(
                    ErrorCode.ValidationFailed,
                    "Companion helper minimum versionCode cannot be negative.");
            }
        }

        if (settings.PortForwardPresets is { } presets)
        {
            if (presets.Count > 50)
            {
                return Result.Failure(
                    ErrorCode.ValidationFailed,
                    "At most 50 saved port-forwarding presets may be stored.");
            }

            foreach (var preset in presets)
            {
                if (!Enum.IsDefined(preset.Direction)
                    || preset.HostPort is < 1 or > 65535
                    || preset.DevicePort is < 1 or > 65535)
                {
                    return Result.Failure(
                        ErrorCode.ValidationFailed,
                        "Saved port-forwarding presets must specify a valid direction and TCP ports (1–65535).");
                }

                if ((preset.Label ?? string.Empty).Trim().Length > 60)
                {
                    return Result.Failure(
                        ErrorCode.ValidationFailed,
                        "Saved port-forwarding preset labels must be 60 characters or fewer.");
                }
            }
        }

        if (settings.LogcatFilterPresets is { } logPresets)
        {
            if (logPresets.Count > 50)
            {
                return Result.Failure(
                    ErrorCode.ValidationFailed,
                    "At most 50 saved Logcat filter presets may be stored.");
            }

            foreach (var lp in logPresets)
            {
                if (!Enum.IsDefined(lp.Buffer) || !Enum.IsDefined(lp.MinLevel))
                {
                    return Result.Failure(
                        ErrorCode.ValidationFailed,
                        "Saved Logcat filter presets must specify a valid buffer and minimum severity level.");
                }

                if ((lp.Label ?? string.Empty).Trim().Length > 60)
                {
                    return Result.Failure(
                        ErrorCode.ValidationFailed,
                        "Saved Logcat filter preset labels must be 60 characters or fewer.");
                }

                if ((lp.Query ?? string.Empty).Length > 300)
                {
                    return Result.Failure(
                        ErrorCode.ValidationFailed,
                        "Saved Logcat filter preset query must be 300 characters or fewer.");
                }
            }
        }

        return Result.Success();
    }

    public static AppSettings Normalize(AppSettings settings)
    {
        CompanionHelperProfile? normalizedCompanion = null;
        if (settings.CompanionProfile is { } cp && !string.IsNullOrWhiteSpace(cp.PackageName))
        {
            CompanionHelperProfile.TryNormalizeSha256Fingerprint(cp.ExpectedSignerSha256, out var fp);
            var trimmedPkg = cp.PackageName.Trim();
            normalizedCompanion = cp with
            {
                DisplayName = string.IsNullOrWhiteSpace(cp.DisplayName) ? trimmedPkg : cp.DisplayName.Trim(),
                PackageName = trimmedPkg,
                ExpectedSignerSha256 = fp,
            };
        }

        var normalizedPresets = (settings.PortForwardPresets ?? [])
            .Select(p =>
            {
                var trimmedLabel = (p.Label ?? string.Empty).Trim();
                return new SavedPortForwardPreset(
                    string.IsNullOrWhiteSpace(trimmedLabel) ? $"{p.Direction} {p.HostPort}↔{p.DevicePort}" : trimmedLabel,
                    p.Direction,
                    p.HostPort,
                    p.DevicePort);
            })
            .ToArray();

        var normalizedLogPresets = (settings.LogcatFilterPresets ?? [])
            .Select(lp =>
            {
                var trimmedLabel = (lp.Label ?? string.Empty).Trim();
                var trimmedQuery = (lp.Query ?? string.Empty).Trim();
                return new SavedLogcatFilterPreset(
                    string.IsNullOrWhiteSpace(trimmedLabel) ? $"{lp.Buffer} [{lp.MinLevel}+]" : trimmedLabel,
                    lp.Buffer,
                    lp.MinLevel,
                    trimmedQuery);
            })
            .ToArray();

        return settings with
        {
            SchemaVersion = AppSettings.CurrentSchemaVersion,
            ThemeMode = Enum.IsDefined(settings.ThemeMode) ? settings.ThemeMode : AppThemeMode.Dark,
            UiLanguageCode = (settings.UiLanguageCode ?? string.Empty).Trim().ToLowerInvariant(),
            AdbPathOverride = string.IsNullOrWhiteSpace(settings.AdbPathOverride) ? null : settings.AdbPathOverride.Trim(),
            FastbootPathOverride = string.IsNullOrWhiteSpace(settings.FastbootPathOverride) ? null : settings.FastbootPathOverride.Trim(),
            ScrcpyPathOverride = string.IsNullOrWhiteSpace(settings.ScrcpyPathOverride) ? null : settings.ScrcpyPathOverride.Trim(),
            HeimdallPathOverride = string.IsNullOrWhiteSpace(settings.HeimdallPathOverride) ? null : settings.HeimdallPathOverride.Trim(),
            CompanionProfile = normalizedCompanion,
            PortForwardPresets = normalizedPresets,
            LogcatFilterPresets = normalizedLogPresets,
        };
    }

    private static bool IsAbsolutePath(string path) =>
        path.IndexOfAny(Path.GetInvalidPathChars()) < 0 && Path.IsPathFullyQualified(path.Trim());
}
