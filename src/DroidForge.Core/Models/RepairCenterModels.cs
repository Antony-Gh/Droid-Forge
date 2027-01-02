using DroidForge.Core.Enums;

namespace DroidForge.Core.Models;

public enum LogcatBuffer
{
    Crash = 0,
    Main,
    System,
    Events,
    All,
}

public enum LogcatSeverityLevel
{
    Verbose = 0,
    Debug,
    Info,
    Warning,
    Error,
    Fatal,
}

public sealed record LogcatEntry(
    string RawLine,
    string Timestamp,
    int? ProcessId,
    int? ThreadId,
    LogcatSeverityLevel Level,
    string Tag,
    string Message);

public enum MaintenanceWorkflowKind
{
    TrimAppCaches = 0,
    RestartAdbServer,
    RebootNormal,
    RebootRecovery,
    RebootBootloader,
}

public enum HealthCheckStatus
{
    Healthy = 0,
    Warning,
    Critical,
    Unavailable,
}

public sealed record DeviceHealthCheckItem(
    string Category,
    string Name,
    HealthCheckStatus Status,
    string ValueSummary,
    string Recommendation);

public sealed record DeviceHealthReport(
    string Id,
    string DeviceSerial,
    string DeviceModel,
    string? AndroidVersion,
    DateTimeOffset CreatedAt,
    int HealthScore,
    HealthCheckStatus OverallStatus,
    IReadOnlyList<DeviceHealthCheckItem> Checks);

public sealed record LogcatCaptureResult(
    string DeviceSerial,
    LogcatBuffer Buffer,
    int LineCount,
    bool PrivacyRedacted,
    int RedactedMatches,
    DateTimeOffset CapturedAt,
    string Content);

public sealed record MaintenanceWorkflowDescriptor(
    MaintenanceWorkflowKind Kind,
    string Title,
    string Description,
    string Prerequisites,
    string DataLossDisclosure,
    RiskLevel Risk);

public sealed record PackageAppOpEntry(
    string Operation,
    string Mode,
    string? Detail);

public sealed record MemoryProcessUsage(
    string ProcessName,
    long TotalPssKilobytes)
{
    public string PssDisplay => TotalPssKilobytes >= 1024 * 1024
        ? $"{TotalPssKilobytes / (1024.0 * 1024.0):F2} GB"
        : $"{TotalPssKilobytes / 1024.0:F1} MB";
}

public sealed record MemoryDiagnosticsSummary(
    long? TotalRamKilobytes,
    long? FreeRamKilobytes,
    long? UsedPssKilobytes,
    IReadOnlyList<MemoryProcessUsage> TopProcesses,
    string RawExcerpt)
{
    public string OverviewSummary => TotalRamKilobytes is { } total
        ? $"Total RAM: {FormatKb(total)}"
          + (FreeRamKilobytes is { } free ? $" • Free: {FormatKb(free)}" : string.Empty)
          + (UsedPssKilobytes is { } used ? $" • Used PSS: {FormatKb(used)}" : string.Empty)
        : (TopProcesses.Count > 0
            ? $"Top {TopProcesses.Count} processes sampled via dumpsys meminfo"
            : "Memory diagnostics sampled via dumpsys meminfo");

    private static string FormatKb(long kb) =>
        kb >= 1024 * 1024
            ? $"{kb / (1024.0 * 1024.0):F2} GB"
            : $"{kb / 1024.0:F0} MB";
}

public enum CrashAnrEventKind
{
    AppCrash = 0,
    AppAnr,
    SystemCrash,
    SystemAnr,
    ProcessExit,
    FatalException,
}

public sealed record CrashAnrEventSummary(
    CrashAnrEventKind Kind,
    string ProcessOrPackage,
    string TimestampLabel,
    string ReasonSummary,
    string RawExcerpt)
{
    public string DisplayHeadline => $"[{Kind}] {ProcessOrPackage} ({TimestampLabel}): {ReasonSummary}";
}

public sealed record CrashAnrDiagnosticsReport(
    string DeviceSerial,
    string? FilterPackage,
    bool PrivacyRedacted,
    int RedactedMatches,
    DateTimeOffset CapturedAt,
    IReadOnlyList<CrashAnrEventSummary> Events,
    string Summary,
    string RawReport);
