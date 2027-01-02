using DroidForge.Core.Enums;

namespace DroidForge.Core.Models;

/// <summary>Allowlisted non-sensitive workstation preferences safe for preset sharing and import.</summary>
public sealed record WorkstationSettingsPreset
{
    public bool AutoRefreshEnabled { get; init; } = true;

    public int AutoRefreshIntervalSeconds { get; init; } = 5;

    public int CommandTimeoutSeconds { get; init; } = 20;

    public bool MaskSerialNumbers { get; init; } = true;

    public bool StartInAdvancedMode { get; init; }

    public bool VerboseDiagnosticsLogging { get; init; }

    public AppThemeMode ThemeMode { get; init; } = AppThemeMode.Dark;

    public string UiLanguageCode { get; init; } = string.Empty;

    public int LogRetentionDays { get; init; } = 14;

    public int HistoryRetentionDays { get; init; } = 90;

    public IReadOnlyList<SavedPortForwardPreset> PortForwardPresets { get; init; } = [];

    public IReadOnlyList<SavedLogcatFilterPreset> LogcatFilterPresets { get; init; } = [];
}

/// <summary>Allowlisted non-destructive Android developer onboarding toggles executed via ADB.</summary>
public sealed record DeviceOnboardingRecipe(
    bool? StayAwakeOnUsb = null,
    DeveloperAnimationScale? AnimationScale = null,
    bool? ShowLayoutBounds = null);

/// <summary>Schema-versioned declarative workstation preset document (zero shell commands or tool paths).</summary>
public sealed record WorkstationPresetDocument
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    public string Name { get; init; } = "DroidForge Workstation Preset";

    public string Description { get; init; } = string.Empty;

    public DateTimeOffset ExportedAtUtc { get; init; }

    public WorkstationSettingsPreset? Settings { get; init; }

    public DeviceOnboardingRecipe? DeviceOnboarding { get; init; }
}

/// <summary>Outcome returned after applying a validated workstation preset document.</summary>
public sealed record WorkstationPresetApplyResult(
    bool SettingsUpdated,
    int DeviceTogglesApplied,
    string Summary);
