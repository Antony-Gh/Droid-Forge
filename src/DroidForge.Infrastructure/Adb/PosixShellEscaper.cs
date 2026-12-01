using System.Text;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Infrastructure.Adb;

/// <summary>
/// Strict POSIX single-quote escaper for allowlisted Android shell arguments.
/// Always used ONLY after independent <see cref="RemotePath"/> validation — never as a substitute for path validation.
/// </summary>
public static class PosixShellEscaper
{
    /// <summary>Quotes a validated <see cref="RemotePath"/> as a literal POSIX single-quoted token.</summary>
    public static string Quote(RemotePath path) => QuoteRaw(path.Value);

    /// <summary>
    /// Quotes an arbitrary argument string using POSIX single quotes (<c>'</c> -> <c>'\''</c>).
    /// Rejects NUL and newline control characters unconditionally.
    /// </summary>
    public static string QuoteRaw(string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        foreach (var ch in value)
        {
            if (ch == '\0' || ch == '\r' || ch == '\n')
            {
                throw new ArgumentException("POSIX shell argument must not contain NUL or newline control characters.", nameof(value));
            }
        }

        var sb = new StringBuilder(value.Length + 2);
        sb.Append('\'');
        foreach (var ch in value)
        {
            if (ch == '\'')
            {
                sb.Append("'\\''");
            }
            else
            {
                sb.Append(ch);
            }
        }

        sb.Append('\'');
        return sb.ToString();
    }
}
