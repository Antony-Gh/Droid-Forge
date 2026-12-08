using System.Globalization;
using System.Text.RegularExpressions;
using DroidForge.Core.Models;

namespace DroidForge.Application.Services;

/// <summary>
/// Parses output from Android's <c>adb shell content query</c> tool (<c>Row: &lt;N&gt; key=val, ...</c>).
/// </summary>
public static partial class PimContentQueryParser
{
    public static IReadOnlyList<Dictionary<string, string>> ParseContentQueryRows(string? rawOutput)
    {
        if (string.IsNullOrWhiteSpace(rawOutput)
            || rawOutput.Contains("No result found.", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        var rowStarts = RowHeaderPattern().Matches(rawOutput);
        if (rowStarts.Count == 0)
        {
            return [];
        }

        var rows = new List<Dictionary<string, string>>(rowStarts.Count);
        for (var i = 0; i < rowStarts.Count; i++)
        {
            var bodyStart = rowStarts[i].Index + rowStarts[i].Length;
            var bodyEnd = i + 1 < rowStarts.Count ? rowStarts[i + 1].Index : rawOutput.Length;
            var rowText = rawOutput[bodyStart..bodyEnd].Trim();
            if (rowText.Length == 0)
            {
                continue;
            }

            rows.Add(ParseKeyValueRow(rowText));
        }

        return rows;
    }

    public static IReadOnlyList<PimContactEntry> ParseContacts(string? rawOutput) =>
        ParseContentQueryRows(rawOutput)
            .Select(r => new PimContactEntry(
                GetFirst(r, "display_name", "name"),
                GetFirst(r, "number", "data1", "normalized_number"),
                GetFirst(r, "account_name", "account_type")))
            .Where(c => !string.IsNullOrWhiteSpace(c.DisplayName) || !string.IsNullOrWhiteSpace(c.PhoneNumber))
            .ToArray();

    public static IReadOnlyList<PimSmsEntry> ParseSmsMessages(string? rawOutput) =>
        ParseContentQueryRows(rawOutput)
            .Select(r => new PimSmsEntry(
                GetFirst(r, "address"),
                ParseLong(GetFirst(r, "date")),
                MapSmsType(GetFirst(r, "type")),
                GetFirst(r, "body")))
            .Where(s => !string.IsNullOrWhiteSpace(s.Address) || !string.IsNullOrWhiteSpace(s.Body))
            .ToArray();

    public static IReadOnlyList<PimCallLogEntry> ParseCallLogs(string? rawOutput) =>
        ParseContentQueryRows(rawOutput)
            .Select(r => new PimCallLogEntry(
                GetFirst(r, "number"),
                GetFirst(r, "name", "cached_name"),
                ParseLong(GetFirst(r, "date")),
                ParseLong(GetFirst(r, "duration")),
                MapCallType(GetFirst(r, "type"))))
            .Where(c => !string.IsNullOrWhiteSpace(c.Number) || !string.IsNullOrWhiteSpace(c.CachedName))
            .ToArray();

    private static Dictionary<string, string> ParseKeyValueRow(string rowText)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var keyMatches = KeyTokenPattern().Matches(rowText);
        for (var i = 0; i < keyMatches.Count; i++)
        {
            var key = keyMatches[i].Groups[1].Value;
            var valStart = keyMatches[i].Index + keyMatches[i].Length;
            var valEnd = i + 1 < keyMatches.Count ? keyMatches[i + 1].Index : rowText.Length;
            var value = rowText[valStart..valEnd].TrimEnd(',', ' ', '\r', '\n');
            if (!string.Equals(value, "NULL", StringComparison.Ordinal))
            {
                dict[key] = value;
            }
        }

        return dict;
    }

    private static string? GetFirst(Dictionary<string, string> row, params string[] keys)
    {
        foreach (var k in keys)
        {
            if (row.TryGetValue(k, out var val) && !string.IsNullOrWhiteSpace(val))
            {
                return val;
            }
        }

        return null;
    }

    private static long? ParseLong(string? raw) =>
        long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

    private static string? MapSmsType(string? rawType) => rawType switch
    {
        "1" => "Inbox",
        "2" => "Sent",
        "3" => "Draft",
        "4" => "Outbox",
        null => null,
        _ => rawType,
    };

    private static string? MapCallType(string? rawType) => rawType switch
    {
        "1" => "Incoming",
        "2" => "Outgoing",
        "3" => "Missed",
        "4" => "Voicemail",
        "5" => "Rejected",
        "6" => "Blocked",
        null => null,
        _ => rawType,
    };

    [GeneratedRegex(@"(?:^|\r?\n)Row:\s*\d+\s+", RegexOptions.CultureInvariant)]
    private static partial Regex RowHeaderPattern();

    [GeneratedRegex(@"(?:^|,\s+)([A-Za-z_][A-Za-z0-9_]*?)=", RegexOptions.CultureInvariant)]
    private static partial Regex KeyTokenPattern();
}
