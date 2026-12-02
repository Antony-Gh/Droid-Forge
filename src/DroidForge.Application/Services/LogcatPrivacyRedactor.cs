using System.Text.RegularExpressions;

namespace DroidForge.Application.Services;

/// <summary>
/// Deterministic privacy filter for captured Android logcat buffers.
/// Redacts email addresses, IPv4 addresses, Bearer/JWT tokens, IMEI-like 15-digit identifiers,
/// and the target device's own serial number before display or export.
/// </summary>
public static partial class LogcatPrivacyRedactor
{
    [GeneratedRegex(@"\b[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}\b", RegexOptions.Compiled)]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"\b(?:(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)\.){3}(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)\b", RegexOptions.Compiled)]
    private static partial Regex Ipv4Regex();

    [GeneratedRegex(@"(?i)(Bearer\s+)[A-Za-z0-9\-._~+/]+=*|eyJ[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}", RegexOptions.Compiled)]
    private static partial Regex TokenRegex();

    [GeneratedRegex(@"\b\d{15}\b", RegexOptions.Compiled)]
    private static partial Regex ImeiRegex();

    public static (string RedactedText, int RedactedCount) Redact(string rawText, string? deviceSerial = null)
    {
        if (string.IsNullOrEmpty(rawText))
        {
            return (string.Empty, 0);
        }

        var count = 0;
        var text = rawText;

        text = EmailRegex().Replace(text, _ => { count++; return "[REDACTED_EMAIL]"; });
        text = TokenRegex().Replace(text, _ => { count++; return "[REDACTED_TOKEN]"; });
        text = Ipv4Regex().Replace(text, m =>
        {
            if (m.Value is "127.0.0.1" or "0.0.0.0")
            {
                return m.Value;
            }

            count++;
            return "[REDACTED_IP]";
        });
        text = ImeiRegex().Replace(text, _ => { count++; return "[REDACTED_ID]"; });

        if (!string.IsNullOrWhiteSpace(deviceSerial) && deviceSerial.Length >= 5)
        {
            var idx = text.IndexOf(deviceSerial, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                text = Regex.Replace(text, Regex.Escape(deviceSerial), _ => { count++; return "[REDACTED_SERIAL]"; }, RegexOptions.IgnoreCase);
            }
        }

        return (text, count);
    }
}
