using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DroidForge.Core.Models;

namespace DroidForge.Application.Services;

/// <summary>
/// Thread-safe bounded ring buffer and parser for <c>adb logcat -v threadtime</c> entries,
/// applying optional real-time <see cref="LogcatPrivacyRedactor"/> filtering and level/tag/keyword queries.
/// </summary>
public sealed partial class LogcatRingBuffer
{
    private readonly LogcatEntry[] _slots;
    private readonly object _sync = new();
    private int _head;
    private int _count;
    private int _redactedMatches;

    public LogcatRingBuffer(int capacity = 10_000)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 10);
        Capacity = capacity;
        _slots = new LogcatEntry[capacity];
    }

    public int Capacity { get; }

    public int Count
    {
        get { lock (_sync) { return _count; } }
    }

    public int RedactedMatchCount
    {
        get { lock (_sync) { return _redactedMatches; } }
    }

    public void Clear()
    {
        lock (_sync)
        {
            Array.Clear(_slots, 0, _slots.Length);
            _head = 0;
            _count = 0;
            _redactedMatches = 0;
        }
    }

    public LogcatEntry AppendLine(string rawLine, bool applyPrivacyRedaction, string? deviceSerial = null)
    {
        ArgumentNullException.ThrowIfNull(rawLine);

        var redactedMatches = 0;
        var effectiveLine = applyPrivacyRedaction
            ? RedactWithCount(rawLine, deviceSerial, out redactedMatches)
            : rawLine;

        var entry = ParseThreadtimeLine(effectiveLine);

        lock (_sync)
        {
            _slots[_head] = entry;
            _head = (_head + 1) % Capacity;
            if (_count < Capacity)
            {
                _count++;
            }

            _redactedMatches += redactedMatches;
        }

        return entry;
    }

    public (string Text, int MatchedCount, int TotalCount, int RedactedMatches) QueryFiltered(
        LogcatSeverityLevel minLevel,
        string? filterQuery,
        int maxRenderedLines = 2500)
    {
        List<LogcatEntry> snapshot;
        int totalCount;
        int redacted;

        lock (_sync)
        {
            totalCount = _count;
            redacted = _redactedMatches;
            snapshot = new List<LogcatEntry>(_count);
            var start = _count == Capacity ? _head : 0;
            for (var i = 0; i < _count; i++)
            {
                var idx = (start + i) % Capacity;
                snapshot.Add(_slots[idx]);
            }
        }

        var structured = ParseStructuredQuery(filterQuery);
        var effectiveMinLevel = (LogcatSeverityLevel)Math.Max((int)minLevel, (int)(structured.MinLevelOverride ?? minLevel));
        var matched = new List<string>(Math.Min(snapshot.Count, maxRenderedLines));

        for (var i = 0; i < snapshot.Count; i++)
        {
            var e = snapshot[i];
            if (e.Level < effectiveMinLevel)
            {
                continue;
            }

            if (!MatchesStructuredQuery(e, structured))
            {
                continue;
            }

            matched.Add(e.RawLine);
        }

        var totalMatched = matched.Count;
        if (matched.Count > maxRenderedLines)
        {
            var startOffset = matched.Count - maxRenderedLines;
            var sb = new StringBuilder();
            for (var i = startOffset; i < matched.Count; i++)
            {
                if (i > startOffset) sb.Append('\n');
                sb.Append(matched[i]);
            }

            return (sb.ToString(), totalMatched, totalCount, redacted);
        }

        return (string.Join('\n', matched), totalMatched, totalCount, redacted);
    }

    internal sealed record StructuredLogcatQuery(
        IReadOnlyList<string> IncludeTags,
        IReadOnlyList<string> ExcludeTags,
        IReadOnlyList<int> Pids,
        IReadOnlyList<string> Packages,
        IReadOnlyList<string> IncludeTerms,
        IReadOnlyList<string> ExcludeTerms,
        LogcatSeverityLevel? MinLevelOverride);

    internal static StructuredLogcatQuery ParseStructuredQuery(string? rawQuery)
    {
        var includeTags = new List<string>();
        var excludeTags = new List<string>();
        var pids = new List<int>();
        var packages = new List<string>();
        var includeTerms = new List<string>();
        var excludeTerms = new List<string>();
        LogcatSeverityLevel? minLevelOverride = null;

        if (string.IsNullOrWhiteSpace(rawQuery))
        {
            return new StructuredLogcatQuery(includeTags, excludeTags, pids, packages, includeTerms, excludeTerms, null);
        }

        foreach (var token in SplitQueryTokens(rawQuery))
        {
            if (token.StartsWith("tag:", StringComparison.OrdinalIgnoreCase) && token.Length > 4)
            {
                includeTags.Add(token[4..]);
            }
            else if (token.StartsWith("-tag:", StringComparison.OrdinalIgnoreCase) && token.Length > 5)
            {
                excludeTags.Add(token[5..]);
            }
            else if (token.StartsWith("pid:", StringComparison.OrdinalIgnoreCase)
                     && int.TryParse(token[4..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid))
            {
                pids.Add(pid);
            }
            else if ((token.StartsWith("package:", StringComparison.OrdinalIgnoreCase) && token.Length > 8)
                     || (token.StartsWith("pkg:", StringComparison.OrdinalIgnoreCase) && token.Length > 4))
            {
                var value = token.StartsWith("package:", StringComparison.OrdinalIgnoreCase) ? token[8..] : token[4..];
                if (!string.IsNullOrWhiteSpace(value))
                {
                    packages.Add(value);
                }
            }
            else if (token.StartsWith("level:", StringComparison.OrdinalIgnoreCase) && token.Length > 6)
            {
                var parsedLevel = ParseLevelToken(token[6..]);
                if (parsedLevel is { } lvl && (minLevelOverride is null || lvl > minLevelOverride))
                {
                    minLevelOverride = lvl;
                }
            }
            else if (token.StartsWith('-') && token.Length > 1)
            {
                excludeTerms.Add(token[1..]);
            }
            else
            {
                includeTerms.Add(token);
            }
        }

        return new StructuredLogcatQuery(includeTags, excludeTags, pids, packages, includeTerms, excludeTerms, minLevelOverride);
    }

    internal static bool MatchesStructuredQuery(LogcatEntry entry, StructuredLogcatQuery query)
    {
        if (query.Pids.Count > 0 && (entry.ProcessId is null || !query.Pids.Contains(entry.ProcessId.Value)))
        {
            return false;
        }

        foreach (var tag in query.IncludeTags)
        {
            if (!entry.Tag.Contains(tag, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        foreach (var exclTag in query.ExcludeTags)
        {
            if (entry.Tag.Contains(exclTag, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        foreach (var pkg in query.Packages)
        {
            if (!entry.RawLine.Contains(pkg, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        foreach (var term in query.IncludeTerms)
        {
            if (!entry.RawLine.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        foreach (var excl in query.ExcludeTerms)
        {
            if (entry.RawLine.Contains(excl, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static LogcatSeverityLevel? ParseLevelToken(string token) => token.Trim().ToUpperInvariant() switch
    {
        "V" or "VERBOSE" => LogcatSeverityLevel.Verbose,
        "D" or "DEBUG" => LogcatSeverityLevel.Debug,
        "I" or "INFO" => LogcatSeverityLevel.Info,
        "W" or "WARN" or "WARNING" => LogcatSeverityLevel.Warning,
        "E" or "ERR" or "ERROR" => LogcatSeverityLevel.Error,
        "F" or "FATAL" or "A" or "ASSERT" => LogcatSeverityLevel.Fatal,
        _ => null,
    };

    private static IReadOnlyList<string> SplitQueryTokens(string raw)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;

        foreach (var ch in raw.Trim())
        {
            if (ch == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }

            if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(ch);
            }
        }

        if (current.Length > 0)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }

    public static LogcatEntry ParseThreadtimeLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return new LogcatEntry(line ?? string.Empty, string.Empty, null, null, LogcatSeverityLevel.Info, string.Empty, string.Empty);
        }

        var match = ThreadtimeRegex().Match(line);
        if (!match.Success)
        {
            return new LogcatEntry(line, string.Empty, null, null, LogcatSeverityLevel.Info, string.Empty, line);
        }

        var ts = match.Groups[1].Value;
        var pid = int.TryParse(match.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) ? p : (int?)null;
        var tid = int.TryParse(match.Groups[3].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var t) ? t : (int?)null;
        var levelChar = match.Groups[4].Value[0];
        var tag = match.Groups[5].Value.Trim();
        var msg = match.Groups[6].Value;

        var level = char.ToUpperInvariant(levelChar) switch
        {
            'V' => LogcatSeverityLevel.Verbose,
            'D' => LogcatSeverityLevel.Debug,
            'I' => LogcatSeverityLevel.Info,
            'W' => LogcatSeverityLevel.Warning,
            'E' => LogcatSeverityLevel.Error,
            'F' or 'A' => LogcatSeverityLevel.Fatal,
            _ => LogcatSeverityLevel.Info,
        };

        return new LogcatEntry(line, ts, pid, tid, level, tag, msg);
    }

    private static string RedactWithCount(string input, string? serial, out int matches)
    {
        var (redacted, count) = LogcatPrivacyRedactor.Redact(input, serial);
        matches = count;
        return redacted;
    }

    [GeneratedRegex(@"^(\d{2}-\d{2}\s+\d{2}:\d{2}:\d{2}\.\d{3})\s+(\d+)\s+(\d+)\s+([VDIWEFA])\s+([^:]*?)\s*:\s?(.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex ThreadtimeRegex();
}
