using DroidForge.Core.Enums;

namespace DroidForge.Platform.Abstractions;

/// <summary>
/// Operating-system specific knowledge: data directories, legacy DroidLab compatibility paths,
/// executable naming, tool search locations, and connection troubleshooting guidance.
/// </summary>
public interface IPlatformService
{
    OperatingSystemKind OperatingSystem { get; }

    /// <summary>Human-readable OS description, for diagnostics.</summary>
    string OperatingSystemDescription { get; }

    /// <summary>Per-user directory where DroidForge stores its database, settings, and logs.</summary>
    string ApplicationDataDirectory { get; }

    /// <summary>
    /// Legacy pre-rebranding DroidLab per-user data directory, if applicable.
    /// Null when an explicit data directory override is configured.
    /// </summary>
    string? LegacyApplicationDataDirectory => null;

    /// <summary>True when <see cref="ApplicationDataDirectory"/> came from the legacy <c>DROIDLAB_DATA_DIR</c> variable.</summary>
    bool UsingLegacyEnvironmentOverride => false;

    string LogDirectory { get; }

    string DatabasePath { get; }

    string SettingsPath { get; }

    /// <summary>Returns the platform executable file name, e.g. <c>adb.exe</c> on Windows and <c>adb</c> elsewhere.</summary>
    string GetExecutableFileName(string baseName);

    /// <summary>Ordered directories in which to look for a tool (excluding any user-configured path).</summary>
    IReadOnlyList<ToolSearchLocation> GetToolSearchLocations(ToolKind kind);

    /// <summary>Platform-specific guidance for USB debugging connection problems.</summary>
    IReadOnlyList<string> GetConnectionTroubleshootingHints();

    /// <summary>Known platform limitations relevant to the user.</summary>
    IReadOnlyList<string> GetKnownLimitations();
}
