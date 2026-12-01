namespace DroidForge.Core.Models;

/// <summary>
/// A request to run an external executable. Arguments are passed as a list and never joined into a shell string.
/// </summary>
public sealed record ProcessRequest
{
    public const int DefaultMaxOutputChars = 1024 * 1024;

    /// <summary>Absolute path to the executable. Relative names are rejected.</summary>
    public required string FileName { get; init; }

    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary>Explicit working directory. When null the executable's own directory is used.</summary>
    public string? WorkingDirectory { get; init; }

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Maximum number of characters captured per stream; output beyond this is drained and discarded.</summary>
    public int MaxOutputChars { get; init; } = DefaultMaxOutputChars;

    /// <summary>
    /// Whether child processes are also killed on timeout or cancellation. ADB sets this to false so that the shared
    /// ADB server (which may be a child of the client that started it) is never killed as a side effect.
    /// </summary>
    public bool KillEntireProcessTree { get; init; } = true;

    /// <summary>Additional environment variables for the child process.</summary>
    public IReadOnlyDictionary<string, string>? Environment { get; init; }

    /// <summary>A short, privacy-safe description used in logs instead of the full argument list.</summary>
    public string? LogDescription { get; init; }
}
