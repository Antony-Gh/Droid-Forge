using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using Microsoft.Extensions.Logging;

namespace DroidForge.Application.Services;

public sealed record FleetDeviceResult(
    string Serial,
    string MaskedSerial,
    string DeviceIdentity,
    string DisplayName,
    bool PreScreenPassed,
    int AppliedActions,
    int SkippedActions,
    int FailedActions,
    string Summary,
    IReadOnlyList<string> Errors);

public sealed record FleetRunReport(
    Guid BatchId,
    string ProfileName,
    DateTimeOffset StartedAt,
    DateTimeOffset CompletedAt,
    IReadOnlyList<FleetDeviceResult> Devices)
{
    public int SucceededDevices => Devices.Count(d => d.PreScreenPassed && d.FailedActions == 0);

    public int FailedOrBlockedDevices => Devices.Count - SucceededDevices;
}

public interface IFleetExecutionService
{
    Task<Result<FleetRunReport>> ExecuteProfileAsync(
        DeviceProfile profile,
        IReadOnlyList<AndroidDevice> targetDevices,
        bool maskSerialsInReport = false,
        CancellationToken cancellationToken = default);

    Task<Result> RollbackUndoRecordAsync(Guid undoRecordId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<UndoRecord>> GetRecentUndoRecordsAsync(string? deviceIdentity = null, int limit = 100, CancellationToken cancellationToken = default);

    string ExportReportJson(FleetRunReport report);

    string ExportReportCsv(FleetRunReport report) => string.Empty;
}

/// <summary>
/// Pre-screens multi-device fleets, applies validated <see cref="DeviceProfile"/> mutations deterministically
/// via <see cref="IAdbPackageClient"/>, journals every change to SQLite <see cref="IUndoJournalRepository"/>,
/// and supports deterministic rollback per recorded mutation.
/// </summary>
public sealed class FleetExecutionService(
    IAdbPackageClient packageClient,
    IDeviceRegistry deviceRegistry,
    IUndoJournalRepository undoRepository,
    IOemCatalogService catalogService,
    ILogger<FleetExecutionService> logger,
    TimeProvider? timeProvider = null) : IFleetExecutionService
{
    private static readonly JsonSerializerOptions ReportJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public async Task<Result<FleetRunReport>> ExecuteProfileAsync(
        DeviceProfile profile,
        IReadOnlyList<AndroidDevice> targetDevices,
        bool maskSerialsInReport = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(targetDevices);

        var validation = DeviceProfileSerializer.Validate(profile, catalogService);
        if (!validation.IsSuccess)
        {
            return Result<FleetRunReport>.Failure(validation.Error);
        }

        if (targetDevices.Count == 0)
        {
            return Result<FleetRunReport>.Failure(ErrorCode.ValidationFailed, "Select at least one online ADB device to execute a fleet profile.");
        }

        var batchId = Guid.NewGuid();
        var startedAt = _timeProvider.GetUtcNow();
        var results = new List<FleetDeviceResult>(targetDevices.Count);

        foreach (var device in targetDevices)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var deviceResult = await ExecuteSingleDeviceAsync(batchId, profile, device, maskSerialsInReport, cancellationToken)
                .ConfigureAwait(false);
            results.Add(deviceResult);
        }

        var report = new FleetRunReport(
            batchId,
            profile.Name,
            startedAt,
            _timeProvider.GetUtcNow(),
            results);

        logger.LogInformation(
            "Fleet run {BatchId} ({ProfileName}) completed: {Succeeded}/{Total} devices clean.",
            batchId,
            profile.Name,
            report.SucceededDevices,
            report.Devices.Count);

        return Result<FleetRunReport>.Success(report);
    }

