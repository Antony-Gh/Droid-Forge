using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using DroidForge.Application.Operations;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using Microsoft.Extensions.Logging;

namespace DroidForge.Application.Services;

public interface IFastbootBatchService
{
    Task<Result<FastbootBatchProfile>> InspectDirectoryAsync(
        string directoryPath,
        CancellationToken cancellationToken = default);

    Task<Result<FastbootBatchProfile>> InspectDirectoryAsync(
        string directoryPath,
        bool stripUserdataWipeFlag,
        CancellationToken cancellationToken = default) =>
        InspectDirectoryAsync(directoryPath, cancellationToken);

    string SerializeProfileJson(FastbootBatchProfile profile);

    Result<FastbootBatchProfile> DeserializeProfileJson(string json);

    Task<Result<FastbootBatchExecutionReport>> ExecuteBatchAsync(
        string serial,
        FastbootBatchProfile profile,
        bool isAdvancedMode,
        IProgress<string>? statusProgress = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Safe planner and audited sequential orchestrator for stock Fastboot <c>flash-all</c> scripts
/// and multi-partition image folders. Parses <c>flash-all.{bat,sh}</c> text without ever invoking
/// a host shell, enforces <see cref="FirmwareArchiveInspector.IsAllowlistedPartitionName"/> and
/// path containment, verifies SHA-256 digests immediately before flashing, and aborts on first error.
/// </summary>
public sealed class FastbootBatchProfileService(
    IFirmwareRepository firmwareRepository,
    IFastbootClient fastbootClient,
    IFastbootFlashClient flashClient,
    IDeviceRegistry deviceRegistry,
    IOperationEngine operationEngine,
    TimeProvider timeProvider,
    ILogger<FastbootBatchProfileService>? logger = null) : IFastbootBatchService
{
    private static readonly string[] PartitionFlashOrder =
    [
        "vbmeta", "dtbo", "boot", "init_boot", "vendor_boot", "recovery", "super", "system", "vendor", "product"
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    public Task<Result<FastbootBatchProfile>> InspectDirectoryAsync(
        string directoryPath,
        CancellationToken cancellationToken = default) =>
        InspectDirectoryAsync(directoryPath, stripUserdataWipeFlag: false, cancellationToken);

    public async Task<Result<FastbootBatchProfile>> InspectDirectoryAsync(
        string directoryPath,
        bool stripUserdataWipeFlag,
        CancellationToken cancellationToken = default)
    {
        if (!LocalDestinationGuard.TryValidateRootDirectory(directoryPath, out var safeRoot, out var dirError))
        {
            return Result<FastbootBatchProfile>.Failure(ErrorCode.ValidationFailed, dirError ?? "Invalid firmware profile directory.");
        }

        if (!Directory.Exists(safeRoot))
        {
            return Result<FastbootBatchProfile>.Failure(ErrorCode.ValidationFailed, $"Directory does not exist: '{safeRoot}'.");
        }

        var sidecarHashes = await LoadSidecarSha256MapAsync(safeRoot, cancellationToken).ConfigureAwait(false);
        var (targetBoard, requiredBootloader) = await ReadAndroidInfoAsync(safeRoot, cancellationToken).ConfigureAwait(false);
        var issues = new List<FastbootBatchIssue>();
        var steps = new List<FastbootBatchStep>();

        var scriptPath = FindFlashAllScript(safeRoot);
        if (scriptPath is not null)
        {
            await ParseFlashAllScriptAsync(scriptPath, safeRoot, sidecarHashes, steps, issues, stripUserdataWipeFlag, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            await DiscoverDirectoryImagesAsync(safeRoot, sidecarHashes, steps, issues, cancellationToken)
                .ConfigureAwait(false);
        }

        if (steps.Count == 0 && !issues.Any(i => i.IsBlocking))
        {
            issues.Add(new FastbootBatchIssue(
                IsBlocking: true,
                Code: "NoRunnableSteps",
                Message: "No allowlisted Fastboot partition images (.img) or update archives (.zip) were discovered in this directory."));
        }

        var buildName = Path.GetFileName(safeRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var profile = new FastbootBatchProfile(
            Name: string.IsNullOrWhiteSpace(targetBoard) ? buildName : $"{targetBoard} ({buildName})",
            RootDirectory: safeRoot,
            SourceScriptPath: scriptPath,
            TargetBoard: targetBoard,
            RequiredBootloaderVersion: requiredBootloader,
            BuildNumber: buildName,
            Steps: steps,
            Issues: issues,
            CreatedAt: timeProvider.GetUtcNow());

        return Result<FastbootBatchProfile>.Success(profile);
    }

    public string SerializeProfileJson(FastbootBatchProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return JsonSerializer.Serialize(profile, JsonOptions);
    }

    public Result<FastbootBatchProfile> DeserializeProfileJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Result<FastbootBatchProfile>.Failure(ErrorCode.ValidationFailed, "Batch Fastboot profile JSON cannot be empty.");
        }

        try
        {
            var raw = JsonSerializer.Deserialize<FastbootBatchProfile>(json, JsonOptions);
            if (raw is null)
            {
                return Result<FastbootBatchProfile>.Failure(ErrorCode.ValidationFailed, "Batch Fastboot profile JSON deserialized to null.");
            }

            if (!LocalDestinationGuard.TryValidateRootDirectory(raw.RootDirectory, out var safeRoot, out var rootErr)
                || !LocalDestinationGuard.TryEnsureNoReparsePointEscape(safeRoot, safeRoot, out rootErr))
            {
                return Result<FastbootBatchProfile>.Failure(ErrorCode.ValidationFailed, rootErr ?? "Invalid rootDirectory in batch profile.");
            }

            var revalidatedSteps = new List<FastbootBatchStep>(raw.Steps.Count);
            var issues = new List<FastbootBatchIssue>();

            foreach (var step in raw.Steps.OrderBy(s => s.Order))
            {
                if (step.Kind == FastbootBatchStepKind.RebootBootloader)
                {
                    revalidatedSteps.Add(step with { IsAllowlisted = true, ResolvedImagePath = null });
                    continue;
                }

                var rel = step.ImageRelativePath ?? Path.GetFileName(step.ResolvedImagePath) ?? string.Empty;
                var segments = rel.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
                string? pathErr = null;
                if (segments.Length == 0
                    || !LocalDestinationGuard.TryResolveContainedPath(safeRoot, segments, out var resolved, out pathErr)
                    || !LocalDestinationGuard.TryEnsureNoReparsePointEscape(safeRoot, resolved, out pathErr))
                {
                    issues.Add(new FastbootBatchIssue(true, "PathEscapeBlocked", pathErr ?? $"Step #{step.Order} path escapes profile directory."));
                    revalidatedSteps.Add(step with { IsAllowlisted = false, IsEnabled = false, ResolvedImagePath = null, Notes = pathErr });
                    continue;
                }

                if (!File.Exists(resolved))
                {
                    var missingMsg = $"Step #{step.Order} file is missing: '{rel}'.";
                    issues.Add(new FastbootBatchIssue(true, "MissingOrUnsafeImage", missingMsg));
                    revalidatedSteps.Add(step with { IsAllowlisted = false, IsEnabled = false, ResolvedImagePath = resolved, Notes = missingMsg });
                    continue;
                }

                var hasValidSha = IsValidSha256Hex(step.ExpectedSha256);
                if (!hasValidSha && step.IsEnabled)
                {
                    issues.Add(new FastbootBatchIssue(true, "MissingExpectedSha256", $"Step #{step.Order} ('{rel}') is missing a valid 64-char SHA-256 checksum."));
                }

                var allowlisted = step.Kind == FastbootBatchStepKind.FlashUpdateZip
                    ? resolved.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                    : FirmwareArchiveInspector.IsAllowlistedPartitionName(step.PartitionName)
                      && resolved.EndsWith(".img", StringComparison.OrdinalIgnoreCase);

                if (!allowlisted && step.IsEnabled)
                {
                    issues.Add(new FastbootBatchIssue(true, "NonAllowlistedPartition", $"Step #{step.Order} targets non-allowlisted target '{step.PartitionName ?? rel}'."));
                }

                revalidatedSteps.Add(step with
                {
                    ImageRelativePath = rel,
                    ResolvedImagePath = resolved,
                    IsAllowlisted = allowlisted && hasValidSha,
                    IsEnabled = step.IsEnabled && allowlisted && hasValidSha,
                });
            }

            return Result<FastbootBatchProfile>.Success(raw with
            {
                RootDirectory = safeRoot,
                Steps = revalidatedSteps,
                Issues = issues,
            });
        }
        catch (JsonException ex)
        {
            return Result<FastbootBatchProfile>.Failure(ErrorCode.ValidationFailed, $"Invalid batch Fastboot profile JSON: {ex.Message}");
        }
    }

    public async Task<Result<FastbootBatchExecutionReport>> ExecuteBatchAsync(
        string serial,
        FastbootBatchProfile profile,
        bool isAdvancedMode,
        IProgress<string>? statusProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);

        if (!isAdvancedMode)
        {
            return Result<FastbootBatchExecutionReport>.Failure(
                ErrorCode.PermissionDenied,
                "Switch to Advanced Mode in the header before executing Batch Fastboot profiles.");
        }

        if (!DeviceSerial.TryCreate(serial, out var validatedSerial))
        {
            return Result<FastbootBatchExecutionReport>.Failure(ErrorCode.InvalidArgument, "Invalid target device serial.");
        }

        var enabledSteps = profile.Steps.Where(s => s.IsEnabled).OrderBy(s => s.Order).ToList();
        if (enabledSteps.Count == 0)
        {
            return Result<FastbootBatchExecutionReport>.Failure(ErrorCode.ValidationFailed, "Batch profile has no enabled steps to execute.");
        }

        var blockingIssues = profile.Issues.Where(i => i.IsBlocking).ToList();
        if (blockingIssues.Count > 0)
        {
            return Result<FastbootBatchExecutionReport>.Failure(
                ErrorCode.ValidationFailed,
                $"Batch profile blocked ({blockingIssues.Count} issue(s)): {blockingIssues[0].Message}");
        }

        foreach (var step in enabledSteps)
        {
            if (step.Kind != FastbootBatchStepKind.RebootBootloader && !step.IsAllowlisted)
            {
                return Result<FastbootBatchExecutionReport>.Failure(
                    ErrorCode.ValidationFailed,
                    $"Step #{step.Order} ('{step.PartitionName ?? step.ImageRelativePath}') is outside the safe partition allowlist.");
            }
        }

        var serialObj = validatedSerial.Value;
        var def = new OperationDefinition<FastbootBatchExecutionReport>
        {
            Name = $"Batch Fastboot flash-all ({profile.Name})",
            Category = OperationCategory.Firmware,
            Risk = RiskLevel.Critical,
            DeviceSerial = serialObj.Value,
            LockMode = DeviceLockMode.Exclusive,
            Confirmation = new ConfirmationRequest
            {
                Title = "CRITICAL: Confirm Audited Batch Fastboot Profile",
                Message = $"Execute {enabledSteps.Count} sequential Fastboot step(s) from '{profile.Name}' onto device {serialObj.Value}?\n\nDo NOT disconnect USB during flashing.",
                Risk = RiskLevel.Critical,
                DataLossPossible = true,
                ConfirmButtonText = $"Execute {enabledSteps.Count} Batch Steps",
                DeviceSerial = serialObj.Value,
                DeviceName = profile.TargetBoard ?? profile.Name,
                Details = enabledSteps.Select(s => s.Kind switch
                {
                    FastbootBatchStepKind.RebootBootloader => $"#{s.Order}: Reboot Bootloader",
                    FastbootBatchStepKind.FlashUpdateZip => $"#{s.Order}: fastboot update {s.ImageRelativePath}",
                    _ => $"#{s.Order}: fastboot flash {s.PartitionName} {s.ImageRelativePath}",
                }).Take(12).ToArray(),
            },
            ExecuteAsync = async ctx =>
            {
                var liveDev = deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, serialObj.Value, StringComparison.Ordinal));
                if (liveDev is null
                    || liveDev.Status != DeviceStatus.Online
                    || liveDev.Engine != DeviceEngine.Fastboot
                    || liveDev.Mode is not (DeviceMode.Bootloader or DeviceMode.Fastbootd))
                {
                    var reason = $"Live pre-flash mode abort: device '{serialObj.Value}' must be online in Bootloader or Fastbootd mode.";
                    return Result<FastbootBatchExecutionReport>.Failure(ErrorCode.VerificationFailed, reason);
                }

                var infoRes = await fastbootClient.GetBootloaderInfoAsync(serialObj, ctx.CancellationToken).ConfigureAwait(false);
                if (!infoRes.IsSuccess || infoRes.Value.LockState != BootloaderLockState.Unlocked)
                {
                    var reason = !infoRes.IsSuccess
                        ? $"Live Fastboot identity check failed: {infoRes.Error.Message}"
                        : $"Live pre-flash abort: bootloader lock state is '{infoRes.Value.LockState}'.";
                    return Result<FastbootBatchExecutionReport>.Failure(ErrorCode.VerificationFailed, reason);
                }

                if (!string.IsNullOrWhiteSpace(infoRes.Value.ReportedSerial)
                    && !infoRes.Value.ReportedSerial.Equals(serialObj.Value, StringComparison.OrdinalIgnoreCase))
                {
                    return Result<FastbootBatchExecutionReport>.Failure(
                        ErrorCode.VerificationFailed,
                        $"Live pre-flash transport mismatch: Fastboot reported serial '{infoRes.Value.ReportedSerial}' instead of '{serialObj.Value}'.");
                }

                if (infoRes.Value.SlotCount >= 2)
                {
                    var liveSlot = infoRes.Value.CurrentSlot;
                    if (string.IsNullOrWhiteSpace(liveSlot)
                        || (!liveSlot.Equals("a", StringComparison.OrdinalIgnoreCase)
                            && !liveSlot.Equals("b", StringComparison.OrdinalIgnoreCase)))
                    {
                        return Result<FastbootBatchExecutionReport>.Failure(
                            ErrorCode.VerificationFailed,
                            $"Live pre-flash A/B slot check failed: invalid current-slot '{liveSlot ?? "null"}' on multi-slot device.");
                    }
                }

                if (!string.IsNullOrWhiteSpace(profile.TargetBoard)
                    && (string.IsNullOrWhiteSpace(infoRes.Value.Product)
                        || !infoRes.Value.Product.Equals(profile.TargetBoard, StringComparison.OrdinalIgnoreCase)))
                {
                    return Result<FastbootBatchExecutionReport>.Failure(
                        ErrorCode.VerificationFailed,
                        $"Cross-device batch abort: connected Fastboot product '{infoRes.Value.Product ?? "Unknown"}' does not match profile board '{profile.TargetBoard}'.");
                }

                if (!string.IsNullOrWhiteSpace(profile.RequiredBootloaderVersion)
                    && (string.IsNullOrWhiteSpace(infoRes.Value.BootloaderVersion)
                        || !infoRes.Value.BootloaderVersion.Equals(profile.RequiredBootloaderVersion, StringComparison.OrdinalIgnoreCase)))
                {
                    return Result<FastbootBatchExecutionReport>.Failure(
                        ErrorCode.VerificationFailed,
                        $"Bootloader version mismatch: device has '{infoRes.Value.BootloaderVersion ?? "Unknown"}', profile requires '{profile.RequiredBootloaderVersion}'.");
                }

                var results = new List<FastbootBatchStepResult>(enabledSteps.Count);
                for (var i = 0; i < enabledSteps.Count; i++)
                {
                    ctx.CancellationToken.ThrowIfCancellationRequested();
                    var step = enabledSteps[i];
                    var sw = Stopwatch.StartNew();
                    var label = step.Kind switch
                    {
                        FastbootBatchStepKind.RebootBootloader => "reboot bootloader",
                        FastbootBatchStepKind.FlashUpdateZip => $"update {step.ImageRelativePath}",
                        _ => $"flash {step.PartitionName} ({step.ImageRelativePath})",
                    };

                    var statusLine = $"Step {i + 1}/{enabledSteps.Count}: {label}...";
                    ctx.ReportProgress(100.0 * i / enabledSteps.Count, statusLine);
                    statusProgress?.Report(statusLine);

                    Result<string> stepOutcome;
                    if (step.Kind == FastbootBatchStepKind.RebootBootloader)
                    {
                        var rebootRes = await fastbootClient.RebootAsync(serialObj, RebootMode.Bootloader, ctx.CancellationToken)
                            .ConfigureAwait(false);
                        if (!rebootRes.IsSuccess)
                        {
                            stepOutcome = Result<string>.Failure(rebootRes.Error);
                        }
                        else
                        {
                            var reconnected = await WaitForBootloaderReconnectAsync(serialObj, ctx.CancellationToken).ConfigureAwait(false);
                            stepOutcome = reconnected
                                ? Result<string>.Success("Rebooted to bootloader and re-verified Fastboot responsiveness.")
                                : Result<string>.Failure(ErrorCode.Timeout, "Device did not respond in Bootloader mode within timeout after reboot-bootloader.");
                        }
                    }
                    else
                    {
                        var verifyPath = step.ResolvedImagePath;
                        if (string.IsNullOrWhiteSpace(verifyPath) || !File.Exists(verifyPath))
                        {
                            stepOutcome = Result<string>.Failure(ErrorCode.ValidationFailed, $"Image file missing on disk: '{verifyPath}'.");
                        }
                        else if (!IsValidSha256Hex(step.ExpectedSha256))
                        {
                            stepOutcome = Result<string>.Failure(
                                ErrorCode.ValidationFailed,
                                $"Step '{step.ImageRelativePath}' is missing a required 64-character SHA-256 digest.");
                        }
                        else if (!LocalDestinationGuard.TryEnsureNoReparsePointEscape(profile.RootDirectory, verifyPath, out var repErr))
                        {
                            stepOutcome = Result<string>.Failure(
                                ErrorCode.ValidationFailed,
                                repErr ?? $"Reparse-point check failed for '{step.ImageRelativePath}'.");
                        }
                        else
                        {
                            stepOutcome = await ExecuteStagedFastbootStepAsync(
                                serialObj,
                                step,
                                verifyPath,
                                ctx.CancellationToken).ConfigureAwait(false);
                        }
                    }

                    sw.Stop();
                    results.Add(new FastbootBatchStepResult(
                        step.Order,
                        step.Kind,
                        label,
                        stepOutcome.IsSuccess,
                        stepOutcome.IsSuccess ? stepOutcome.Value : stepOutcome.Error.Message,
                        sw.Elapsed));

                    if (!stepOutcome.IsSuccess)
                    {
                        var abortSummary = $"Batch aborted at step {i + 1}/{enabledSteps.Count} ({label}): {stepOutcome.Error.Message}";
                        logger?.LogWarning("Batch Fastboot aborted for {Serial}: {Reason}", SerialMasker.Mask(serialObj.Value), stepOutcome.Error.Message);
                        await RecordAuditBestEffortAsync(serialObj.Value, profile.BuildNumber ?? profile.Name, abortSummary).ConfigureAwait(false);
                        return Result<FastbootBatchExecutionReport>.Failure(
                            stepOutcome.Error.Code,
                            abortSummary);
                    }
                }

                ctx.ReportProgress(100.0, $"Completed all {enabledSteps.Count} batch Fastboot step(s).");
                var report = new FastbootBatchExecutionReport(
                    ProfileName: profile.Name,
                    DeviceSerial: serialObj.Value,
                    Succeeded: true,
                    CompletedSteps: results.Count,
                    TotalSteps: enabledSteps.Count,
                    StepResults: results,
                    Summary: $"Completed {results.Count}/{enabledSteps.Count} Fastboot batch step(s) for '{profile.Name}'.",
                    ExecutedAt: timeProvider.GetUtcNow());

                await RecordAuditBestEffortAsync(serialObj.Value, profile.BuildNumber ?? profile.Name, report.Summary).ConfigureAwait(false);
                return Result<FastbootBatchExecutionReport>.Success(report);
            },
        };

        var (_, outcome) = await operationEngine.RunAsync(def, cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    private async Task<bool> WaitForBootloaderReconnectAsync(DeviceSerial serial, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 15; attempt++)
        {
            await Task.Delay(500, ct).ConfigureAwait(false);
            var probe = await fastbootClient.GetBootloaderInfoAsync(serial, ct).ConfigureAwait(false);
            if (probe.IsSuccess)
            {
                return true;
            }
        }

        return false;
    }

    private async Task RecordAuditBestEffortAsync(string serial, string targetId, string outcome)
    {
        try
        {
            await firmwareRepository.RecordHistoryAsync(
                new FirmwareHistoryEntry(
                    Guid.NewGuid().ToString("N"),
                    targetId,
                    serial,
                    "Batch Fastboot Flash-All",
                    outcome,
                    timeProvider.GetUtcNow()),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static string? FindFlashAllScript(string safeRoot)
    {
        var sh = Path.Combine(safeRoot, "flash-all.sh");
        if (File.Exists(sh)) return sh;
        var bat = Path.Combine(safeRoot, "flash-all.bat");
        if (File.Exists(bat)) return bat;
        return null;
    }

    private static async Task ParseFlashAllScriptAsync(
        string scriptPath,
        string safeRoot,
        Dictionary<string, string> sidecarHashes,
        List<FastbootBatchStep> steps,
        List<FastbootBatchIssue> issues,
        bool stripUserdataWipeFlag,
        CancellationToken ct)
    {
        var lines = await File.ReadAllLinesAsync(scriptPath, ct).ConfigureAwait(false);
        var order = 0;

        foreach (var rawLine in lines)
        {
            var trimmed = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(trimmed)
                || trimmed.StartsWith('#')
                || trimmed.StartsWith("::", StringComparison.Ordinal)
                || trimmed.StartsWith("REM ", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("@echo", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("echo ", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("echo", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("pause", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("PATH=", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("set ", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("if ", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("fi", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("sleep ", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("ping ", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (ContainsUnquotedShellMetacharacters(trimmed))
            {
                issues.Add(new FastbootBatchIssue(
                    IsBlocking: true,
                    Code: "ShellOperatorBlocked",
                    Message: $"Script line '{trimmed}' contains blocked shell chaining/redirection metacharacters."));
                continue;
            }

            var tokens = TokenizeCommandLine(trimmed);
            if (tokens.Count == 0)
            {
                continue;
            }

            var exeToken = Path.GetFileNameWithoutExtension(tokens[0].Trim('$', '%', '"'));
            if (!exeToken.Equals("fastboot", StringComparison.OrdinalIgnoreCase))
            {
                issues.Add(new FastbootBatchIssue(
                    IsBlocking: false,
                    Code: "NonFastbootScriptLine",
                    Message: $"Ignored non-fastboot script line cleanly: '{trimmed}'."));
                continue;
            }

            var idx = 1;
            var hasBlockedFlag = false;
            while (idx < tokens.Count && tokens[idx].StartsWith('-'))
            {
                var flag = tokens[idx];
                if (flag.Equals("-w", StringComparison.OrdinalIgnoreCase)
                    || flag.Equals("--wipe-userdata", StringComparison.OrdinalIgnoreCase))
                {
                    if (stripUserdataWipeFlag)
                    {
                        issues.Add(new FastbootBatchIssue(
                            IsBlocking: false,
                            Code: "UserdataWipeStripped",
                            Message: $"Stripped destructive wipe flag '{flag}' from '{trimmed}' per Preserve Userdata option."));
                    }
                    else
                    {
                        issues.Add(new FastbootBatchIssue(
                            IsBlocking: true,
                            Code: "DestructiveFlagBlocked",
                            Message: $"Script line '{trimmed}' passes destructive wipe flag '{flag}'; wipe flags are blocked by DroidForge's fail-closed policy."));
                        hasBlockedFlag = true;
                    }
                }
                else if (flag.Equals("--disable-verity", StringComparison.OrdinalIgnoreCase)
                         || flag.Equals("--disable-verification", StringComparison.OrdinalIgnoreCase)
                         || flag.Equals("--force", StringComparison.OrdinalIgnoreCase))
                {
                    issues.Add(new FastbootBatchIssue(
                        IsBlocking: true,
                        Code: "UnsafeFlagBlocked",
                        Message: $"Script line '{trimmed}' passes unsafe flag '{flag}' which weakens verified boot or forces flashing."));
                    hasBlockedFlag = true;
                }
                else if (flag is "-s" or "--slot" && idx + 1 < tokens.Count)
                {
                    idx++;
                }
                else
                {
                    issues.Add(new FastbootBatchIssue(
                        IsBlocking: true,
                        Code: "UnsupportedFlagBlocked",
                        Message: $"Script line '{trimmed}' passes unsupported fastboot flag '{flag}'."));
                    hasBlockedFlag = true;
                }

                idx++;
            }

            if (hasBlockedFlag && idx >= tokens.Count)
            {
                continue;
            }

            if (idx >= tokens.Count)
            {
                continue;
            }

            var verb = tokens[idx].ToLowerInvariant();
            if (verb == "reboot-bootloader"
                || (verb == "reboot" && idx + 1 < tokens.Count && tokens[idx + 1].Equals("bootloader", StringComparison.OrdinalIgnoreCase)))
            {
                order++;
                steps.Add(new FastbootBatchStep(
                    order,
                    $"step-{order}",
                    FastbootBatchStepKind.RebootBootloader,
                    PartitionName: null,
                    ImageRelativePath: null,
                    ResolvedImagePath: null,
                    ExpectedSha256: null,
                    IsAllowlisted: true,
                    IsEnabled: true,
                    Notes: "Reboots bootloader and waits for reconnect."));
            }
            else if (verb == "flash" && idx + 2 < tokens.Count)
            {
                order++;
                var partition = tokens[idx + 1].Trim();
                var relPath = tokens[idx + 2].Trim();
                var allowlisted = FirmwareArchiveInspector.IsAllowlistedPartitionName(partition);
                var (resolved, sha256, fileNote, fileBlocking) = await ResolveAndHashStepFileAsync(safeRoot, relPath, sidecarHashes, ct)
                    .ConfigureAwait(false);

                if (!allowlisted)
                {
                    issues.Add(new FastbootBatchIssue(
                        IsBlocking: true,
                        Code: "NonAllowlistedPartition",
                        Message: $"Script line '{trimmed}' targets partition '{partition}' which is outside DroidForge's safe allowlist."));
                }
                else if (fileBlocking)
                {
                    issues.Add(new FastbootBatchIssue(true, "MissingOrUnsafeImage", fileNote!));
                }

                steps.Add(new FastbootBatchStep(
                    order,
                    $"step-{order}",
                    FastbootBatchStepKind.FlashPartition,
                    PartitionName: partition,
                    ImageRelativePath: relPath,
                    ResolvedImagePath: resolved,
                    ExpectedSha256: sha256,
                    IsAllowlisted: allowlisted && !fileBlocking,
                    IsEnabled: allowlisted && !fileBlocking,
                    Notes: fileNote));
            }
            else if (verb == "update" && idx + 1 < tokens.Count)
            {
                order++;
                var relPath = tokens[idx + 1].Trim();
                var (resolved, sha256, fileNote, fileBlocking) = await ResolveAndHashStepFileAsync(safeRoot, relPath, sidecarHashes, ct)
                    .ConfigureAwait(false);
                if (fileBlocking)
                {
                    issues.Add(new FastbootBatchIssue(true, "MissingOrUnsafeUpdateZip", fileNote!));
                }

                steps.Add(new FastbootBatchStep(
                    order,
                    $"step-{order}",
                    FastbootBatchStepKind.FlashUpdateZip,
                    PartitionName: "update-zip",
                    ImageRelativePath: relPath,
                    ResolvedImagePath: resolved,
                    ExpectedSha256: sha256,
                    IsAllowlisted: !fileBlocking,
                    IsEnabled: !fileBlocking,
                    Notes: fileNote));
            }
            else
            {
                issues.Add(new FastbootBatchIssue(
                    IsBlocking: true,
                    Code: "UnsupportedFastbootDirective",
                    Message: $"Unsupported or destructive fastboot directive blocked: '{trimmed}'."));
            }
        }
    }

    private static async Task DiscoverDirectoryImagesAsync(
        string safeRoot,
        Dictionary<string, string> sidecarHashes,
        List<FastbootBatchStep> steps,
        List<FastbootBatchIssue> issues,
        CancellationToken ct)
    {
        var allImgs = Directory.GetFiles(safeRoot, "*.img", SearchOption.TopDirectoryOnly)
            .OrderBy(p =>
            {
                var part = Path.GetFileNameWithoutExtension(p);
                var pos = Array.FindIndex(PartitionFlashOrder, x => x.Equals(part, StringComparison.OrdinalIgnoreCase));
                return pos >= 0 ? pos : 999;
            })
            .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var order = 0;
        foreach (var img in allImgs)
        {
            var rel = Path.GetFileName(img);
            var part = Path.GetFileNameWithoutExtension(img).ToLowerInvariant();
            var allowlisted = FirmwareArchiveInspector.IsAllowlistedPartitionName(part);
            var (_, sha256, note, blocking) = await ResolveAndHashStepFileAsync(safeRoot, rel, sidecarHashes, ct).ConfigureAwait(false);

            if (!allowlisted)
            {
                issues.Add(new FastbootBatchIssue(
                    IsBlocking: false,
                    Code: "SkippedNonAllowlistedImage",
                    Message: $"Non-allowlisted image '{rel}' left unchecked and excluded from automated batch execution."));
            }
            else if (blocking)
            {
                issues.Add(new FastbootBatchIssue(true, "HashOrPathIssue", note!));
            }

            order++;
            steps.Add(new FastbootBatchStep(
                order,
                $"step-{order}",
                FastbootBatchStepKind.FlashPartition,
                PartitionName: part,
                ImageRelativePath: rel,
                ResolvedImagePath: img,
                ExpectedSha256: sha256,
                IsAllowlisted: allowlisted && !blocking,
                IsEnabled: allowlisted && !blocking,
                Notes: note));
        }

        foreach (var zip in Directory.GetFiles(safeRoot, "*.zip", SearchOption.TopDirectoryOnly).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(zip);
            if (!name.StartsWith("image-", StringComparison.OrdinalIgnoreCase)
                && !name.Equals("update.zip", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var (_, sha256, note, blocking) = await ResolveAndHashStepFileAsync(safeRoot, name, sidecarHashes, ct).ConfigureAwait(false);
            if (blocking)
            {
                issues.Add(new FastbootBatchIssue(true, "UnsafeUpdateZip", note!));
            }

            order++;
            steps.Add(new FastbootBatchStep(
                order,
                $"step-{order}",
                FastbootBatchStepKind.FlashUpdateZip,
                PartitionName: "update-zip",
                ImageRelativePath: name,
                ResolvedImagePath: zip,
                ExpectedSha256: sha256,
                IsAllowlisted: !blocking,
                IsEnabled: !blocking,
                Notes: note));
        }
    }

    private static async Task<(string? ResolvedPath, string? Sha256, string? Note, bool IsBlocking)> ResolveAndHashStepFileAsync(
        string safeRoot,
        string relativePath,
        Dictionary<string, string> sidecarHashes,
        CancellationToken ct)
    {
        var segments = relativePath.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        string? err = null;
        if (segments.Length == 0
            || !LocalDestinationGuard.TryResolveContainedPath(safeRoot, segments, out var resolved, out err)
            || !LocalDestinationGuard.TryEnsureNoReparsePointEscape(safeRoot, resolved, out err))
        {
            return (null, null, err ?? $"Path '{relativePath}' escapes profile root directory.", true);
        }

        if (!File.Exists(resolved))
        {
            return (resolved, null, $"Referenced file missing: '{relativePath}'.", true);
        }

        var computed = await ComputeFileSha256Async(resolved, ct).ConfigureAwait(false);
        var fileName = Path.GetFileName(resolved);
        if (sidecarHashes.TryGetValue(fileName, out var expectedSidecar)
            && !string.Equals(expectedSidecar, computed, StringComparison.OrdinalIgnoreCase))
        {
            return (resolved, computed, $"Sidecar SHA-256 mismatch for '{fileName}'!", true);
        }

        if (resolved.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            var inspection = await FirmwareArchiveInspector.InspectAsync(resolved, ct).ConfigureAwait(false);
            if (inspection.HasUnsafeArchiveEntries)
            {
                return (resolved, computed, $"Unsafe update archive rejected: {string.Join(" ", inspection.Notes)}", true);
            }
        }

        return (resolved, computed, $"SHA-256: {computed[..16]}...", false);
    }

    private static async Task<string> ComputeFileSha256Async(string path, CancellationToken ct)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false));
    }

    private static async Task<Dictionary<string, string>> LoadSidecarSha256MapAsync(string safeRoot, CancellationToken ct)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidateName in new[] { "SHA256SUMS", "SHA256SUMS.txt", "checksums.sha256" })
        {
            var path = Path.Combine(safeRoot, candidateName);
            if (!File.Exists(path))
            {
                continue;
            }

            foreach (var line in await File.ReadAllLinesAsync(path, ct).ConfigureAwait(false))
            {
                var trimmed = line.Trim();
                if (string.IsNullOrWhiteSpace(trimmed) || trimmed.StartsWith('#'))
                {
                    continue;
                }

                var parts = trimmed.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && parts[0].Length == 64 && parts[0].All(Uri.IsHexDigit))
                {
                    var name = Path.GetFileName(parts[^1].TrimStart('*'));
                    map[name] = parts[0].ToLowerInvariant();
                }
            }
        }

        return map;
    }

    private static async Task<(string? Board, string? Bootloader)> ReadAndroidInfoAsync(string safeRoot, CancellationToken ct)
    {
        var path = Path.Combine(safeRoot, "android-info.txt");
        if (!File.Exists(path))
        {
            return (null, null);
        }

        string? board = null;
        string? bootloader = null;
        foreach (var raw in await File.ReadAllLinesAsync(path, ct).ConfigureAwait(false))
        {
            var line = raw.Trim();
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#'))
            {
                continue;
            }

            var stripped = line.StartsWith("require ", StringComparison.OrdinalIgnoreCase)
                ? line["require ".Length..].Trim()
                : line;
            var eq = stripped.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            var key = stripped[..eq].Trim();
            var value = stripped[(eq + 1)..].Trim();
            if (key.Equals("board", StringComparison.OrdinalIgnoreCase))
            {
                board = value;
            }
            else if (key.Equals("version-bootloader", StringComparison.OrdinalIgnoreCase))
            {
                bootloader = value;
            }
        }

        return (board, bootloader);
    }

    private static List<string> TokenizeCommandLine(string line)
    {
        var tokens = new List<string>();
        var current = new System.Text.StringBuilder();
        var inQuotes = false;

        foreach (var ch in line)
        {
            if (ch == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (char.IsWhiteSpace(ch) && !inQuotes)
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

    private async Task<Result<string>> ExecuteStagedFastbootStepAsync(
        DeviceSerial serialObj,
        FastbootBatchStep step,
        string sourcePath,
        CancellationToken ct)
    {
        var stageDir = Path.Combine(Path.GetTempPath(), "DroidForge", "fw-stage");
        Directory.CreateDirectory(stageDir);
        if (!OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(stageDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); } catch { }
        }

        var ext = Path.GetExtension(sourcePath);
        var stageName = $"{Guid.NewGuid():N}{ext}";
        if (!LocalDestinationGuard.TryResolveContainedPath(stageDir, [stageName], out var stagedPath, out var stageErr)
            || !LocalDestinationGuard.TryEnsureNoReparsePointEscape(stageDir, stagedPath, out stageErr))
        {
            return Result<string>.Failure(ErrorCode.ValidationFailed, stageErr ?? "Batch Fastboot staging directory failed safety validation.");
        }

        FileStream? readLockHandle = null;
        try
        {
            await using (var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024, useAsync: true))
            await using (var dst = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 256 * 1024, useAsync: true))
            {
                await src.CopyToAsync(dst, ct).ConfigureAwait(false);
            }

            readLockHandle = new FileStream(stagedPath, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024, useAsync: true);
            var shaNow = Convert.ToHexStringLower(await SHA256.HashDataAsync(readLockHandle, ct).ConfigureAwait(false));
            if (!string.Equals(shaNow, step.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                return Result<string>.Failure(
                    ErrorCode.VerificationFailed,
                    $"SHA-256 changed before flashing '{step.ImageRelativePath}' (anti-TOCTOU abort).");
            }

            if (step.Kind == FastbootBatchStepKind.FlashUpdateZip)
            {
                var inspection = await FirmwareArchiveInspector.InspectAsync(stagedPath, ct).ConfigureAwait(false);
                if (inspection.HasUnsafeArchiveEntries)
                {
                    return Result<string>.Failure(ErrorCode.ValidationFailed, "Update ZIP failed safety inspection.");
                }

                return await flashClient.FlashUpdateZipAsync(serialObj, stagedPath, ct).ConfigureAwait(false);
            }

            return await flashClient.FlashPartitionAsync(serialObj, step.PartitionName!, stagedPath, ct).ConfigureAwait(false);
        }
        finally
        {
            if (readLockHandle is not null)
            {
                await readLockHandle.DisposeAsync().ConfigureAwait(false);
            }

            try { File.Delete(stagedPath); } catch { }
        }
    }

    private static bool IsValidSha256Hex(string? sha256) =>
        !string.IsNullOrWhiteSpace(sha256)
        && sha256.Trim().Length == 64
        && sha256.Trim().All(Uri.IsHexDigit);

    private static bool ContainsUnquotedShellMetacharacters(string line)
    {
        var inQuotes = false;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (ch == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }

            if (inQuotes)
            {
                continue;
            }

            if (ch is ';' or '|' or '>' or '<' or '`')
            {
                return true;
            }

            if (ch == '&' && i + 1 < line.Length && line[i + 1] == '&')
            {
                return true;
            }

            if (ch == '$' && i + 1 < line.Length && line[i + 1] == '(')
            {
                return true;
            }
        }

        return false;
    }
}
