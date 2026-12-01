namespace DroidForge.Core.Models;

/// <summary>
/// Callbacks and framing controls for real-time streaming of external process stdout/stderr.
/// </summary>
public sealed record ProcessStreamHandlers
{
    public const int DefaultMaxLineLength = 16 * 1024;

    /// <summary>Invoked for each stdout chunk/line as soon as it is received.</summary>
    public Action<string>? OnStdoutLine { get; init; }

    /// <summary>Invoked for each stderr chunk/line as soon as it is received.</summary>
    public Action<string>? OnStderrLine { get; init; }

    /// <summary>
    /// When true, flushes streaming chunks on standalone <c>\r</c> as well as <c>\n</c>/<c>\r\n</c>.
    /// Required for tools like <c>adb push</c>/<c>adb pull</c> that overwrite progress lines using carriage returns.
    /// </summary>
    public bool SplitOnCarriageReturn { get; init; }

    /// <summary>
    /// Maximum length of a single streamed line before flushing early to prevent unbounded memory growth
    /// from processes emitting output without line terminators.
    /// </summary>
    public int MaxLineLength { get; init; } = DefaultMaxLineLength;
}
