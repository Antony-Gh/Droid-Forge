using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using DroidForge.Core.Models;

namespace DroidForge.Application.Services;

/// <summary>
/// Pure-.NET parsers and validators for per-app CPU/RAM/network profiling,
/// XXE-safe UI Automator XML hierarchy dumps, and allowlisted Intent deep-link URIs.
/// </summary>
public static partial class AppProfilerAndUiParser
{
    public const int MaxUiHierarchyNodes = 500;

    public static AppRuntimeProfile ParseAppRuntimeProfile(
        string packageName,
        string meminfoOutput,
        string? cpuOutput,
        string? netStatsOutput,
        DateTimeOffset capturedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageName);
        var pkg = packageName.Trim();
        long? totalPss = null;
        long? javaHeap = null;
        long? nativeHeap = null;
        int? views = null;
        int? activities = null;

        var excerptLines = new List<string>();
        foreach (var raw in (meminfoOutput ?? string.Empty).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (excerptLines.Count < 18 && (raw.Contains("TOTAL PSS", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("Java Heap", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("Native Heap", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("Views:", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("Activities:", StringComparison.OrdinalIgnoreCase)
                || raw.StartsWith("** MEMINFO", StringComparison.OrdinalIgnoreCase)))
            {
                excerptLines.Add(raw);
            }

            if (totalPss is null)
            {
                var tm = TotalPssPattern().Match(raw);
                if (tm.Success && long.TryParse(tm.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                {
                    totalPss = parsed;
                }
            }

            if (javaHeap is null)
            {
                var jm = JavaHeapPattern().Match(raw);
                if (jm.Success && long.TryParse(jm.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                {
                    javaHeap = parsed;
                }
            }

            if (nativeHeap is null)
            {
                var nm = NativeHeapPattern().Match(raw);
                if (nm.Success && long.TryParse(nm.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                {
                    nativeHeap = parsed;
                }
            }

            if (views is null)
            {
                var vm = ViewsPattern().Match(raw);
                if (vm.Success && int.TryParse(vm.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                {
                    views = parsed;
                }
            }

            if (activities is null)
            {
                var am = ActivitiesPattern().Match(raw);
                if (am.Success && int.TryParse(am.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                {
                    activities = parsed;
                }
            }
        }

        string? cpuLine = null;
        if (!string.IsNullOrWhiteSpace(cpuOutput))
        {
            cpuLine = cpuOutput
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault(l => l.Contains(pkg, StringComparison.OrdinalIgnoreCase));
        }

        string? netSummary = null;
        if (!string.IsNullOrWhiteSpace(netStatsOutput))
        {
            var matched = netStatsOutput
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(l => l.Contains(pkg, StringComparison.OrdinalIgnoreCase)
                    || l.Contains("rb=", StringComparison.OrdinalIgnoreCase)
                    || l.Contains("rxBytes=", StringComparison.OrdinalIgnoreCase))
                .Take(3)
                .ToArray();
            if (matched.Length > 0)
            {
                netSummary = string.Join(" | ", matched);
            }
        }

        var pssLabel = totalPss is { } p ? $"{p / 1024.0:0.1} MB PSS" : "PSS n/a";
        var heapLabel = javaHeap is { } j ? $"Java={j / 1024.0:0.1} MB" : "Java n/a";
        var nativeLabel = nativeHeap is { } n ? $"Native={n / 1024.0:0.1} MB" : "Native n/a";
        var summary = $"{pkg}: {pssLabel} ({heapLabel}, {nativeLabel}), Views={views?.ToString() ?? "?"}, Activities={activities?.ToString() ?? "?"}"
            + (cpuLine is not null ? $", CPU: {cpuLine}" : string.Empty);

        return new AppRuntimeProfile(
            pkg,
            totalPss,
            javaHeap,
            nativeHeap,
            views,
            activities,
            cpuLine,
            netSummary,
            string.Join('\n', excerptLines),
            capturedAt,
            summary);
    }

    public static UiHierarchyDumpResult ParseUiHierarchyXml(
        string serial,
        string xmlContent,
        DateTimeOffset capturedAt)
    {
        if (string.IsNullOrWhiteSpace(xmlContent))
        {
            return new UiHierarchyDumpResult(serial, 0, 0, [], string.Empty, capturedAt, "Empty UI hierarchy output.");
        }

        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreWhitespace = true,
        };

        using var sr = new StringReader(xmlContent);
        using var reader = XmlReader.Create(sr, settings);
        var doc = XDocument.Load(reader);
        var nodes = new List<UiHierarchyNode>();
        var totalNodes = 0;
        var clickableCount = 0;

        if (doc.Root is not null)
        {
            WalkElements(doc.Root, 0, nodes, ref totalNodes, ref clickableCount);
        }

        var preview = xmlContent.Length > 8192 ? xmlContent[..8192] : xmlContent;
        var summary = $"Captured {totalNodes} UI node(s) ({clickableCount} clickable) on {serial}.";
        return new UiHierarchyDumpResult(serial, totalNodes, clickableCount, nodes, preview, capturedAt, summary);
    }

    private static void WalkElements(
        XElement element,
        int depth,
        List<UiHierarchyNode> output,
        ref int totalNodes,
        ref int clickableCount)
    {
        if (string.Equals(element.Name.LocalName, "node", StringComparison.OrdinalIgnoreCase))
        {
            totalNodes++;
            var clickable = string.Equals(element.Attribute("clickable")?.Value, "true", StringComparison.OrdinalIgnoreCase);
            if (clickable) clickableCount++;

            if (output.Count < MaxUiHierarchyNodes)
            {
                output.Add(new UiHierarchyNode(
                    depth,
                    element.Attribute("class")?.Value ?? "View",
                    EmptyToNull(element.Attribute("resource-id")?.Value),
                    EmptyToNull(element.Attribute("text")?.Value),
                    EmptyToNull(element.Attribute("content-desc")?.Value),
                    element.Attribute("bounds")?.Value ?? "[0,0][0,0]",
                    clickable,
                    !string.Equals(element.Attribute("enabled")?.Value, "false", StringComparison.OrdinalIgnoreCase)));
            }
        }

        foreach (var child in element.Elements())
        {
            WalkElements(child, depth + 1, output, ref totalNodes, ref clickableCount);
        }
    }

    public static bool TryParseBoundsCenter(
        string? bounds,
        out int centerX,
        out int centerY,
        out int width,
        out int height)
    {
        centerX = 0;
        centerY = 0;
        width = 0;
        height = 0;
        if (string.IsNullOrWhiteSpace(bounds))
        {
            return false;
        }

        var match = UiBoundsPattern().Match(bounds.Trim());
        if (!match.Success
            || !int.TryParse(match.Groups[1].Value, out var left)
            || !int.TryParse(match.Groups[2].Value, out var top)
            || !int.TryParse(match.Groups[3].Value, out var right)
            || !int.TryParse(match.Groups[4].Value, out var bottom))
        {
            return false;
        }

        width = right - left;
        height = bottom - top;
        if (width <= 0 || height <= 0 || left < 0 || top < 0)
        {
            return false;
        }

        centerX = left + (width / 2);
        centerY = top + (height / 2);
        return true;
    }

    public static bool ValidateDeepLinkUri(string? rawUri, out Uri? parsed, out string? error)
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(rawUri))
        {
            error = "Enter a deep-link or web URI (e.g., https://example.com or myapp://open).";
            return false;
        }

        var trimmed = rawUri.Trim();
        if (trimmed.Length > 512)
        {
            error = "Deep-link URI exceeds 512-character safety limit.";
            return false;
        }

        foreach (var ch in trimmed)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch) || ch is ';' or '|' or '&' or '`' or '$' or '"' or '\'' or '<' or '>' or '\\')
            {
                error = "Deep-link URI contains disallowed whitespace or shell-special characters.";
                return false;
            }
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || !SchemePattern().IsMatch(uri.Scheme))
        {
            error = "Invalid URI format. Must begin with an explicit scheme such as https:// or myapp://.";
            return false;
        }

        parsed = uri;
        error = null;
        return true;
    }

    public static FrameJankReport ParseFrameJankReport(
        string packageName,
        string gfxInfoOutput,
        DateTimeOffset capturedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageName);
        var pkg = packageName.Trim();
        var raw = gfxInfoOutput ?? string.Empty;

        int totalFrames = 0;
        int jankyFrames = 0;
        double jankyPct = 0;
        int? p50 = null;
        int? p90 = null;
        int? p95 = null;
        int? p99 = null;
        int? missedVsync = null;
        int? highInput = null;
        int? slowUi = null;
        int? slowBitmap = null;
        int? slowDraw = null;

        var excerpt = new List<string>();
        foreach (var rawLine in raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (excerpt.Count < 16 && (rawLine.Contains("Total frames", StringComparison.OrdinalIgnoreCase)
                || rawLine.Contains("Janky frames", StringComparison.OrdinalIgnoreCase)
                || rawLine.Contains("percentile", StringComparison.OrdinalIgnoreCase)
                || rawLine.Contains("Number ", StringComparison.OrdinalIgnoreCase)
                || rawLine.StartsWith("Stats since:", StringComparison.OrdinalIgnoreCase)))
            {
                excerpt.Add(rawLine);
            }

            if (totalFrames == 0 && TotalFramesPattern().Match(rawLine) is { Success: true } tm
                && int.TryParse(tm.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var tf))
            {
                totalFrames = tf;
            }

            if (jankyFrames == 0 && JankyFramesPattern().Match(rawLine) is { Success: true } jm
                && int.TryParse(jm.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var jf))
            {
                jankyFrames = jf;
                if (double.TryParse(jm.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var jp))
                {
                    jankyPct = jp;
                }
            }

            p50 ??= TryMatchInt(Percentile50Pattern(), rawLine);
            p90 ??= TryMatchInt(Percentile90Pattern(), rawLine);
            p95 ??= TryMatchInt(Percentile95Pattern(), rawLine);
            p99 ??= TryMatchInt(Percentile99Pattern(), rawLine);
            missedVsync ??= TryMatchInt(MissedVsyncPattern(), rawLine);
            highInput ??= TryMatchInt(HighInputPattern(), rawLine);
            slowUi ??= TryMatchInt(SlowUiPattern(), rawLine);
            slowBitmap ??= TryMatchInt(SlowBitmapPattern(), rawLine);
            slowDraw ??= TryMatchInt(SlowDrawPattern(), rawLine);
        }

        if (jankyPct == 0 && totalFrames > 0 && jankyFrames > 0)
        {
            jankyPct = Math.Round(jankyFrames * 100.0 / totalFrames, 2);
        }

        var pctText = p95 is { } v95 ? $", P95={v95}ms" : (p90 is { } v90 ? $", P90={v90}ms" : string.Empty);
        var summary = totalFrames == 0
            ? $"{pkg}: 0 frames sampled yet (interact with the app on-screen and retry)."
            : $"{pkg}: {jankyFrames}/{totalFrames} janky frames ({jankyPct:0.0}%){pctText}"
              + (p99 is { } v99 ? $", P99={v99}ms" : string.Empty)
              + (missedVsync is { } mv ? $", MissedVsync={mv}" : string.Empty);

        return new FrameJankReport(
            pkg,
            totalFrames,
            jankyFrames,
            jankyPct,
            p50,
            p90,
            p95,
            p99,
            missedVsync,
            highInput,
            slowUi,
            slowBitmap,
            slowDraw,
            string.Join('\n', excerpt),
            capturedAt,
            summary);
    }

    public static IReadOnlyList<string> GetAllowlistedPerfettoCategories(PerfettoTracePreset preset) => preset switch
    {
        PerfettoTracePreset.UiRendering => ["gfx", "view", "wm", "am", "input", "sched"],
        PerfettoTracePreset.CpuScheduling => ["sched", "freq", "idle", "power", "workq"],
        PerfettoTracePreset.AppStartup => ["am", "wm", "dalvik", "binder_driver", "view", "sched", "disk"],
        PerfettoTracePreset.MemoryAndBinder => ["memory", "rss", "binder_driver", "binder_lock", "pagecache", "sched"],
        _ => ["gfx", "view", "wm", "am", "sched"],
    };

    private static int? TryMatchInt(Regex pattern, string line)
    {
        var m = pattern.Match(line);
        return m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var val)
            ? val
            : null;
    }

    public static bool ValidateLocalTraceDestination(
        string? rawPath,
        out string? validatedPath,
        out string? error)
    {
        validatedPath = null;
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            error = "Enter a valid local output path for the Perfetto trace.";
            return false;
        }

        try
        {
            var trimmed = rawPath.Trim();
            if (trimmed.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            {
                error = "Trace destination path contains invalid path characters.";
                return false;
            }

            var full = Path.GetFullPath(trimmed);
            var dir = Path.GetDirectoryName(full);
            var fileName = Path.GetFileName(full);
            if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrWhiteSpace(fileName))
            {
                error = "Trace destination must include a parent directory and file name.";
                return false;
            }

            validatedPath = full;
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"Invalid trace output path: {ex.Message}";
            return false;
        }
    }

    private static string? EmptyToNull(string? val) => string.IsNullOrWhiteSpace(val) ? null : val;

    public static CrashAnrDiagnosticsReport ParseCrashAnrDiagnostics(
        string serial,
        string? filterPackage,
        string? dropboxOutput,
        string? exitInfoOutput,
        string? crashLogOutput,
        bool applyPrivacyRedaction,
        DateTimeOffset capturedAt)
    {
        var events = new List<CrashAnrEventSummary>();
        var pkgFilter = string.IsNullOrWhiteSpace(filterPackage) ? null : filterPackage.Trim();

        // 1. Parse dumpsys dropbox --print sections
        if (!string.IsNullOrWhiteSpace(dropboxOutput))
        {
            var sections = DropboxDividerPattern().Split(dropboxOutput);
            foreach (var rawSection in sections)
            {
                var trimmed = rawSection.Trim();
                if (string.IsNullOrWhiteSpace(trimmed))
                {
                    continue;
                }

                var lower = trimmed.ToLowerInvariant();
                if (!lower.Contains("crash", StringComparison.Ordinal)
                    && !lower.Contains("anr", StringComparison.Ordinal)
                    && !lower.Contains("watchdog", StringComparison.Ordinal))
                {
                    continue;
                }

                var kind = lower.Contains("system_app_anr", StringComparison.Ordinal) || lower.Contains("system_server_anr", StringComparison.Ordinal)
                    ? CrashAnrEventKind.SystemAnr
                    : lower.Contains("anr", StringComparison.Ordinal)
                        ? CrashAnrEventKind.AppAnr
                        : lower.Contains("system_app_crash", StringComparison.Ordinal) || lower.Contains("system_server_crash", StringComparison.Ordinal)
                            ? CrashAnrEventKind.SystemCrash
                            : CrashAnrEventKind.AppCrash;

                var lines = trimmed.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var process = ExtractFieldValue(lines, "Process:") ?? ExtractFieldValue(lines, "Package:") ?? "unknown";
                var ts = DropboxTimestampPattern().Match(lines.FirstOrDefault() ?? string.Empty);
                var tsLabel = ts.Success ? ts.Value : "dropbox";
                var reason = ExtractFieldValue(lines, "Subject:")
                             ?? lines.FirstOrDefault(l => l.Contains("Exception", StringComparison.Ordinal) || l.Contains("ANR in", StringComparison.Ordinal))
                             ?? lines.Skip(1).FirstOrDefault()
                             ?? "DropBox event recorded";

                if (pkgFilter is not null && !trimmed.Contains(pkgFilter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var excerpt = trimmed.Length > 1800 ? trimmed[..1800] : trimmed;
                events.Add(new CrashAnrEventSummary(kind, process, tsLabel, TruncateLine(reason, 180), excerpt));
            }
        }

        // 2. Parse dumpsys activity exit-info (Android 11+)
        if (!string.IsNullOrWhiteSpace(exitInfoOutput))
        {
            var lines = exitInfoOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var line in lines)
            {
                if (!line.Contains("REASON_ANR", StringComparison.OrdinalIgnoreCase)
                    && !line.Contains("REASON_CRASH", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (pkgFilter is not null && !line.Contains(pkgFilter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var kind = line.Contains("ANR", StringComparison.OrdinalIgnoreCase)
                    ? CrashAnrEventKind.AppAnr
                    : CrashAnrEventKind.ProcessExit;
                var procMatch = ExitProcessPattern().Match(line);
                var proc = procMatch.Success ? procMatch.Groups[1].Value : (pkgFilter ?? "process");
                var reason = line.Contains("description=", StringComparison.OrdinalIgnoreCase)
                    ? line[(line.IndexOf("description=", StringComparison.OrdinalIgnoreCase) + 12)..].Trim()
                    : TruncateLine(line, 160);
                events.Add(new CrashAnrEventSummary(kind, proc, "exit-info", TruncateLine(reason, 180), line));
            }
        }

        // 3. Parse fatal / ANR markers from crash logcat buffer
        if (!string.IsNullOrWhiteSpace(crashLogOutput))
        {
            var lines = crashLogOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            for (var i = 0; i < lines.Length && events.Count < 60; i++)
            {
                var line = lines[i];
                var isFatal = line.Contains("FATAL EXCEPTION:", StringComparison.OrdinalIgnoreCase)
                              || line.Contains("Fatal signal ", StringComparison.OrdinalIgnoreCase);
                var isAnr = line.Contains("ANR in ", StringComparison.OrdinalIgnoreCase);
                if (!isFatal && !isAnr)
                {
                    continue;
                }

                var block = string.Join('\n', lines.Skip(i).Take(12));
                if (pkgFilter is not null && !block.Contains(pkgFilter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var procMatch = CrashProcPattern().Match(block);
                var proc = procMatch.Success ? procMatch.Groups[1].Value.Trim() : (pkgFilter ?? "process");
                var ts = line.Length >= 18 ? line[..18].Trim() : "logcat";
                events.Add(new CrashAnrEventSummary(
                    isAnr ? CrashAnrEventKind.AppAnr : CrashAnrEventKind.FatalException,
                    proc,
                    ts,
                    TruncateLine(line, 180),
                    block));
            }
        }

        var rawCombined = string.Join(
            "\n\n",
            events.Select(e => $"--- {e.DisplayHeadline} ---\n{e.RawExcerpt}"));
        if (string.IsNullOrWhiteSpace(rawCombined))
        {
            rawCombined = "No Crash or ANR records matched in DropBox, exit-info, or crash logcat buffers.";
        }

        var totalRedacted = 0;
        var finalEvents = new List<CrashAnrEventSummary>(events.Count);
        foreach (var ev in events.Take(60))
        {
            if (applyPrivacyRedaction)
            {
                var (safeReason, r1) = LogcatPrivacyRedactor.Redact(ev.ReasonSummary, serial);
                var (safeExcerpt, r2) = LogcatPrivacyRedactor.Redact(ev.RawExcerpt, serial);
                var (safeProc, r3) = LogcatPrivacyRedactor.Redact(ev.ProcessOrPackage, serial);
                totalRedacted += r1 + r2 + r3;
                finalEvents.Add(ev with { ProcessOrPackage = safeProc, ReasonSummary = safeReason, RawExcerpt = safeExcerpt });
            }
            else
            {
                finalEvents.Add(ev);
            }
        }

        var finalRaw = rawCombined;
        if (applyPrivacyRedaction)
        {
            var (redactedRaw, rRaw) = LogcatPrivacyRedactor.Redact(rawCombined, serial);
            finalRaw = redactedRaw;
            totalRedacted += rRaw;
        }

        var anrCount = finalEvents.Count(e => e.Kind is CrashAnrEventKind.AppAnr or CrashAnrEventKind.SystemAnr);
        var crashCount = finalEvents.Count - anrCount;
        var scopeLabel = pkgFilter is null ? "all apps" : $"package '{pkgFilter}'";
        var summary = finalEvents.Count == 0
            ? $"No crashes or ANRs found ({scopeLabel})."
            : $"Extracted {finalEvents.Count} Crash/ANR event(s) ({crashCount} crash, {anrCount} ANR) for {scopeLabel}"
              + (applyPrivacyRedaction ? $" • {totalRedacted} sensitive match(es) redacted." : " • Raw unredacted.");

        return new CrashAnrDiagnosticsReport(
            serial,
            pkgFilter,
            applyPrivacyRedaction,
            totalRedacted,
            capturedAt,
            finalEvents,
            summary,
            finalRaw);
    }

    private static string? ExtractFieldValue(string[] lines, string prefix)
    {
        foreach (var line in lines)
        {
            if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return line[prefix.Length..].Trim();
            }
        }

        return null;
    }

    private static string TruncateLine(string text, int maxLen) =>
        text.Length <= maxLen ? text : text[..(maxLen - 1)] + "…";

    [GeneratedRegex(@"^={12,}$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex DropboxDividerPattern();

    [GeneratedRegex(@"\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2}:\d{2}", RegexOptions.CultureInvariant)]
    private static partial Regex DropboxTimestampPattern();

    [GeneratedRegex(@"(?:process|proc)=([^\s,]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExitProcessPattern();

    [GeneratedRegex(@"^(?:Process:|ANR in)\s+([A-Za-z0-9_.:-]+)", RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex CrashProcPattern();

    [GeneratedRegex(@"Total frames rendered:\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TotalFramesPattern();

    [GeneratedRegex(@"Janky frames:\s*(\d+)\s*\(([\d.]+)%", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex JankyFramesPattern();

    [GeneratedRegex(@"50th percentile:\s*(\d+)ms", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Percentile50Pattern();

    [GeneratedRegex(@"90th percentile:\s*(\d+)ms", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Percentile90Pattern();

    [GeneratedRegex(@"95th percentile:\s*(\d+)ms", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Percentile95Pattern();

    [GeneratedRegex(@"99th percentile:\s*(\d+)ms", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Percentile99Pattern();

    [GeneratedRegex(@"Number Missed Vsync:\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MissedVsyncPattern();

    [GeneratedRegex(@"Number High input latency:\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HighInputPattern();

    [GeneratedRegex(@"Number Slow UI thread:\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SlowUiPattern();

    [GeneratedRegex(@"Number Slow bitmap uploads:\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SlowBitmapPattern();

    [GeneratedRegex(@"Number Slow issue draw commands:\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SlowDrawPattern();

    [GeneratedRegex(@"TOTAL\s+PSS:\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TotalPssPattern();

    [GeneratedRegex(@"Java Heap:\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex JavaHeapPattern();

    [GeneratedRegex(@"Native Heap:\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NativeHeapPattern();

    [GeneratedRegex(@"Views:\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ViewsPattern();

    [GeneratedRegex(@"Activities:\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ActivitiesPattern();

    [GeneratedRegex(@"^\[(\d+),(\d+)\]\[(\d+),(\d+)\]$", RegexOptions.CultureInvariant)]
    private static partial Regex UiBoundsPattern();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9+.-]{0,24}$", RegexOptions.CultureInvariant)]
    private static partial Regex SchemePattern();
}
