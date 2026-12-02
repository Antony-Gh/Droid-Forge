using DroidForge.Application.Operations;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using Microsoft.Extensions.Logging;

namespace DroidForge.Application.Services;

public interface IFirmwareCenterService
{
    Task<Result<IReadOnlyList<FirmwarePackageRecord>>> ListPackagesAsync(CancellationToken cancellationToken = default);

    Task<Result<IReadOnlyList<FirmwareHistoryEntry>>> GetHistoryAsync(string? packageId = null, CancellationToken cancellationToken = default);

    Task<Result<(FirmwarePackageRecord Record, FirmwareArchiveInspection Inspection)>> ImportPackageAsync(
        FirmwareImportRequest request,
        CancellationToken cancellationToken = default);

    Task<Result<FirmwareArchiveInspection>> InspectAndVerifyPackageAsync(
        string packageId,
        CancellationToken cancellationToken = default);

    Task<Result<FirmwareCompatibilityReport>> ValidateCompatibilityAsync(
        string serial,
        string packageId,
        CancellationToken cancellationToken = default);

    Task<Result<string>> FlashVerifiedPackageAsync(
        string serial,
        string packageId,
        bool isAdvancedMode,
        CancellationToken cancellationToken = default);

    Task<Result> DeletePackageAsync(string packageId, CancellationToken cancellationToken = default);
}

