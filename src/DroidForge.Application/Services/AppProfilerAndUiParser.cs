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

    private static string? EmptyToNull(string? val) => string.IsNullOrWhiteSpace(val) ? null : val;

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
