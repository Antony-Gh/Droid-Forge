namespace DroidForge.Core.Models;

public enum FastbootBatchStepKind
{
    FlashPartition = 0,
    FlashUpdateZip,
    RebootBootloader,
}

public sealed record FastbootBatchStep(
    int Order,
    string Id,
    FastbootBatchStepKind Kind,
    string? PartitionName,
    string? ImageRelativePath,
    string? ResolvedImagePath,
    string? ExpectedSha256,
    bool IsAllowlisted,
    bool IsEnabled = true,
    string? Notes = null);

public sealed record FastbootBatchIssue(
    bool IsBlocking,
    string Code,
    string Message);

public sealed record FastbootBatchProfile(
    string Name,
    string RootDirectory,
    string? SourceScriptPath,
    string? TargetBoard,
    string? RequiredBootloaderVersion,
    string? BuildNumber,
    IReadOnlyList<FastbootBatchStep> Steps,
    IReadOnlyList<FastbootBatchIssue> Issues,
    DateTimeOffset CreatedAt);

public sealed record FastbootBatchStepResult(
    int Order,
    FastbootBatchStepKind Kind,
    string TargetLabel,
    bool Succeeded,
    string OutputOrError,
    TimeSpan Duration);

public sealed record FastbootBatchExecutionReport(
    string ProfileName,
    string DeviceSerial,
    bool Succeeded,
    int CompletedSteps,
    int TotalSteps,
    IReadOnlyList<FastbootBatchStepResult> StepResults,
    string Summary,
    DateTimeOffset ExecutedAt);