public sealed class FirmwareCenterService(
    IFirmwareRepository repository,
    IFastbootFlashClient flashClient,
    IDeviceRegistry deviceRegistry,
    IOperationEngine operationEngine,
    TimeProvider timeProvider,
    ILogger<FirmwareCenterService> logger) : IFirmwareCenterService
{
    public async Task<Result<IReadOnlyList<FirmwarePackageRecord>>> ListPackagesAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return Result<IReadOnlyList<FirmwarePackageRecord>>.Success(await repository.GetAllPackagesAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to list firmware library.");
            return Result<IReadOnlyList<FirmwarePackageRecord>>.Failure(ErrorCode.StorageError, "Failed to read firmware library.", ex.Message);
        }
    }

    public async Task<Result<IReadOnlyList<FirmwareHistoryEntry>>> GetHistoryAsync(string? packageId = null, CancellationToken cancellationToken = default)
    {
        try
        {
            return Result<IReadOnlyList<FirmwareHistoryEntry>>.Success(await repository.GetHistoryAsync(packageId, 100, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception ex)
        {
            return Result<IReadOnlyList<FirmwareHistoryEntry>>.Failure(ErrorCode.StorageError, "Failed to read firmware history.", ex.Message);
        }
    }

    public async Task<Result<(FirmwarePackageRecord Record, FirmwareArchiveInspection Inspection)>> ImportPackageAsync(
        FirmwareImportRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ArchivePath) || !File.Exists(request.ArchivePath))
        {
            return Result<(FirmwarePackageRecord, FirmwareArchiveInspection)>.Failure(ErrorCode.ValidationFailed, "Firmware archive file not found on disk.");
        }

        if (string.IsNullOrWhiteSpace(request.Manufacturer) || string.IsNullOrWhiteSpace(request.Model))
        {
            return Result<(FirmwarePackageRecord, FirmwareArchiveInspection)>.Failure(ErrorCode.ValidationFailed, "Manufacturer and Model are required to register a firmware package.");
        }

        var def = new OperationDefinition<(FirmwarePackageRecord, FirmwareArchiveInspection)>
        {
            Name = $"Import firmware archive ({Path.GetFileName(request.ArchivePath)})",
            Category = OperationCategory.Firmware,
            Risk = RiskLevel.None,
            LockMode = DeviceLockMode.None,
            ExecuteAsync = async ctx =>
            {
                ctx.ReportProgress(0.25, "Computing SHA-256 checksum & inspecting archive manifest...");
                var inspection = await FirmwareArchiveInspector.InspectAsync(request.ArchivePath, ctx.CancellationToken).ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(request.ExpectedSha256))
                {
                    var expectedClean = request.ExpectedSha256.Trim().ToLowerInvariant();
                    if (!string.Equals(inspection.ComputedSha256, expectedClean, StringComparison.OrdinalIgnoreCase))
                    {
                        return Result<(FirmwarePackageRecord, FirmwareArchiveInspection)>.Failure(
                            ErrorCode.VerificationFailed,
                            $"SHA-256 mismatch! Expected {expectedClean[..Math.Min(16, expectedClean.Length)]}... but computed {inspection.ComputedSha256[..16]}...");
                    }
                }

                var build = !string.IsNullOrWhiteSpace(request.BuildNumber)
                    ? request.BuildNumber.Trim()
                    : (inspection.DetectedBuild ?? Path.GetFileNameWithoutExtension(request.ArchivePath));

                var now = timeProvider.GetUtcNow();
                var record = new FirmwarePackageRecord(
                    Id: Guid.NewGuid().ToString("N"),
                    Manufacturer: request.Manufacturer.Trim(),
                    Model: request.Model.Trim(),
                    HardwareVariant: string.IsNullOrWhiteSpace(request.HardwareVariant) ? inspection.DetectedBoard : request.HardwareVariant.Trim(),
                    Region: string.IsNullOrWhiteSpace(request.Region) ? null : request.Region.Trim(),
                    BuildNumber: build,
                    ArchivePath: request.ArchivePath,
                    SizeBytes: inspection.SizeBytes,
                    Sha256: inspection.ComputedSha256,
                    ImportedAt: now);

                await repository.UpsertPackageAsync(record, ctx.CancellationToken).ConfigureAwait(false);
                await repository.RecordHistoryAsync(
                    new FirmwareHistoryEntry(Guid.NewGuid().ToString("N"), record.Id, "HOST", "Import & SHA-256 Verify", "Success", now),
                    ctx.CancellationToken).ConfigureAwait(false);

                ctx.ReportProgress(1.0, "Firmware package registered and verified.");
                return Result<(FirmwarePackageRecord, FirmwareArchiveInspection)>.Success((record, inspection));
            },
        };

        var (_, outcome) = await operationEngine.RunAsync(def, cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    public async Task<Result<FirmwareArchiveInspection>> InspectAndVerifyPackageAsync(
        string packageId,
        CancellationToken cancellationToken = default)
    {
        var pkg = await repository.GetPackageByIdAsync(packageId, cancellationToken).ConfigureAwait(false);
        if (pkg is null)
        {
            return Result<FirmwareArchiveInspection>.Failure(ErrorCode.ValidationFailed, "Firmware package not found in library.");
        }

        if (!File.Exists(pkg.ArchivePath))
        {
            return Result<FirmwareArchiveInspection>.Failure(ErrorCode.ValidationFailed, $"Firmware archive missing from disk: {pkg.ArchivePath}");
        }

        var inspection = await FirmwareArchiveInspector.InspectAsync(pkg.ArchivePath, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(inspection.ComputedSha256, pkg.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            return Result<FirmwareArchiveInspection>.Failure(
                ErrorCode.VerificationFailed,
                "Archive SHA-256 no longer matches the checksum recorded at import! File may be corrupted or altered.");
        }

        return Result<FirmwareArchiveInspection>.Success(inspection);
    }

    public async Task<Result<FirmwareCompatibilityReport>> ValidateCompatibilityAsync(
        string serial,
        string packageId,
        CancellationToken cancellationToken = default)
    {
        var pkg = await repository.GetPackageByIdAsync(packageId, cancellationToken).ConfigureAwait(false);
        if (pkg is null)
        {
            return Result<FirmwareCompatibilityReport>.Failure(ErrorCode.ValidationFailed, "Firmware package not found.");
        }

        var device = deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, serial, StringComparison.Ordinal));
        var checks = new List<FirmwareCompatibilityCheck>(11);

        // 1. Archive presence
        var fileExists = File.Exists(pkg.ArchivePath);
        checks.Add(new FirmwareCompatibilityCheck(1, "Local Archive Exists", fileExists ? FirmwareCheckStatus.Pass : FirmwareCheckStatus.Block,
            fileExists ? $"{Path.GetFileName(pkg.ArchivePath)} ({pkg.SizeBytes:N0} B)" : "Archive missing on host disk."));

        // 2. SHA-256 integrity
        FirmwareArchiveInspection? inspection = null;
        if (fileExists)
        {
            inspection = await FirmwareArchiveInspector.InspectAsync(pkg.ArchivePath, cancellationToken).ConfigureAwait(false);
            var shaOk = string.Equals(inspection.ComputedSha256, pkg.Sha256, StringComparison.OrdinalIgnoreCase);
            checks.Add(new FirmwareCompatibilityCheck(2, "SHA-256 Integrity Check", shaOk ? FirmwareCheckStatus.Pass : FirmwareCheckStatus.Block,
                shaOk ? $"Verified ({pkg.Sha256[..16]}...)" : "SHA-256 mismatch against recorded import checksum."));
        }
        else
        {
            checks.Add(new FirmwareCompatibilityCheck(2, "SHA-256 Integrity Check", FirmwareCheckStatus.Block, "Cannot hash missing archive."));
        }

        // 3. Manifest & Partition structure
        var validStructure = inspection is not null && inspection.Kind is FirmwareArchiveKind.FastbootUpdateZip or FirmwareArchiveKind.SinglePartitionImage or FirmwareArchiveKind.OtaPayloadZip;
        var hasDisallowedSingle = inspection?.Kind == FirmwareArchiveKind.SinglePartitionImage && inspection.Partitions.Any(p => !p.IsAllowlistedPartition);
        checks.Add(new FirmwareCompatibilityCheck(3, "Archive Structure & Allowlist",
            !validStructure || hasDisallowedSingle ? FirmwareCheckStatus.Block : FirmwareCheckStatus.Pass,
            hasDisallowedSingle
                ? "Single partition image targets a non-allowlisted sensitive partition."
                : validStructure
                    ? $"{inspection!.Kind} ({inspection.Partitions.Count} partition image(s))"
                    : "Unrecognized archive format (no android-info.txt, payload.bin, or .img)."));

        // 4. Target device bound & online
        var deviceOnline = device is not null && device.Status == DeviceStatus.Online;
        checks.Add(new FirmwareCompatibilityCheck(4, "Target Device Connected", deviceOnline ? FirmwareCheckStatus.Pass : FirmwareCheckStatus.Block,
            deviceOnline ? $"Bound to {device!.DisplayName} ({device.Serial})" : "Target device is not online."));

        // 5. Manufacturer match
        var deviceMfr = device?.Info?.Manufacturer;
        if (string.IsNullOrWhiteSpace(deviceMfr))
        {
            checks.Add(new FirmwareCompatibilityCheck(5, "Manufacturer Match", FirmwareCheckStatus.Warning,
                $"Device manufacturer unavailable in {device?.Mode.ToString() ?? "Offline"} mode (package: {pkg.Manufacturer}). Verify manually."));
        }
        else if (deviceMfr.Equals(pkg.Manufacturer, StringComparison.OrdinalIgnoreCase))
        {
            checks.Add(new FirmwareCompatibilityCheck(5, "Manufacturer Match", FirmwareCheckStatus.Pass, $"Matched '{deviceMfr}'."));
        }
        else
        {
            checks.Add(new FirmwareCompatibilityCheck(5, "Manufacturer Match", FirmwareCheckStatus.Block,
                $"Mismatch: device is '{deviceMfr}' but firmware is for '{pkg.Manufacturer}'."));
        }

        // 6. Exact Model / Board / Product match
        var deviceProduct = device?.FastbootInfo?.Product ?? device?.ListingDevice ?? device?.Info?.Model ?? device?.ListingProduct ?? device?.ListingModel;
        var pkgModelOrBoard = inspection?.DetectedBoard ?? pkg.Model;
        if (string.IsNullOrWhiteSpace(deviceProduct))
        {
            checks.Add(new FirmwareCompatibilityCheck(6, "Exact Model / Board Match", FirmwareCheckStatus.Block,
                "Device model/product identifier unavailable — cannot safely verify cross-device match."));
        }
        else if (MatchesDeviceIdentity(deviceProduct, pkg.Model, inspection?.DetectedBoard, device?.Info?.Model))
        {
            checks.Add(new FirmwareCompatibilityCheck(6, "Exact Model / Board Match", FirmwareCheckStatus.Pass,
                $"Device '{deviceProduct}' matches package '{pkgModelOrBoard}'."));
        }
        else
        {
            checks.Add(new FirmwareCompatibilityCheck(6, "Exact Model / Board Match", FirmwareCheckStatus.Block,
                $"Cross-device flash blocked: device reports '{deviceProduct}', package targets '{pkg.Model}'" +
                (string.IsNullOrWhiteSpace(inspection?.DetectedBoard) ? "." : $" (board '{inspection.DetectedBoard}').")));
        }

        // 7. Hardware variant check
        var deviceVariant = device?.FastbootInfo?.Variant ?? device?.Info?.Hardware;
        if (string.IsNullOrWhiteSpace(pkg.HardwareVariant) || string.IsNullOrWhiteSpace(deviceVariant))
        {
            checks.Add(new FirmwareCompatibilityCheck(7, "Hardware Variant", FirmwareCheckStatus.Warning,
                $"Hardware variant check advisory (device: {deviceVariant ?? "Unavailable"}, package: {pkg.HardwareVariant ?? "Unspecified"})."));
        }
        else if (deviceVariant.Contains(pkg.HardwareVariant, StringComparison.OrdinalIgnoreCase)
                 || pkg.HardwareVariant.Contains(deviceVariant, StringComparison.OrdinalIgnoreCase))
        {
            checks.Add(new FirmwareCompatibilityCheck(7, "Hardware Variant", FirmwareCheckStatus.Pass, $"Variant matched ({deviceVariant})."));
        }
        else
        {
            checks.Add(new FirmwareCompatibilityCheck(7, "Hardware Variant", FirmwareCheckStatus.Block,
                $"Variant mismatch: device '{deviceVariant}' vs package '{pkg.HardwareVariant}'."));
        }

        // 8. Carrier / Region check
        checks.Add(new FirmwareCompatibilityCheck(8, "Carrier / Region / SKU",
            string.IsNullOrWhiteSpace(pkg.Region) ? FirmwareCheckStatus.Warning : FirmwareCheckStatus.Pass,
            string.IsNullOrWhiteSpace(pkg.Region) ? "No region tag recorded; confirm carrier/region compatibility before flashing." : $"Recorded region/SKU: {pkg.Region}."));

        // 9. Anti-rollback / Security patch downgrade protection
        var devPatch = device?.Info?.SecurityPatch;
        var pkgPatch = inspection?.DetectedSecurityPatch;
        if (!string.IsNullOrWhiteSpace(devPatch) && !string.IsNullOrWhiteSpace(pkgPatch)
            && DateTimeOffset.TryParse(devPatch, out var dDate) && DateTimeOffset.TryParse(pkgPatch, out var pDate))
        {
            if (pDate < dDate)
            {
                checks.Add(new FirmwareCompatibilityCheck(9, "Anti-Rollback / Patch Level", FirmwareCheckStatus.Block,
                    $"Downgrade blocked: package security patch ({pkgPatch}) is older than device ({devPatch})."));
            }
            else
            {
                checks.Add(new FirmwareCompatibilityCheck(9, "Anti-Rollback / Patch Level", FirmwareCheckStatus.Pass,
                    $"Package patch ({pkgPatch}) >= device patch ({devPatch})."));
            }
        }
        else
        {
            checks.Add(new FirmwareCompatibilityCheck(9, "Anti-Rollback / Patch Level", FirmwareCheckStatus.Warning,
                "Anti-rollback index cannot be read offline; ensure package is same or newer build than installed firmware."));
        }

        // 10. Battery safety threshold (>= 50%)
        var batteryPct = device?.Info?.Battery?.Percent;
        if (batteryPct is { } pct)
        {
            checks.Add(new FirmwareCompatibilityCheck(10, "Battery Charge (>= 50%)",
                pct >= 50 ? FirmwareCheckStatus.Pass : FirmwareCheckStatus.Block,
                pct >= 50 ? $"Battery at {pct}% (safe threshold met)." : $"Battery at {pct}% — charge to at least 50% before flashing."));
        }
        else
        {
            checks.Add(new FirmwareCompatibilityCheck(10, "Battery Charge (>= 50%)", FirmwareCheckStatus.Warning,
                "Battery level unavailable in Fastboot mode; ensure device is charged above 50% and on reliable USB power."));
        }

        // 11. Bootloader & transport state
        if (inspection?.Kind == FirmwareArchiveKind.OtaPayloadZip)
        {
            checks.Add(new FirmwareCompatibilityCheck(11, "Bootloader & Transport State", FirmwareCheckStatus.Block,
                "OTA payload.bin archives must be flashed via authorized ADB Sideload in Recovery Center, not Fastboot."));
        }
        else if (device?.Engine == DeviceEngine.Fastboot && device.Mode is DeviceMode.Bootloader or DeviceMode.Fastbootd)
        {
            var lockState = device.FastbootInfo?.LockState ?? BootloaderLockState.Unknown;
            checks.Add(new FirmwareCompatibilityCheck(11, "Bootloader & Transport State",
                lockState == BootloaderLockState.Unlocked ? FirmwareCheckStatus.Pass : FirmwareCheckStatus.Block,
                lockState == BootloaderLockState.Unlocked
                    ? $"Device in {device.Mode} with Unlocked bootloader."
                    : $"Fastboot flashing blocked: bootloader lock state is '{lockState}' (must be Unlocked)."));
        }
        else
        {
            checks.Add(new FirmwareCompatibilityCheck(11, "Bootloader & Transport State", FirmwareCheckStatus.Block,
                $"Device must be in Bootloader/Fastbootd mode for Fastboot flashing (current: {device?.Mode.ToString() ?? "Disconnected"})."));
        }

        var passCount = checks.Count(c => c.Status == FirmwareCheckStatus.Pass);
        var warnCount = checks.Count(c => c.Status == FirmwareCheckStatus.Warning);
        var blockCount = checks.Count(c => c.Status == FirmwareCheckStatus.Block);
        var report = new FirmwareCompatibilityReport(
            PackageId: pkg.Id,
            DeviceSerial: serial,
            CanFlash: blockCount == 0,
            PassCount: passCount,
            WarningCount: warnCount,
            BlockCount: blockCount,
            Checks: checks,
            EvaluatedAt: timeProvider.GetUtcNow());

        try
        {
            await repository.RecordHistoryAsync(
                new FirmwareHistoryEntry(Guid.NewGuid().ToString("N"), pkg.Id, serial, "11-Point Compatibility Check",
                    report.CanFlash ? $"Passed ({passCount}/11 pass, {warnCount} warn)" : $"Blocked ({blockCount} blockers)", report.EvaluatedAt),
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
        }

        return Result<FirmwareCompatibilityReport>.Success(report);
    }

    public async Task<Result<string>> FlashVerifiedPackageAsync(
        string serial,
        string packageId,
        bool isAdvancedMode,
        CancellationToken cancellationToken = default)
    {
        if (!isAdvancedMode)
        {
            return Result<string>.Failure(
                ErrorCode.PermissionDenied,
                "Switch to Advanced Mode in the header before executing Fastboot firmware flashing.");
        }

        if (!DeviceSerial.TryCreate(serial, out var validatedSerial))
        {
            return Result<string>.Failure(ErrorCode.InvalidArgument, "Invalid target device serial.");
        }

        var compat = await ValidateCompatibilityAsync(serial, packageId, cancellationToken).ConfigureAwait(false);
        if (!compat.IsSuccess)
        {
            return Result<string>.Failure(compat.Error);
        }

        if (!compat.Value.CanFlash)
        {
            var firstBlock = compat.Value.Checks.First(c => c.Status == FirmwareCheckStatus.Block);
            return Result<string>.Failure(
                ErrorCode.ValidationFailed,
                $"Pre-flash validation blocked ({compat.Value.BlockCount} blocker(s)): {firstBlock.Name} — {firstBlock.Detail}");
        }

        var pkg = (await repository.GetPackageByIdAsync(packageId, cancellationToken).ConfigureAwait(false))!;
        var inspection = await FirmwareArchiveInspector.InspectAsync(pkg.ArchivePath, cancellationToken).ConfigureAwait(false);

        var serialObj = validatedSerial.Value;
        var def = new OperationDefinition<string>
        {
            Name = $"Fastboot flash {pkg.Model} ({pkg.BuildNumber})",
            Category = OperationCategory.Firmware,
            Risk = RiskLevel.Critical,
            DeviceSerial = serialObj.Value,
            LockMode = DeviceLockMode.Exclusive,
            Confirmation = new ConfirmationRequest
            {
                Title = "CRITICAL: Confirm Audited Fastboot Flash",
                Message = $"Flash verified archive '{Path.GetFileName(pkg.ArchivePath)}' onto device {serialObj.Value}?",
                Risk = RiskLevel.Critical,
                DataLossPossible = true,
                ConfirmButtonText = "Flash Verified Firmware",
                DeviceSerial = serialObj.Value,
                DeviceName = $"{pkg.Manufacturer} {pkg.Model}",
                Details =
                [
                    $"SHA-256: {pkg.Sha256[..24]}...",
                    $"11-Point Validation: {compat.Value.PassCount} passed, {compat.Value.WarningCount} advisory warnings, 0 blockers.",
                    "Do NOT disconnect USB cable or power off the device during flashing.",
                ],
            },
            ExecuteAsync = async ctx =>
            {
                ctx.ReportProgress(0.2, "Executing audited Fastboot flash...");
                Result<string> flashRes;
                if (inspection.Kind == FirmwareArchiveKind.SinglePartitionImage && inspection.Partitions.Count == 1)
                {
                    flashRes = await flashClient.FlashPartitionAsync(
                        serialObj,
                        inspection.Partitions[0].PartitionName,
                        pkg.ArchivePath,
                        ctx.CancellationToken).ConfigureAwait(false);
                }
                else
                {
                    flashRes = await flashClient.FlashUpdateZipAsync(
                        serialObj,
                        pkg.ArchivePath,
                        ctx.CancellationToken).ConfigureAwait(false);
                }

                await repository.RecordHistoryAsync(
                    new FirmwareHistoryEntry(
                        Guid.NewGuid().ToString("N"),
                        pkg.Id,
                        serialObj.Value,
                        "Fastboot Flash",
                        flashRes.IsSuccess ? "Completed" : $"Failed: {flashRes.Error.Message}",
                        timeProvider.GetUtcNow()),
                    ctx.CancellationToken).ConfigureAwait(false);

                return flashRes;
            },
        };

        var (_, outcome) = await operationEngine.RunAsync(def, cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    public async Task<Result> DeletePackageAsync(string packageId, CancellationToken cancellationToken = default)
    {
        try
        {
            await repository.DeletePackageAsync(packageId, cancellationToken).ConfigureAwait(false);
            return Result.Success();
        }
        catch (Exception ex)
        {
            return Result.Failure(ErrorCode.StorageError, $"Failed to remove firmware record: {ex.Message}");
        }
    }

    private static bool MatchesDeviceIdentity(string deviceProduct, string pkgModel, string? detectedBoard, string? deviceInfoModel)
    {
        if (deviceProduct.Equals(pkgModel, StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.IsNullOrWhiteSpace(detectedBoard) && deviceProduct.Equals(detectedBoard, StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.IsNullOrWhiteSpace(deviceInfoModel) && deviceInfoModel.Equals(pkgModel, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}
