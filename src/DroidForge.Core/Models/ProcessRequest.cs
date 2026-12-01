namespace DroidForge.Core.Models;

/// <summary>
/// A request to run an external executable. Arguments are passed as a list and never joined into a shell string.
/// </summary>
public sealed record ProcessRequest
{
    public const int DefaultMaxOutputChars = 1024 * 1024;

    public const int DefaultMaxOutputBytes = 32 * 1024 * 1024;

    /// <summary>Absolute path to the executable. Relative names are rejected.</summary>
    public required string FileName { get; init; }

    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary>Explicit working directory. When null the executable's own directory is used.</summary>
    public string? WorkingDirectory { get; init; }

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Maximum number of characters captured per text stream; output beyond this is drained and discarded.</summary>
    public int MaxOutputChars { get; init; } = DefaultMaxOutputChars;

    /// <summary>Maximum number of raw bytes captured by binary stdout execution; bytes beyond this are drained and discarded.</summary>
    public int MaxOutputBytes { get; init; } = DefaultMaxOutputBytes;

    /// <summary>
    /// Optional sensitive input written to standard input (UTF-8 without BOM) followed by EOF.
    /// Never logged, persisted, or emitted by <see cref="ToString"/>.
    /// </summary>
    public string? StandardInputText { get; init; }

    /// <summary>
    /// Whether child processes are also killed on timeout or cancellation. ADB sets this to false so that the shared
    /// ADB server (which may be a child of the client that started it) is never killed as a side effect.
    /// </summary>
    public bool KillEntireProcessTree { get; init; } = true;

    /// <summary>Additional environment variables for the child process.</summary>
    public IReadOnlyDictionary<string, string>? Environment { get; init; }

    /// <summary>A short, privacy-safe description used in logs instead of the full argument list.</summary>
    public string? LogDescription { get; init; }

    public override string ToString() =>
        $"ProcessRequest {{ Executable = {Path.GetFileName(FileName)}, Description = {LogDescription ?? "command"}, ArgCount = {Arguments.Count}, HasStandardInput = {StandardInputText is not null} }}";
}
