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

        var query = filterQuery?.Trim();
        var hasQuery = !string.IsNullOrEmpty(query);
        var matched = new List<string>(Math.Min(snapshot.Count, maxRenderedLines));

        for (var i = 0; i < snapshot.Count; i++)
        {
            var e = snapshot[i];
            if (e.Level < minLevel)
            {
                continue;
            }

            if (hasQuery && !e.RawLine.Contains(query!, StringComparison.OrdinalIgnoreCase))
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
