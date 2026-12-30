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
