using System.Text.RegularExpressions;

namespace DroidForge.Application.Services;

/// <summary>
/// Deterministic privacy filter for captured Android logcat buffers and exported diagnostic bundles.
/// Redacts emails, URL credentials, sensitive URL query params, Authorization/Cookie/API-key headers,
/// JSON/key-value secrets, Bearer/Basic/JWT tokens, non-loopback IPv4/IPv6 addresses, MAC addresses,
/// 15–20 digit IMEI/IMSI/ICCID identifiers, and the target device's own serial number across single
/// and multiline log records.
/// </summary>
public static partial class LogcatPrivacyRedactor
{
    [GeneratedRegex(@"(?i)(https?://)([^/\s:@]+:[^/\s@]+)@", RegexOptions.Compiled)]
    private static partial Regex UrlCredsRegex();

    [GeneratedRegex(@"(?i)([?&](?:access_token|refresh_token|id_token|token|api_key|apikey|key|password|passwd|pwd|secret|client_secret|auth|session|sessionid|sig|signature)=)([^&\s""']+)", RegexOptions.Compiled)]
    private static partial Regex UrlQuerySecretRegex();

    [GeneratedRegex(@"(?im)^([^\r\n]*\b(?:Authorization|Proxy-Authorization|Cookie|Set-Cookie|X-Api-Key|X-Auth-Token|X-Session-Token)\s*:\s*)([^\r\n]+)$", RegexOptions.Compiled)]
    private static partial Regex SensitiveHeaderRegex();

    [GeneratedRegex(@"(?i)(""(?:access_token|refresh_token|id_token|password|passwd|secret|client_secret|api_key|apiKey|private_key|session_token)""\s*:\s*"")([^""\r\n]+)("")", RegexOptions.Compiled)]
    private static partial Regex JsonSecretRegex();

    [GeneratedRegex(@"(?i)\b((?:password|passwd|client_secret|api_key|access_token|refresh_token|session_token)\s*=\s*)([^\s,;&""'\r\n]+)", RegexOptions.Compiled)]
    private static partial Regex KvSecretRegex();

    [GeneratedRegex(@"\b[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}\b", RegexOptions.Compiled)]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"(?i)(?:Bearer|Basic)\s+[A-Za-z0-9\-._~+/]+=*|eyJ[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}", RegexOptions.Compiled)]
    private static partial Regex TokenRegex();

    [GeneratedRegex(@"\b(?:(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)\.){3}(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)\b", RegexOptions.Compiled)]
    private static partial Regex Ipv4Regex();

    [GeneratedRegex(@"\b(?:[0-9A-Fa-f]{2}:){5}[0-9A-Fa-f]{2}\b", RegexOptions.Compiled)]
    private static partial Regex MacRegex();

    [GeneratedRegex(@"\b(?:[0-9A-Fa-f]{1,4}:){3,7}[0-9A-Fa-f]{1,4}\b", RegexOptions.Compiled)]
    private static partial Regex Ipv6Regex();

    [GeneratedRegex(@"\b\d{15,20}\b", RegexOptions.Compiled)]
    private static partial Regex ImeiIccidRegex();

    public static (string RedactedText, int RedactedCount) Redact(string rawText, string? deviceSerial = null)
    {
        if (string.IsNullOrEmpty(rawText))
        {
            return (string.Empty, 0);
        }

        var count = 0;
        var text = rawText;

        text = UrlCredsRegex().Replace(text, m => { count++; return m.Groups[1].Value + "[REDACTED_CREDS]@"; });
        text = UrlQuerySecretRegex().Replace(text, m => { count++; return m.Groups[1].Value + "[REDACTED_SECRET]"; });
        text = SensitiveHeaderRegex().Replace(text, m => { count++; return m.Groups[1].Value + "[REDACTED_HEADER]"; });
        text = JsonSecretRegex().Replace(text, m => { count++; return m.Groups[1].Value + "[REDACTED_SECRET]" + m.Groups[3].Value; });
        text = KvSecretRegex().Replace(text, m => { count++; return m.Groups[1].Value + "[REDACTED_SECRET]"; });
        text = EmailRegex().Replace(text, _ => { count++; return "[REDACTED_EMAIL]"; });
        text = TokenRegex().Replace(text, _ => { count++; return "[REDACTED_TOKEN]"; });
        text = MacRegex().Replace(text, _ => { count++; return "[REDACTED_MAC]"; });
        text = Ipv6Regex().Replace(text, m =>
        {
            if (m.Value.Equals("0:0:0:0:0:0:0:1", StringComparison.Ordinal)) return m.Value;
            count++;
            return "[REDACTED_IP]";
        });
        text = Ipv4Regex().Replace(text, m =>
        {
            if (m.Value is "127.0.0.1" or "0.0.0.0") return m.Value;
            count++;
            return "[REDACTED_IP]";
        });
        text = ImeiIccidRegex().Replace(text, _ => { count++; return "[REDACTED_ID]"; });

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
