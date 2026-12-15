using System.Text.RegularExpressions;

namespace DroidForge.Application.Services;

/// <summary>
/// Deterministic privacy filter for captured Android logcat buffers and exported diagnostic bundles.
/// Redacts emails, raw and URL-encoded credentials/query params, Authorization/Cookie/API-key headers
/// (including line-wrapped continuations), nested/escaped JSON &amp; key-value secrets, Bearer/Basic/JWT tokens,
/// non-loopback IPv4/IPv6 (full and compressed), colon/hyphen/dot MAC addresses, Android IDs (android_id/SSAID/GSF/GAID),
/// 15–20 digit IMEI/IMSI/ICCID identifiers, and the target device's serial.
/// </summary>
public static partial class LogcatPrivacyRedactor
{
    [GeneratedRegex(@"(?i)(https?://)([^/\s:@]+(?::|%3A)[^/\s@]+)(?:@|%40)", RegexOptions.Compiled)]
    private static partial Regex UrlCredsRegex();

    [GeneratedRegex(@"(?i)((?:[?&]|%3F|%26)(?:access_token|refresh_token|id_token|auth_token|token|api_key|apikey|key|password|passwd|pwd|secret|client_secret|auth|session|sessionid|sig|signature)(?:=|%3D))([^&\s""'%]+(?:%[0-9A-Fa-f]{2}[^&\s""'%]*)*)", RegexOptions.Compiled)]
    private static partial Regex UrlQuerySecretRegex();

    // Matches sensitive headers AND optional indented/logcat-wrapped continuation lines right after `Bearer` / `Basic` / `:`
    [GeneratedRegex(@"(?im)^([^\r\n]*\b(?:Authorization|Proxy-Authorization|Cookie|Set-Cookie|X-Api-Key|X-Auth-Token|X-Session-Token)\s*:\s*)(?:(?:Bearer|Basic)\s*\r?\n[^\r\n]*|[^\r\n]+)\r?$", RegexOptions.Compiled)]
    private static partial Regex SensitiveHeaderRegex();

    [GeneratedRegex(@"(?i)(\\?""(?:access_token|refresh_token|id_token|auth_token|password|passwd|secret|client_secret|api_key|apiKey|private_key|session_token|cookie|authorization)\\?""\s*:\s*\\?"")([^""\\\r\n]+)(\\?"")", RegexOptions.Compiled)]
    private static partial Regex JsonSecretRegex();

    [GeneratedRegex(@"(?i)(\\?""(?:tokens|secrets|api_keys|cookies)\\?""\s*:\s*\[)([^\]]+)(\])", RegexOptions.Compiled)]
    private static partial Regex JsonSecretArrayRegex();

    [GeneratedRegex(@"(?i)\b((?:password|passwd|client_secret|api_key|access_token|refresh_token|auth_token|session_token|android_id|ssaid|gsf_id|gaid|adid)\s*[:=]\s*)([^\s,;&""'\r\n]+)", RegexOptions.Compiled)]
    private static partial Regex KvSecretRegex();

    [GeneratedRegex(@"\b[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}\b", RegexOptions.Compiled)]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"(?i)(?:Bearer|Basic)\s+[A-Za-z0-9\-._~+/]+=*|eyJ[A-Za-z0-9_\-]{8,}(?:\r?\n[^\r\n]*?)?\.[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}", RegexOptions.Compiled)]
    private static partial Regex TokenRegex();

    [GeneratedRegex(@"\b(?:(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)\.){3}(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)\b", RegexOptions.Compiled)]
    private static partial Regex Ipv4Regex();

    [GeneratedRegex(@"\b(?:[0-9A-Fa-f]{2}[:-]){5}[0-9A-Fa-f]{2}\b|\b(?:[0-9A-Fa-f]{4}\.){2}[0-9A-Fa-f]{4}\b", RegexOptions.Compiled)]
    private static partial Regex MacRegex();

    // Full and compressed IPv6 (e.g. 2001:db8::1, fe80::1a2b:3c4d:5e6f)
    [GeneratedRegex(@"\b(?:[0-9A-Fa-f]{1,4}:){3,7}[0-9A-Fa-f]{1,4}\b|\b(?:[0-9A-Fa-f]{1,4}:){1,6}:(?:[0-9A-Fa-f]{1,4}:?){1,6}\b", RegexOptions.Compiled)]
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
        text = JsonSecretArrayRegex().Replace(text, m => { count++; return m.Groups[1].Value + "\"[REDACTED_SECRET_LIST]\"" + m.Groups[3].Value; });
        text = JsonSecretRegex().Replace(text, m => { count++; return m.Groups[1].Value + "[REDACTED_SECRET]" + m.Groups[3].Value; });
        text = KvSecretRegex().Replace(text, m => { count++; return m.Groups[1].Value + "[REDACTED_SECRET]"; });
        text = EmailRegex().Replace(text, _ => { count++; return "[REDACTED_EMAIL]"; });
        text = TokenRegex().Replace(text, _ => { count++; return "[REDACTED_TOKEN]"; });
        text = MacRegex().Replace(text, _ => { count++; return "[REDACTED_MAC]"; });
        text = Ipv6Regex().Replace(text, m =>
        {
            if (m.Value is "::1" or "0:0:0:0:0:0:0:1") return m.Value;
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
