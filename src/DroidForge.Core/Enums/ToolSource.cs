namespace DroidForge.Core.Enums;

/// <summary>Where a tool executable was discovered.</summary>
public enum ToolSource
{
    Unknown = 0,
    UserConfigured,
    Bundled,
    AndroidSdkEnvironment,
    SystemPath,
    DefaultSdkLocation,
    WellKnownLocation,
}
