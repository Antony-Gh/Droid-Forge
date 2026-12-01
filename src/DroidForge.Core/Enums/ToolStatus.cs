namespace DroidForge.Core.Enums;

/// <summary>Detection status of an external tool.</summary>
public enum ToolStatus
{
    /// <summary>Detection has not run yet.</summary>
    NotChecked = 0,

    /// <summary>The executable was found and responded with a recognizable version.</summary>
    Available,

    /// <summary>No executable was found in any search location.</summary>
    NotFound,

    /// <summary>An executable was found but did not behave like the expected tool.</summary>
    Invalid,

    /// <summary>The user configured an explicit path that does not exist or is not a valid tool.</summary>
    ConfiguredPathInvalid,
}
