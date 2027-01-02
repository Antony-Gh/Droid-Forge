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

    Task<Result<PayloadExtractionResult>> ExtractPayloadPartitionsAsync(
        string packageId,
        IReadOnlyCollection<string> partitionNames,
        string outputDirectory,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<PayloadExtractionResult>.Failure(ErrorCode.ValidationFailed, "payload.bin partition extraction is not implemented by this provider."));

    Task<Result<PayloadExtractionResult>> ExtractPayloadPartitionsAsync(
        string packageId,
        IReadOnlyCollection<string> partitionNames,
        string outputDirectory,
        string? baseImagesDirectory,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default) =>
        string.IsNullOrWhiteSpace(baseImagesDirectory)
            ? ExtractPayloadPartitionsAsync(packageId, partitionNames, outputDirectory, progress, cancellationToken)
            : Task.FromResult(Result<PayloadExtractionResult>.Failure(ErrorCode.ValidationFailed, "Incremental base-image extraction is not implemented by this provider."));
}

public sealed class FirmwareCenterService(
    IFirmwareRepository repository,
    IFastbootClient fastbootClient,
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
                if (inspection.HasUnsafeArchiveEntries)
                {
                    return Result<(FirmwarePackageRecord, FirmwareArchiveInspection)>.Failure(
                        ErrorCode.ValidationFailed,
                        $"Archive rejected by security inspection: {string.Join(" ", inspection.Notes)}");
                }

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

        // 2. SHA-256 integrity (file integrity only, NOT authenticity)
        FirmwareArchiveInspection? inspection = null;
        if (fileExists)
        {
            inspection = await FirmwareArchiveInspector.InspectAsync(pkg.ArchivePath, cancellationToken).ConfigureAwait(false);
            var shaOk = string.Equals(inspection.ComputedSha256, pkg.Sha256, StringComparison.OrdinalIgnoreCase);
            checks.Add(new FirmwareCompatibilityCheck(2, "SHA-256 File Integrity", shaOk ? FirmwareCheckStatus.Pass : FirmwareCheckStatus.Block,
                shaOk
                    ? $"Local SHA-256 matches ({pkg.Sha256[..16]}...). Note: proves file integrity only, NOT OEM cryptographic authenticity."
                    : "SHA-256 mismatch against recorded import checksum."));
        }
        else
        {
            checks.Add(new FirmwareCompatibilityCheck(2, "SHA-256 File Integrity", FirmwareCheckStatus.Block, "Cannot hash missing archive."));
        }

        // 3. Manifest, ZIP security & strict Partition Allowlist (fail-closed)
        var isOtaPayload = inspection?.Kind is FirmwareArchiveKind.OtaPayloadZip or FirmwareArchiveKind.OtaPayloadBin;
        var validStructure = inspection is not null
                             && !inspection.HasUnsafeArchiveEntries
                             && inspection.Kind is FirmwareArchiveKind.FastbootUpdateZip or FirmwareArchiveKind.SinglePartitionImage or FirmwareArchiveKind.OtaPayloadZip or FirmwareArchiveKind.OtaPayloadBin;
        var disallowedPartitions = (!isOtaPayload ? inspection?.Partitions.Where(p => !p.IsAllowlistedPartition).Select(p => p.PartitionName).ToList() : null) ?? [];
        checks.Add(new FirmwareCompatibilityCheck(3, "Archive Security & Partition Allowlist",
            !validStructure || disallowedPartitions.Count > 0 ? FirmwareCheckStatus.Block : FirmwareCheckStatus.Pass,
            inspection?.HasUnsafeArchiveEntries == true
                ? $"Archive blocked by security scanner: {string.Join(" ", inspection.Notes)}"
                : disallowedPartitions.Count > 0
                    ? $"Blocked: archive contains non-allowlisted partition image(s): {string.Join(", ", disallowedPartitions)}."
                    : validStructure
                        ? $"{inspection!.Kind} ({inspection.Partitions.Count} allowlisted partition image(s))"
                        : "Unrecognized archive format (no android-info.txt, payload.bin, or allowlisted .img)."));

        // 4. Target device bound & online
        var deviceOnline = device is not null && device.Status == DeviceStatus.Online;
        checks.Add(new FirmwareCompatibilityCheck(4, "Target Device Connected", deviceOnline ? FirmwareCheckStatus.Pass : FirmwareCheckStatus.Block,
            deviceOnline ? $"Bound to {device!.DisplayName} ({device.Serial})" : "Target device is not online."));

        // 5. Manufacturer match
        var deviceMfr = device?.Info?.Manufacturer;
        if (string.IsNullOrWhiteSpace(deviceMfr))
        {
            checks.Add(new FirmwareCompatibilityCheck(5, "Manufacturer Match", FirmwareCheckStatus.Warning,
                $"Device manufacturer unavailable in {device?.Mode.ToString() ?? "Offline"} mode (package: {pkg.Manufacturer}). Board match enforced below."));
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

        // 6. Exact Model / Board / Product & Bootloader Version Match (fail-closed)
        var deviceProduct = device?.FastbootInfo?.Product ?? device?.ListingDevice ?? device?.Info?.Model ?? device?.ListingProduct ?? device?.ListingModel;
        var pkgModelOrBoard = inspection?.DetectedBoard ?? pkg.Model;
        var missingBoardManifestOnZip = inspection?.Kind == FirmwareArchiveKind.FastbootUpdateZip && string.IsNullOrWhiteSpace(inspection.DetectedBoard);
        var bootloaderMismatch = !string.IsNullOrWhiteSpace(inspection?.RequiredBootloaderVersion)
                                 && !string.IsNullOrWhiteSpace(device?.FastbootInfo?.BootloaderVersion)
                                 && !device.FastbootInfo.BootloaderVersion.Equals(inspection.RequiredBootloaderVersion, StringComparison.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(deviceProduct))
        {
            checks.Add(new FirmwareCompatibilityCheck(6, "Exact Model / Board Match", FirmwareCheckStatus.Block,
                "Device model/product identifier unavailable — fail-closed to prevent cross-device flashing."));
        }
        else if (missingBoardManifestOnZip)
        {
            checks.Add(new FirmwareCompatibilityCheck(6, "Exact Model / Board Match", FirmwareCheckStatus.Block,
                "Fail-closed: Fastboot ZIP archive has no android-info.txt board/product constraint."));
        }
        else if (bootloaderMismatch)
        {
            checks.Add(new FirmwareCompatibilityCheck(6, "Exact Model / Board Match", FirmwareCheckStatus.Block,
                $"Bootloader version mismatch: device has '{device!.FastbootInfo!.BootloaderVersion}', archive requires '{inspection!.RequiredBootloaderVersion}'."));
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

        // 7. Hardware variant & A/B slot configuration (fail-closed on invalid A/B slot)
        var deviceVariant = device?.FastbootInfo?.Variant ?? device?.Info?.Hardware;
        var slotCount = device?.FastbootInfo?.SlotCount;
        var currentSlot = device?.FastbootInfo?.CurrentSlot;
        var invalidAbSlot = slotCount >= 2 && (string.IsNullOrWhiteSpace(currentSlot)
                                               || (!currentSlot.Equals("a", StringComparison.OrdinalIgnoreCase)
                                                   && !currentSlot.Equals("b", StringComparison.OrdinalIgnoreCase)));
        if (invalidAbSlot)
        {
            checks.Add(new FirmwareCompatibilityCheck(7, "Hardware Variant & A/B Slot", FirmwareCheckStatus.Block,
                $"Fail-closed: device reports {slotCount} A/B slots but current-slot '{currentSlot ?? "Unavailable"}' is invalid."));
        }
        else if (string.IsNullOrWhiteSpace(pkg.HardwareVariant) || string.IsNullOrWhiteSpace(deviceVariant))
        {
            checks.Add(new FirmwareCompatibilityCheck(7, "Hardware Variant & A/B Slot", FirmwareCheckStatus.Warning,
                $"Variant advisory (device: {deviceVariant ?? "Unavailable"}, package: {pkg.HardwareVariant ?? "Unspecified"}, slot: {currentSlot ?? "single"})."));
        }
        else if (deviceVariant.Contains(pkg.HardwareVariant, StringComparison.OrdinalIgnoreCase)
                 || pkg.HardwareVariant.Contains(deviceVariant, StringComparison.OrdinalIgnoreCase))
        {
            checks.Add(new FirmwareCompatibilityCheck(7, "Hardware Variant & A/B Slot", FirmwareCheckStatus.Pass,
                $"Variant matched ({deviceVariant}, active slot: {currentSlot ?? "single"})."));
        }
        else
        {
            checks.Add(new FirmwareCompatibilityCheck(7, "Hardware Variant & A/B Slot", FirmwareCheckStatus.Block,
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
        if (inspection?.Kind is FirmwareArchiveKind.OtaPayloadZip or FirmwareArchiveKind.OtaPayloadBin)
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

        var expectedSlot = deviceRegistry.Devices
            .FirstOrDefault(d => string.Equals(d.Serial, serial, StringComparison.Ordinal))
            ?.FastbootInfo?.CurrentSlot;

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
                Message = $"Flash integrity-checked archive '{Path.GetFileName(pkg.ArchivePath)}' onto device {serialObj.Value}?\n\nNote: SHA-256 verifies local file integrity only — NOT OEM cryptographic authenticity.",
                Risk = RiskLevel.Critical,
                DataLossPossible = true,
                ConfirmButtonText = "Flash Firmware Archive",
                DeviceSerial = serialObj.Value,
                DeviceName = $"{pkg.Manufacturer} {pkg.Model}",
                Details =
                [
                    $"Local SHA-256 (integrity only): {pkg.Sha256[..24]}...",
                    $"11-Point Validation: {compat.Value.PassCount} passed, {compat.Value.WarningCount} advisory warnings, 0 blockers.",
                    $"Target A/B Slot: {expectedSlot ?? "single-slot / bootloader default"}",
                    "Do NOT disconnect USB cable or power off the device during flashing.",
                ],
            },
            ExecuteAsync = async ctx =>
            {
                ctx.CancellationToken.ThrowIfCancellationRequested();

                // Verify live device remains online in Fastboot Bootloader/Fastbootd mode in the registry
                var liveRegistryDev = deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, serialObj.Value, StringComparison.Ordinal));
                if (liveRegistryDev is null
                    || liveRegistryDev.Status != DeviceStatus.Online
                    || liveRegistryDev.Engine != DeviceEngine.Fastboot
                    || liveRegistryDev.Mode is not (DeviceMode.Bootloader or DeviceMode.Fastbootd))
                {
                    var reason = $"Live pre-flash mode abort: device is no longer online in Fastboot mode (current: {liveRegistryDev?.Mode.ToString() ?? "Disconnected"}).";
                    await repository.RecordHistoryAsync(
                        new FirmwareHistoryEntry(Guid.NewGuid().ToString("N"), pkg.Id, serialObj.Value, "Fastboot Flash", $"Aborted: {reason}", timeProvider.GetUtcNow()),
                        ctx.CancellationToken).ConfigureAwait(false);
                    return Result<string>.Failure(ErrorCode.VerificationFailed, reason);
                }

                // Anti-TOCTOU live revalidation immediately before flashing: re-check live Fastboot identity, serial, slot & lock state
                ctx.ReportProgress(0.08, "Revalidating live Fastboot device identity, slot state & archive SHA-256...");
                var liveInfoRes = await fastbootClient.GetBootloaderInfoAsync(serialObj, ctx.CancellationToken).ConfigureAwait(false);
                if (!liveInfoRes.IsSuccess || liveInfoRes.Value.LockState != BootloaderLockState.Unlocked)
                {
                    var reason = !liveInfoRes.IsSuccess
                        ? $"Live Fastboot identity check failed: {liveInfoRes.Error.Message}"
                        : $"Live pre-flash revalidation blocked: bootloader lock state is '{liveInfoRes.Value.LockState}'.";
                    await repository.RecordHistoryAsync(
                        new FirmwareHistoryEntry(Guid.NewGuid().ToString("N"), pkg.Id, serialObj.Value, "Fastboot Flash", $"Aborted: {reason}", timeProvider.GetUtcNow()),
                        ctx.CancellationToken).ConfigureAwait(false);
                    return Result<string>.Failure(ErrorCode.VerificationFailed, reason);
                }

                if (!string.IsNullOrWhiteSpace(liveInfoRes.Value.ReportedSerial)
                    && !liveInfoRes.Value.ReportedSerial.Equals(serialObj.Value, StringComparison.OrdinalIgnoreCase))
                {
                    var reason = $"Live pre-flash transport mismatch: Fastboot reported serial '{liveInfoRes.Value.ReportedSerial}' instead of '{serialObj.Value}'.";
                    await repository.RecordHistoryAsync(
                        new FirmwareHistoryEntry(Guid.NewGuid().ToString("N"), pkg.Id, serialObj.Value, "Fastboot Flash", $"Aborted: {reason}", timeProvider.GetUtcNow()),
                        ctx.CancellationToken).ConfigureAwait(false);
                    return Result<string>.Failure(ErrorCode.VerificationFailed, reason);
                }

                var liveProduct = liveInfoRes.Value.Product;
                if (string.IsNullOrWhiteSpace(liveProduct) || !MatchesDeviceIdentity(liveProduct, pkg.Model, inspection.DetectedBoard, null))
                {
                    var reason = $"Live pre-flash cross-device abort: connected Fastboot product '{liveProduct ?? "Unknown"}' does not match package '{inspection.DetectedBoard ?? pkg.Model}'.";
                    await repository.RecordHistoryAsync(
                        new FirmwareHistoryEntry(Guid.NewGuid().ToString("N"), pkg.Id, serialObj.Value, "Fastboot Flash", $"Aborted: {reason}", timeProvider.GetUtcNow()),
                        ctx.CancellationToken).ConfigureAwait(false);
                    return Result<string>.Failure(ErrorCode.VerificationFailed, reason);
                }

                if (liveInfoRes.Value.SlotCount >= 2)
                {
                    var liveSlot = liveInfoRes.Value.CurrentSlot;
                    var slotValid = !string.IsNullOrWhiteSpace(liveSlot)
                                    && (liveSlot.Equals("a", StringComparison.OrdinalIgnoreCase) || liveSlot.Equals("b", StringComparison.OrdinalIgnoreCase));
                    if (!slotValid || (!string.IsNullOrWhiteSpace(expectedSlot) && !liveSlot!.Equals(expectedSlot, StringComparison.OrdinalIgnoreCase)))
                    {
                        var reason = $"Live pre-flash A/B slot mismatch: expected slot '{expectedSlot ?? "a/b"}', live slot is '{liveSlot ?? "invalid"}'.";
                        await repository.RecordHistoryAsync(
                            new FirmwareHistoryEntry(Guid.NewGuid().ToString("N"), pkg.Id, serialObj.Value, "Fastboot Flash", $"Aborted: {reason}", timeProvider.GetUtcNow()),
                            ctx.CancellationToken).ConfigureAwait(false);
                        return Result<string>.Failure(ErrorCode.VerificationFailed, reason);
                    }
                }

                // Stage into an owner-private, read-locked copy while verifying SHA-256 to eliminate file-replacement TOCTOU races
                var stageDir = Path.Combine(Path.GetTempPath(), "DroidForge", "fw-stage");
                Directory.CreateDirectory(stageDir);
                if (!OperatingSystem.IsWindows())
                {
                    try { File.SetUnixFileMode(stageDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); } catch { }
                }

                var stageFileName = $"{Guid.NewGuid():N}{Path.GetExtension(pkg.ArchivePath)}";
                if (!LocalDestinationGuard.TryResolveContainedPath(stageDir, [stageFileName], out var stagedPath, out var stageErr)
                    || !LocalDestinationGuard.TryEnsureNoReparsePointEscape(stageDir, stagedPath, out stageErr))
                {
                    return Result<string>.Failure(
                        ErrorCode.ValidationFailed,
                        stageErr ?? "Firmware staging directory failed safety validation.");
                }
                FileStream? readLockHandle = null;
                try
                {
                    await using (var src = new FileStream(pkg.ArchivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true))
                    await using (var dst = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true))
                    {
                        await src.CopyToAsync(dst, ctx.CancellationToken).ConfigureAwait(false);
                        await dst.FlushAsync(ctx.CancellationToken).ConfigureAwait(false);
                    }

                    // On Unix, mark staged file owner-read-only (0400) before verifying & launching fastboot
                    if (!OperatingSystem.IsWindows())
                    {
                        try { File.SetUnixFileMode(stagedPath, UnixFileMode.UserRead); } catch { }
                    }

                    // Hold FileShare.Read lock handle across verification AND fastboot invocation so no process can overwrite/swap stagedPath on Windows
                    readLockHandle = new FileStream(stagedPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
                    var liveInspection = await FirmwareArchiveInspector.InspectAsync(stagedPath, ctx.CancellationToken).ConfigureAwait(false);
                    if (liveInspection.HasUnsafeArchiveEntries || !string.Equals(liveInspection.ComputedSha256, pkg.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        var reason = "Live pre-flash abort: staged archive SHA-256 mismatch or security inspection failure.";
                        await repository.RecordHistoryAsync(
                            new FirmwareHistoryEntry(Guid.NewGuid().ToString("N"), pkg.Id, serialObj.Value, "Fastboot Flash", $"Aborted: {reason}", timeProvider.GetUtcNow()),
                            ctx.CancellationToken).ConfigureAwait(false);
                        return Result<string>.Failure(ErrorCode.VerificationFailed, reason);
                    }

                    ctx.CancellationToken.ThrowIfCancellationRequested();
                    ctx.ReportProgress(0.2, "Executing audited Fastboot flash from integrity-locked staging file...");
                    Result<string> flashRes;
                    if (liveInspection.Kind == FirmwareArchiveKind.SinglePartitionImage && liveInspection.Partitions.Count == 1)
                    {
                        flashRes = await flashClient.FlashPartitionAsync(
                            serialObj,
                            liveInspection.Partitions[0].PartitionName,
                            stagedPath,
                            ctx.CancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        flashRes = await flashClient.FlashUpdateZipAsync(
                            serialObj,
                            stagedPath,
                            ctx.CancellationToken).ConfigureAwait(false);
                    }

                    var outcomeText = flashRes.IsSuccess
                        ? "Completed"
                        : $"INCOMPLETE / PARTIAL FLASH — Verify bootloader state before rebooting: {flashRes.Error.Message}";

                    await repository.RecordHistoryAsync(
                        new FirmwareHistoryEntry(
                            Guid.NewGuid().ToString("N"),
                            pkg.Id,
                            serialObj.Value,
                            "Fastboot Flash",
                            outcomeText,
                            timeProvider.GetUtcNow()),
                        CancellationToken.None).ConfigureAwait(false);

                    return flashRes;
                }
                catch (OperationCanceledException)
                {
                    await repository.RecordHistoryAsync(
                        new FirmwareHistoryEntry(Guid.NewGuid().ToString("N"), pkg.Id, serialObj.Value, "Fastboot Flash", "Cancelled before completion — verify bootloader state.", timeProvider.GetUtcNow()),
                        CancellationToken.None).ConfigureAwait(false);
                    return Result<string>.Failure(ErrorCode.Cancelled, "Fastboot flash cancelled.");
                }
                finally
                {
                    if (readLockHandle is not null)
                    {
                        await readLockHandle.DisposeAsync().ConfigureAwait(false);
                    }

                    if (!OperatingSystem.IsWindows())
                    {
                        try { if (File.Exists(stagedPath)) File.SetUnixFileMode(stagedPath, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
                    }

                    try { if (File.Exists(stagedPath)) File.Delete(stagedPath); } catch { }
                }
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

    public Task<Result<PayloadExtractionResult>> ExtractPayloadPartitionsAsync(
        string packageId,
        IReadOnlyCollection<string> partitionNames,
        string outputDirectory,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default) =>
        ExtractPayloadPartitionsAsync(packageId, partitionNames, outputDirectory, baseImagesDirectory: null, progress, cancellationToken);

    public async Task<Result<PayloadExtractionResult>> ExtractPayloadPartitionsAsync(
        string packageId,
        IReadOnlyCollection<string> partitionNames,
        string outputDirectory,
        string? baseImagesDirectory,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var pkg = await repository.GetPackageByIdAsync(packageId, cancellationToken).ConfigureAwait(false);
        if (pkg is null)
        {
            return Result<PayloadExtractionResult>.Failure(ErrorCode.ValidationFailed, "Firmware package not found in library.");
        }

        if (!File.Exists(pkg.ArchivePath))
        {
            return Result<PayloadExtractionResult>.Failure(ErrorCode.ValidationFailed, $"Firmware archive missing from disk: {pkg.ArchivePath}");
        }

        var def = new OperationDefinition<PayloadExtractionResult>
        {
            Name = $"Extract payload.bin partitions ({Path.GetFileName(pkg.ArchivePath)})",
            Category = OperationCategory.Firmware,
            Risk = RiskLevel.None,
            LockMode = DeviceLockMode.None,
            ExecuteAsync = ctx => PayloadBinExtractor.ExtractPartitionsAsync(
                pkg.ArchivePath,
                partitionNames,
                outputDirectory,
                baseImagesDirectory,
                new Progress<double>(pct =>
                {
                    ctx.ReportProgress(pct, $"Extracting payload.bin ({pct * 100.0:0}%)...");
                    progress?.Report(pct);
                }),
                ctx.CancellationToken),
        };

        var (_, outcome) = await operationEngine.RunAsync(def, cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    internal static bool MatchesDeviceIdentity(string deviceProduct, string pkgModel, string? detectedBoard, string? deviceInfoModel)
    {
        // Authoritative android-info.txt board constraint cannot be overridden by user-entered import metadata.
        if (!string.IsNullOrWhiteSpace(detectedBoard))
        {
            return deviceProduct.Equals(detectedBoard, StringComparison.OrdinalIgnoreCase);
        }

        if (deviceProduct.Equals(pkgModel, StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.IsNullOrWhiteSpace(deviceInfoModel) && deviceInfoModel.Equals(pkgModel, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}
