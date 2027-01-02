using DroidForge.Core.Enums;

namespace DroidForge.Core.Models;

/// <summary>User-configurable application settings, persisted as JSON.</summary>
public sealed record AppSettings
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    /// <summary>Explicit ADB executable path. When set, no other location is used.</summary>
    public string? AdbPathOverride { get; init; }

    /// <summary>Explicit Fastboot executable path. When set, no other location is used.</summary>
    public string? FastbootPathOverride { get; init; }

    /// <summary>Explicit external scrcpy executable path (unbundled optional companion tool).</summary>
    public string? ScrcpyPathOverride { get; init; }

    /// <summary>Explicit external Heimdall executable path (unbundled optional Samsung Download-Mode flasher).</summary>
    public string? HeimdallPathOverride { get; init; }

    public bool AutoRefreshEnabled { get; init; } = true;

    public int AutoRefreshIntervalSeconds { get; init; } = 5;

    public int CommandTimeoutSeconds { get; init; } = 20;

    public bool MaskSerialNumbers { get; init; } = true;

    public bool StartInAdvancedMode { get; init; }

    public bool VerboseDiagnosticsLogging { get; init; }

    public AppThemeMode ThemeMode { get; init; } = AppThemeMode.Dark;

    /// <summary>Optional UI language code override (empty = system default; e.g. en, es, fr, de, ar).</summary>
    public string UiLanguageCode { get; init; } = string.Empty;

    public int LogRetentionDays { get; init; } = 14;

    public int HistoryRetentionDays { get; init; } = 90;

    /// <summary>Optional, provider-agnostic companion helper detection profile (never required or bundled).</summary>
    public CompanionHelperProfile? CompanionProfile { get; init; }

    /// <summary>Optional user-saved ADB port-forwarding presets (localhost/device TCP pairs 1–65535).</summary>
    public IReadOnlyList<SavedPortForwardPreset> PortForwardPresets { get; init; } = [];

    /// <summary>Optional user-saved Logcat filter presets for Repair Center.</summary>
    public IReadOnlyList<SavedLogcatFilterPreset> LogcatFilterPresets { get; init; } = [];
}

/// <summary>Saved reusable ADB forward/reverse rule preset persisted in <see cref="AppSettings"/>.</summary>
public sealed record SavedPortForwardPreset(
    string Label,
    AdbForwardDirection Direction,
    int HostPort,
    int DevicePort)
{
    public string DisplayLabel => string.IsNullOrWhiteSpace(Label)
        ? $"{Direction}: {HostPort} ↔ {DevicePort}"
        : $"{Label} ({Direction} {HostPort}↔{DevicePort})";
}

/// <summary>Saved reusable Repair Center Logcat filter preset persisted in <see cref="AppSettings"/>.</summary>
public sealed record SavedLogcatFilterPreset(
    string Label,
    LogcatBuffer Buffer,
    LogcatSeverityLevel MinLevel,
    string Query)
{
    public string DisplayLabel => string.IsNullOrWhiteSpace(Label)
        ? $"{Buffer} [{MinLevel}+] {Query}".Trim()
        : Label;
}
