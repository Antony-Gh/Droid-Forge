using DroidForge.Core.Enums;

namespace DroidForge.Core.Models;

public enum LogcatBuffer
{
    Crash = 0,
    Main,
    System,
    Events,
}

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