    public async Task<Result> RollbackUndoRecordAsync(Guid undoRecordId, CancellationToken cancellationToken = default)
    {
        var record = await undoRepository.GetAsync(undoRecordId, cancellationToken).ConfigureAwait(false);
        if (record is null)
        {
            return Result.Failure(ErrorCode.StorageError, $"Undo record '{undoRecordId}' was not found.");
        }

        if (record.IsRolledBack)
        {
            return Result.Failure(ErrorCode.ValidationFailed, $"Undo record '{undoRecordId}' was already rolled back at {record.RolledBackAt:u}.");
        }

        var device = deviceRegistry.Devices.FirstOrDefault(d =>
            d.Status == DeviceStatus.Online && d.Mode == DeviceMode.System && (string.Equals(d.Serial, record.DeviceSerial, StringComparison.Ordinal)
                || string.Equals(DeviceIdentityHasher.Compute(d), record.DeviceIdentity, StringComparison.Ordinal)));

        if (device is null || !DeviceSerial.TryCreate(device.Serial, out var parsedSerial))
        {
            return Result.Failure(
                ErrorCode.DeviceOffline,
                $"Target device '{record.DeviceSerial}' must be online in ADB System mode to roll back '{record.Target}'.");
        }

        var serial = parsedSerial!.Value;
        Result rollbackRes;
        switch (record.ActionKind)
        {
            case UndoActionKind.DisablePackage:
            {
                if (!AndroidPackageName.TryCreate(record.Target, out var pkg, out _))
                {
                    return Result.Failure(ErrorCode.ValidationFailed, $"Invalid package name '{record.Target}' in undo record.");
                }

                rollbackRes = await packageClient.SetPackageEnabledAsync(serial, pkg.Value, enabled: true, cancellationToken).ConfigureAwait(false);
                break;
            }
            case UndoActionKind.EnablePackage:
            {
                if (!AndroidPackageName.TryCreate(record.Target, out var pkg, out _))
                {
                    return Result.Failure(ErrorCode.ValidationFailed, $"Invalid package name '{record.Target}' in undo record.");
                }

                rollbackRes = await packageClient.SetPackageEnabledAsync(serial, pkg.Value, enabled: false, cancellationToken).ConfigureAwait(false);
                break;
            }
            case UndoActionKind.GrantPermission:
            case UndoActionKind.RevokePermission:
            {
                var parts = record.Target.Split('|', 2, StringSplitOptions.TrimEntries);
                if (parts.Length != 2 || !AndroidPackageName.TryCreate(parts[0], out var pkg, out _))
                {
                    return Result.Failure(ErrorCode.ValidationFailed, $"Invalid permission target '{record.Target}' in undo record.");
                }

                rollbackRes = record.ActionKind == UndoActionKind.RevokePermission
                    ? await packageClient.GrantPermissionAsync(serial, pkg.Value, parts[1], cancellationToken).ConfigureAwait(false)
                    : await packageClient.RevokePermissionAsync(serial, pkg.Value, parts[1], cancellationToken).ConfigureAwait(false);
                break;
            }
            case UndoActionKind.UninstallSystemPackage:
            {
                if (!AndroidPackageName.TryCreate(record.Target, out var pkg, out _))
                {
                    return Result.Failure(ErrorCode.ValidationFailed, $"Invalid package name '{record.Target}' in undo record.");
                }

                rollbackRes = await packageClient.RestoreSystemPackageAsync(serial, pkg.Value, cancellationToken).ConfigureAwait(false);
                break;
            }
            default:
                return Result.Failure(ErrorCode.CommandFailed, $"Unsupported undo action kind '{record.ActionKind}'.");
        }

        if (!rollbackRes.IsSuccess)
        {
            return rollbackRes;
        }

        await undoRepository.MarkRolledBackAsync(record.Id, _timeProvider.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        return Result.Success();
    }

    public Task<IReadOnlyList<UndoRecord>> GetRecentUndoRecordsAsync(
        string? deviceIdentity = null,
        int limit = 100,
        CancellationToken cancellationToken = default) =>
        undoRepository.GetRecentAsync(deviceIdentity, limit, cancellationToken);

    public string ExportReportJson(FleetRunReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        return JsonSerializer.Serialize(report, ReportJsonOptions);
    }

    public string ExportReportCsv(FleetRunReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var sb = new StringBuilder();
        CsvWriterHelper.AppendCsvRow(
            sb,
            "BatchId",
            "ProfileName",
            "StartedAtUtc",
            "CompletedAtUtc",
            "DeviceSerial",
            "DeviceIdentity",
            "DisplayName",
            "PreScreenPassed",
            "AppliedActions",
            "SkippedActions",
            "FailedActions",
            "Summary",
            "Errors");

        var batchStr = report.BatchId.ToString("D");
        var startedStr = report.StartedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        var completedStr = report.CompletedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

        foreach (var d in report.Devices)
        {
            CsvWriterHelper.AppendCsvRow(
                sb,
                batchStr,
                report.ProfileName,
                startedStr,
                completedStr,
                d.Serial,
                d.DeviceIdentity,
                d.DisplayName,
                d.PreScreenPassed ? "true" : "false",
                d.AppliedActions.ToString(CultureInfo.InvariantCulture),
                d.SkippedActions.ToString(CultureInfo.InvariantCulture),
                d.FailedActions.ToString(CultureInfo.InvariantCulture),
                d.Summary,
                d.Errors.Count > 0 ? string.Join("; ", d.Errors) : string.Empty);
        }

        return sb.ToString();
    }

    private async Task<FleetDeviceResult> ExecuteSingleDeviceAsync(
        Guid batchId,
        DeviceProfile profile,
        AndroidDevice device,
        bool maskSerialsInReport,
        CancellationToken cancellationToken)
    {
        var masked = SerialMasker.Mask(device.Serial);
        var reportedSerial = maskSerialsInReport ? masked : device.Serial;
        var identity = DeviceIdentityHasher.Compute(device);

        if (device.Engine != DeviceEngine.Adb || device.Status != DeviceStatus.Online || device.Mode != DeviceMode.System)
        {
            return new FleetDeviceResult(
                reportedSerial,
                masked,
                identity,
                device.DisplayName,
                PreScreenPassed: false,
                0,
                0,
                1,
                $"Pre-screen failed: device is {device.Status} ({device.Mode}). Requires Online ADB System mode.",
                [$"Device not eligible: {device.Status}/{device.Mode}"]);
        }

        if (profile.TargetManufacturers.Count > 0)
        {
            var mfg = device.Info?.Manufacturer ?? string.Empty;
            var matchesMfg = profile.TargetManufacturers.Any(m =>
                !string.IsNullOrWhiteSpace(m) && mfg.Contains(m.Trim(), StringComparison.OrdinalIgnoreCase));
            if (!matchesMfg)
            {
                return new FleetDeviceResult(
                    reportedSerial,
                    masked,
                    identity,
                    device.DisplayName,
                    PreScreenPassed: false,
                    0,
                    0,
                    0,
                    $"Skipped by targetManufacturers guard (device manufacturer: '{mfg}').",
                    []);
            }
        }

        if (!DeviceSerial.TryCreate(device.Serial, out var parsedSerial))
        {
            return new FleetDeviceResult(reportedSerial, masked, identity, device.DisplayName, false, 0, 0, 1, "Invalid serial.", ["Invalid serial"]);
        }

        var serial = parsedSerial.Value;

        var listRes = await packageClient.ListPackagesAsync(serial, device.Info?.SdkLevel, cancellationToken).ConfigureAwait(false);
        if (!listRes.IsSuccess)
        {
            return new FleetDeviceResult(
                reportedSerial,
                masked,
                identity,
                device.DisplayName,
                PreScreenPassed: false,
                0,
                0,
                1,
                $"Failed to enumerate packages: {listRes.Error.Message}",
                [listRes.Error.Message]);
        }

        var installedMap = listRes.Value.ToDictionary(p => p.PackageName.Value, StringComparer.OrdinalIgnoreCase);
        var applied = 0;
        var skipped = 0;
        var failed = 0;
        var errors = new List<string>();

        foreach (var rawPkg in profile.DisablePackages)
        {
            if (!installedMap.TryGetValue(rawPkg, out var pkg) || pkg.IsProtectedSystemPackage)
            {
                skipped++;
                continue;
            }

            if (pkg.IsDisabled)
            {
                skipped++;
                continue;
            }

            var res = await packageClient.SetPackageEnabledAsync(serial, pkg.PackageName, enabled: false, cancellationToken).ConfigureAwait(false);
            if (res.IsSuccess)
            {
                applied++;
                await RecordUndoQuietlyAsync(
                    batchId,
                    identity,
                    device.Serial,
                    UndoActionKind.DisablePackage,
                    pkg.PackageName.Value,
                    "Enabled",
                    "Disabled",
                    $"Profile '{profile.Name}'",
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                failed++;
                errors.Add($"Disable {rawPkg}: {res.Error.Message}");
            }
        }

        foreach (var rawPkg in profile.EnablePackages)
        {
            if (!installedMap.TryGetValue(rawPkg, out var pkg) || !pkg.IsDisabled)
            {
                skipped++;
                continue;
            }

            var res = await packageClient.SetPackageEnabledAsync(serial, pkg.PackageName, enabled: true, cancellationToken).ConfigureAwait(false);
            if (res.IsSuccess)
            {
                applied++;
                await RecordUndoQuietlyAsync(
                    batchId,
                    identity,
                    device.Serial,
                    UndoActionKind.EnablePackage,
                    pkg.PackageName.Value,
                    "Disabled",
                    "Enabled",
                    $"Profile '{profile.Name}'",
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                failed++;
                errors.Add($"Enable {rawPkg}: {res.Error.Message}");
            }
        }

        foreach (var rule in profile.GrantPermissions)
        {
            if (!installedMap.TryGetValue(rule.PackageName, out var pkg))
            {
                skipped++;
                continue;
            }

            var res = await packageClient.GrantPermissionAsync(serial, pkg.PackageName, rule.Permission, cancellationToken)
                .ConfigureAwait(false);
            if (res.IsSuccess)
            {
                applied++;
                await RecordUndoQuietlyAsync(
                    batchId,
                    identity,
                    device.Serial,
                    UndoActionKind.GrantPermission,
                    $"{pkg.PackageName.Value}|{rule.Permission.Trim()}",
                    "Denied",
                    "Granted",
                    $"Profile '{profile.Name}'",
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                failed++;
                errors.Add($"Grant {rule.PackageName} {rule.Permission}: {res.Error.Message}");
            }
        }

        foreach (var rule in profile.RevokePermissions)
        {
            if (!installedMap.TryGetValue(rule.PackageName, out var pkg))
            {
                skipped++;
                continue;
            }

            var res = await packageClient.RevokePermissionAsync(serial, pkg.PackageName, rule.Permission, cancellationToken)
                .ConfigureAwait(false);
            if (res.IsSuccess)
            {
                applied++;
                await RecordUndoQuietlyAsync(
                    batchId,
                    identity,
                    device.Serial,
                    UndoActionKind.RevokePermission,
                    $"{pkg.PackageName.Value}|{rule.Permission.Trim()}",
                    "Granted",
                    "Denied",
                    $"Profile '{profile.Name}'",
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                failed++;
                errors.Add($"Revoke {rule.PackageName} {rule.Permission}: {res.Error.Message}");
            }
        }

        return new FleetDeviceResult(
            reportedSerial,
            masked,
            identity,
            device.DisplayName,
            PreScreenPassed: true,
            applied,
            skipped,
            failed,
            $"{applied} applied, {skipped} skipped, {failed} failed",
            errors);
    }

    private async Task RecordUndoQuietlyAsync(
        Guid batchId,
        string identity,
        string serial,
        UndoActionKind actionKind,
        string target,
        string previousState,
        string appliedState,
        string notes,
        CancellationToken cancellationToken)
    {
        try
        {
            await undoRepository.RecordAsync(
                new UndoRecord
                {
                    Id = Guid.NewGuid(),
                    BatchId = batchId,
                    DeviceIdentity = identity,
                    DeviceSerial = serial,
                    ActionKind = actionKind,
                    Target = target,
                    PreviousState = previousState,
                    AppliedState = appliedState,
                    Notes = notes,
                    RecordedAt = _timeProvider.GetUtcNow(),
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not persist undo record for {Target}.", target);
        }
    }
}
