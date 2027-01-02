namespace DroidForge.Core.Models;

/// <summary>Per-app runtime CPU, memory heap, and network telemetry snapshot.</summary>
public sealed record AppRuntimeProfile(
    string PackageName,
    long? TotalPssKilobytes,
    long? JavaHeapKilobytes,
    long? NativeHeapKilobytes,
    int? ViewCount,
    int? ActivityCount,
    string? CpuSummaryLine,
    string? NetworkSummary,
    string RawMeminfoExcerpt,
    DateTimeOffset CapturedAt,
    string Summary);

/// <summary>Single node parsed from an Android UI Automator view hierarchy XML dump.</summary>
public sealed record UiHierarchyNode(
    int Depth,
    string ClassName,
    string? ResourceId,
    string? Text,
    string? ContentDescription,
    string Bounds,
    bool Clickable,
    bool Enabled)
{
    public string DisplaySummary
    {
        get
        {
            var label = !string.IsNullOrWhiteSpace(Text)
                ? $"\"{Text}\""
                : !string.IsNullOrWhiteSpace(ContentDescription)
                    ? $"({ContentDescription})"
                    : ResourceId ?? ClassName;
            return $"{ClassName} {Bounds} {(Clickable ? "[clickable] " : string.Empty)}{label}";
        }
    }
}

/// <summary>Parsed UI layout hierarchy dump captured via <c>uiautomator dump</c>.</summary>
public sealed record UiHierarchyDumpResult(
    string DeviceSerial,
    int NodeCount,
    int ClickableCount,
    IReadOnlyList<UiHierarchyNode> Nodes,
    string RawXmlPreview,
    DateTimeOffset CapturedAt,
    string Summary);

/// <summary>Parsed frame rendering &amp; jank statistics from <c>dumpsys gfxinfo &lt;pkg&gt; framestats</c>.</summary>
public sealed record FrameJankReport(
    string PackageName,
    int TotalFrames,
    int JankyFrames,
    double JankyPercent,
    int? Percentile50Ms,
    int? Percentile90Ms,
    int? Percentile95Ms,
    int? Percentile99Ms,
    int? MissedVsyncCount,
    int? HighInputLatencyCount,
    int? SlowUiThreadCount,
    int? SlowBitmapUploadCount,
    int? SlowIssueDrawCommandsCount,
    string RawExcerpt,
    DateTimeOffset CapturedAt,
    string Summary);

/// <summary>Allowlisted system trace preset categories for Android 10+ <c>perfetto</c> capture.</summary>
public enum PerfettoTracePreset
{
    UiRendering = 0,
    CpuScheduling,
    AppStartup,
    MemoryAndBinder,
}

/// <summary>Result metadata for a captured &amp; pulled <c>.perfetto-trace</c> file.</summary>
public sealed record PerfettoTraceResult(
    string DeviceSerial,
    PerfettoTracePreset Preset,
    int DurationSeconds,
    int BufferSizeMb,
    string OutputPath,
    long FileSizeBytes,
    DateTimeOffset CapturedAt,
    string Summary);
