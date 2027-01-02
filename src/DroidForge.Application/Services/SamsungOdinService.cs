using DroidForge.Application.Operations;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Application.Services;

public interface ISamsungOdinService
{
    Task<Result<SamsungOdinSlotPackage>> InspectSlotPackageAsync(
        SamsungOdinSlot slot,
        string archivePath,
        CancellationToken cancellationToken = default);

    Task<Result<SamsungDeviceDiagnostics>> ReadSamsungDiagnosticsAsync(
        string serial,
        CancellationToken cancellationToken = default);

    Task<Result> RebootToDownloadModeAsync(
        string serial,
        CancellationToken cancellationToken = default);

    Task<Result<SamsungDownloadDeviceInfo>> DetectDownloadModeDeviceAsync(
        CancellationToken cancellationToken = default);

    Task<Result<SamsungDownloadDeviceInfo>> DetectDownloadModeDeviceAsync(
        SamsungOdinTransportMode transportMode,
        CancellationToken cancellationToken = default) =>
        DetectDownloadModeDeviceAsync(cancellationToken);

    Task<Result<string>> ReadPitAsync(
        string? outputPitPath = null,
        CancellationToken cancellationToken = default);

    Task<Result<string>> ReadPitAsync(
        string? outputPitPath,
        SamsungOdinTransportMode transportMode,
        CancellationToken cancellationToken = default) =>
        ReadPitAsync(outputPitPath, cancellationToken);

    Task<Result<SamsungOdinValidationReport>> ValidateOdinPlanAsync(
        IReadOnlyList<SamsungOdinSlotPackage> loadedSlots,
        SamsungDeviceDiagnostics? samsungDiagnostics,
        SamsungDownloadDeviceInfo? downloadInfo,
        CancellationToken cancellationToken = default);

    Task<Result<SamsungOdinValidationReport>> ValidateOdinPlanAsync(
        IReadOnlyList<SamsungOdinSlotPackage> loadedSlots,
        SamsungDeviceDiagnostics? samsungDiagnostics,
        SamsungDownloadDeviceInfo? downloadInfo,
        string? capturedPitOutput,
        CancellationToken cancellationToken = default) =>
        ValidateOdinPlanAsync(loadedSlots, samsungDiagnostics, downloadInfo, cancellationToken);

    Task<Result<SamsungOdinValidationReport>> ValidateOdinPlanAsync(
        IReadOnlyList<SamsungOdinSlotPackage> loadedSlots,
        SamsungDeviceDiagnostics? samsungDiagnostics,
        SamsungDownloadDeviceInfo? downloadInfo,
        string? capturedPitOutput,
        SamsungOdinTransportMode transportMode,
        CancellationToken cancellationToken = default) =>
        ValidateOdinPlanAsync(loadedSlots, samsungDiagnostics, downloadInfo, capturedPitOutput, cancellationToken);

    Task<Result<string>> FlashOdinPackagesAsync(
        IReadOnlyList<SamsungOdinSlotPackage> loadedSlots,
        SamsungDeviceDiagnostics? samsungDiagnostics,
        bool noReboot,
        bool isAdvancedMode,
        CancellationToken cancellationToken = default);

    Task<Result<string>> FlashOdinPackagesAsync(
        IReadOnlyList<SamsungOdinSlotPackage> loadedSlots,
        SamsungDeviceDiagnostics? samsungDiagnostics,
        bool noReboot,
        bool isAdvancedMode,
        SamsungOdinTransportMode transportMode,
        CancellationToken cancellationToken = default) =>
        FlashOdinPackagesAsync(loadedSlots, samsungDiagnostics, noReboot, isAdvancedMode, cancellationToken);

    Task<Result<string>> FlashOdinPackagesAsync(
        IReadOnlyList<SamsungOdinSlotPackage> loadedSlots,
        SamsungDeviceDiagnostics? samsungDiagnostics,
        bool noReboot,
        bool isAdvancedMode,
        SamsungOdinTransportMode transportMode,
        IProgress<SamsungFlashProgress>? progress,
        CancellationToken cancellationToken = default) =>
        FlashOdinPackagesAsync(loadedSlots, samsungDiagnostics, noReboot, isAdvancedMode, transportMode, progress, cancellationToken);

    Task<Result<string>> FlashOdinPackagesAsync(
        IReadOnlyList<SamsungOdinSlotPackage> loadedSlots,
        SamsungDeviceDiagnostics? samsungDiagnostics,
        bool noReboot,
        bool isAdvancedMode,
        SamsungOdinTransportMode transportMode,
        string? capturedPitOutput,
        IProgress<SamsungFlashProgress>? progress,
        CancellationToken cancellationToken = default) =>
        FlashOdinPackagesAsync(loadedSlots, samsungDiagnostics, noReboot, isAdvancedMode, transportMode, progress, cancellationToken);
}

public sealed class SamsungOdinService(
    ISamsungDownloadFlashClient downloadClient,
    IFirmwareRepository firmwareRepository,
    IDeviceRegistry deviceRegistry,
    IOperationEngine operationEngine,
    TimeProvider timeProvider) : ISamsungOdinService
{
    public async Task<Result<SamsungOdinSlotPackage>> InspectSlotPackageAsync(
        SamsungOdinSlot slot,
        string archivePath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
        {
            return Result<SamsungOdinSlotPackage>.Failure(ErrorCode.ValidationFailed, "Selected Samsung archive file does not exist.");
        }

        var def = new OperationDefinition<SamsungOdinSlotPackage>
        {
            Name = $"Inspect Samsung Odin {slot} ({Path.GetFileName(archivePath)})",
            Category = OperationCategory.Firmware,
            Risk = RiskLevel.None,
            LockMode = DeviceLockMode.None,
            ExecuteAsync = async ctx =>
            {
                ctx.ReportProgress(30.0, "Verifying .tar.md5 checksum & reading ustar partition headers...");
                var pkg = await SamsungTarMd5Inspector.InspectAsync(slot, archivePath, ctx.CancellationToken).ConfigureAwait(false);
                if (pkg.HasUnsafeEntries)
                {
                    return Result<SamsungOdinSlotPackage>.Failure(
                        ErrorCode.ValidationFailed,
                        $"Rejected unsafe Samsung archive: {string.Join(" ", pkg.Notes)}");
                }

                if (pkg.Md5Verified == false)
                {
                    return Result<SamsungOdinSlotPackage>.Failure(
                        ErrorCode.VerificationFailed,
                        $"Samsung .tar.md5 checksum verification failed! Expected {pkg.ExpectedMd5}, actual {pkg.ComputedMd5}.");
                }

                ctx.ReportProgress(100.0, "Odin slot inspected.");
                return Result<SamsungOdinSlotPackage>.Success(pkg);
            },
        };

        var (_, outcome) = await operationEngine.RunAsync(def, cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    public async Task<Result<SamsungDeviceDiagnostics>> ReadSamsungDiagnosticsAsync(
        string serial,
        CancellationToken cancellationToken = default)
    {
        if (!DeviceSerial.TryCreate(serial, out var parsedSerial) || parsedSerial is not { } validSerial)
        {
            return Result<SamsungDeviceDiagnostics>.Failure(ErrorCode.InvalidArgument, "Invalid device serial.");
        }

        var device = deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, validSerial.Value, StringComparison.Ordinal));
        if (device is null || device.Engine != DeviceEngine.Adb || device.Status != DeviceStatus.Online)
        {
            return Result<SamsungDeviceDiagnostics>.Failure(ErrorCode.DeviceOffline, "Connect an authorized Samsung device in ADB mode to read CSC/BL/Knox diagnostics.");
        }

        return await downloadClient.ReadSamsungAdbDiagnosticsAsync(validSerial, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result> RebootToDownloadModeAsync(
        string serial,
        CancellationToken cancellationToken = default)
    {
        if (!DeviceSerial.TryCreate(serial, out var parsedSerial) || parsedSerial is not { } validSerial)
        {
            return Result.Failure(ErrorCode.InvalidArgument, "Invalid device serial.");
        }

        var device = deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, validSerial.Value, StringComparison.Ordinal));
        if (device is null || device.Engine != DeviceEngine.Adb || device.Status != DeviceStatus.Online)
        {
            return Result.Failure(ErrorCode.DeviceOffline, "Connect an online ADB device before rebooting to Samsung Download Mode.");
        }

        var def = new OperationDefinition<string>
        {
            Name = $"Reboot {device.DisplayName} to Samsung Download Mode",
            Category = OperationCategory.Firmware,
            Risk = RiskLevel.Medium,
            DeviceSerial = validSerial.Value,
            LockMode = DeviceLockMode.Exclusive,
            Confirmation = new ConfirmationRequest
            {
                Title = "Reboot to Samsung Download Mode (Odin)?",
                Message = $"Reboot {device.DisplayName} into Samsung Download Mode via 'adb reboot download'?",
                Risk = RiskLevel.Medium,
                DataLossPossible = false,
                ConfirmButtonText = "Reboot to Download Mode",
                DeviceSerial = validSerial.Value,
                DeviceName = device.DisplayName,
                Details = ["Download Mode is non-destructive until you confirm and start flashing."],
            },
            ExecuteAsync = async ctx =>
            {
                var res = await downloadClient.RebootToDownloadModeAsync(validSerial, ctx.CancellationToken).ConfigureAwait(false);
                return res.IsSuccess ? Result<string>.Success("Rebooting to Download Mode...") : Result<string>.Failure(res.Error);
            },
        };

        var (_, outcome) = await operationEngine.RunAsync(def, cancellationToken).ConfigureAwait(false);
        return outcome.ToResult();
    }

    public Task<Result<SamsungDownloadDeviceInfo>> DetectDownloadModeDeviceAsync(CancellationToken cancellationToken = default) =>
        DetectDownloadModeDeviceAsync(SamsungOdinTransportMode.Auto, cancellationToken);

    public Task<Result<SamsungDownloadDeviceInfo>> DetectDownloadModeDeviceAsync(
        SamsungOdinTransportMode transportMode,
        CancellationToken cancellationToken = default) =>
        downloadClient.DetectDownloadModeDeviceAsync(transportMode, cancellationToken);

    public Task<Result<string>> ReadPitAsync(string? outputPitPath = null, CancellationToken cancellationToken = default) =>
        ReadPitAsync(outputPitPath, SamsungOdinTransportMode.Auto, cancellationToken);

    public async Task<Result<string>> ReadPitAsync(
        string? outputPitPath,
        SamsungOdinTransportMode transportMode,
        CancellationToken cancellationToken = default)
    {
        var def = new OperationDefinition<string>
        {
            Name = $"Read Samsung Download Mode PIT partition table ({transportMode})",
            Category = OperationCategory.Firmware,
            Risk = RiskLevel.None,
            LockMode = DeviceLockMode.None,
            ExecuteAsync = ctx => downloadClient.ReadPitAsync(outputPitPath, transportMode, ctx.CancellationToken),
        };

        var (_, outcome) = await operationEngine.RunAsync(def, cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    public Task<Result<SamsungOdinValidationReport>> ValidateOdinPlanAsync(
        IReadOnlyList<SamsungOdinSlotPackage> loadedSlots,
        SamsungDeviceDiagnostics? samsungDiagnostics,
        SamsungDownloadDeviceInfo? downloadInfo,
        CancellationToken cancellationToken = default) =>
        ValidateOdinPlanAsync(loadedSlots, samsungDiagnostics, downloadInfo, capturedPitOutput: null, SamsungOdinTransportMode.Auto, cancellationToken);

    public Task<Result<SamsungOdinValidationReport>> ValidateOdinPlanAsync(
        IReadOnlyList<SamsungOdinSlotPackage> loadedSlots,
        SamsungDeviceDiagnostics? samsungDiagnostics,
        SamsungDownloadDeviceInfo? downloadInfo,
        string? capturedPitOutput,
        CancellationToken cancellationToken = default) =>
        ValidateOdinPlanAsync(loadedSlots, samsungDiagnostics, downloadInfo, capturedPitOutput, SamsungOdinTransportMode.Auto, cancellationToken);

    public async Task<Result<SamsungOdinValidationReport>> ValidateOdinPlanAsync(
        IReadOnlyList<SamsungOdinSlotPackage> loadedSlots,
        SamsungDeviceDiagnostics? samsungDiagnostics,
        SamsungDownloadDeviceInfo? downloadInfo,
        string? capturedPitOutput,
        SamsungOdinTransportMode transportMode,
        CancellationToken cancellationToken = default)
    {
        var slots = loadedSlots?.Where(s => s is not null).ToList() ?? [];
        var checks = new List<FirmwareCompatibilityCheck>(6);

        var hasAnyFlashable = slots.Any(s => s.Slot != SamsungOdinSlot.Pit && s.Entries.Any(e => e.IsAllowlistedForHeimdall));
        checks.Add(new FirmwareCompatibilityCheck(
            1,
            "Loaded Odin Packages",
            hasAnyFlashable ? FirmwareCheckStatus.Pass : FirmwareCheckStatus.Block,
            hasAnyFlashable
                ? $"{slots.Count} slot(s) loaded ({string.Join(", ", slots.Select(s => s.Slot))})."
                : "Load at least one BL, AP, CP, CSC/HOME_CSC, or USERDATA firmware package."));

        var allFilesPresent = slots.All(s => File.Exists(s.FilePath));
        var md5Failures = slots.Where(s => s.Md5Verified == false).Select(s => s.Slot.ToString()).ToList();
        checks.Add(new FirmwareCompatibilityCheck(
            2,
            ".tar.md5 Integrity Checksums",
            !allFilesPresent || md5Failures.Count > 0 ? FirmwareCheckStatus.Block
                : slots.All(s => s.Md5Verified == true) ? FirmwareCheckStatus.Pass : FirmwareCheckStatus.Warning,
            !allFilesPresent
                ? "One or more loaded archive paths no longer exist on disk."
                : md5Failures.Count > 0
                    ? $"Checksum mismatch on slot(s): {string.Join(", ", md5Failures)}."
                    : slots.All(s => s.Md5Verified == true)
                        ? "All loaded .tar.md5 archives passed embedded MD5 verification."
                        : "One or more plain .tar/.pit files lack an embedded MD5 trailer (MD5 hash logged for manual check)."));

        var unsafeSlots = slots.Where(s => s.HasUnsafeEntries).Select(s => s.Slot.ToString()).ToList();
        checks.Add(new FirmwareCompatibilityCheck(
            3,
            "Archive Traversal & Allowlist Scan",
            unsafeSlots.Count > 0 ? FirmwareCheckStatus.Block : FirmwareCheckStatus.Pass,
            unsafeSlots.Count > 0
                ? $"Unsafe path entries rejected in slot(s): {string.Join(", ", unsafeSlots)}."
                : $"All {slots.Sum(s => s.Entries.Count)} partition entry headers passed safety inspection."));

        var wipesUserData = slots.Any(s => s.WipesUserDataByDefault);
        var hasHomeCsc = slots.Any(s => s.Slot == SamsungOdinSlot.HomeCsc);
        checks.Add(new FirmwareCompatibilityCheck(
            4,
            "User Data Policy (CSC vs HOME_CSC)",
            wipesUserData ? FirmwareCheckStatus.Warning : FirmwareCheckStatus.Pass,
            wipesUserData
                ? "CSC slot loaded: flashing standard CSC_* ERASES user data & resets device."
                : hasHomeCsc
                    ? "HOME_CSC slot loaded: user /data partition preserved."
                    : "No factory-wipe CSC slot queued."));

        // SW REV anti-rollback & model cross-check against captured ADB Samsung diagnostics and loaded filenames
        int? deviceSwRev = SamsungFirmwareSafetyParser.TryParseSwRevBinaryBit(samsungDiagnostics?.BootloaderVersion, out var blBit)
            ? blBit
            : SamsungFirmwareSafetyParser.TryParseSwRevBinaryBit(samsungDiagnostics?.PdaBuildVersion, out var pdaBit)
                ? pdaBit
                : null;

        var pkgSwRevs = slots
            .Select(s => s.SwRevBinary
                ?? (SamsungFirmwareSafetyParser.TryParseSwRevBinaryBit(Path.GetFileName(s.FilePath), out var parsed) ? parsed : (int?)null))
            .Where(v => v.HasValue)
            .Select(v => v!.Value)
            .ToList();
        int? pkgMinSwRev = pkgSwRevs.Count > 0 ? pkgSwRevs.Min() : null;

        var modelDetail = "ADB Samsung model not captured (device already in Download Mode or offline). Verify SM-* model and SW REV binary bit before flashing.";
        var modelStatus = FirmwareCheckStatus.Warning;
        if (!string.IsNullOrWhiteSpace(samsungDiagnostics?.Model))
        {
            var cleanModel = samsungDiagnostics.Model.Trim();
            string? mismatchedArchiveModel = null;
            var mismatchedSlotName = string.Empty;
            var allIdentifyModel = true;
            foreach (var s in slots)
            {
                if (s.Slot == SamsungOdinSlot.Pit)
                {
                    continue;
                }

                if (!SamsungFirmwareSafetyParser.IsFilenameCompatibleWithModel(s.FilePath, cleanModel, out var archiveModel))
                {
                    mismatchedArchiveModel = archiveModel ?? Path.GetFileName(s.FilePath);
                    mismatchedSlotName = Path.GetFileName(s.FilePath);
                    break;
                }

                if (string.IsNullOrWhiteSpace(archiveModel) && !Path.GetFileName(s.FilePath).Contains(cleanModel, StringComparison.OrdinalIgnoreCase))
                {
                    allIdentifyModel = false;
                }
            }

            if (mismatchedArchiveModel is not null)
            {
                modelStatus = FirmwareCheckStatus.Block;
                modelDetail = $"Cross-device mismatch: captured ADB model is '{cleanModel}', which conflicts with archive '{mismatchedSlotName}' (model '{mismatchedArchiveModel}')!";
            }
            else if (deviceSwRev.HasValue && pkgMinSwRev.HasValue && pkgMinSwRev.Value < deviceSwRev.Value)
            {
                modelStatus = FirmwareCheckStatus.Block;
                modelDetail = $"SW REV anti-rollback BLOCK: package binary U{SamsungFirmwareSafetyParser.FormatSwRevChar(pkgMinSwRev.Value)} is lower than device bootloader binary U{SamsungFirmwareSafetyParser.FormatSwRevChar(deviceSwRev.Value)}. Samsung bootloaders reject binary downgrades.";
            }
            else if (deviceSwRev.HasValue && pkgMinSwRev.HasValue)
            {
                modelStatus = allIdentifyModel ? FirmwareCheckStatus.Pass : FirmwareCheckStatus.Warning;
                var swNote = pkgMinSwRev.Value == deviceSwRev.Value
                    ? $"SW REV binary U{SamsungFirmwareSafetyParser.FormatSwRevChar(deviceSwRev.Value)} matched"
                    : $"SW REV upgrade U{SamsungFirmwareSafetyParser.FormatSwRevChar(deviceSwRev.Value)} -> U{SamsungFirmwareSafetyParser.FormatSwRevChar(pkgMinSwRev.Value)}";
                modelDetail = $"Model OK ({cleanModel}, CSC: {samsungDiagnostics.SalesCodeCsc ?? "Unknown"}) • {swNote}.";
            }
            else if (!allIdentifyModel)
            {
                modelStatus = FirmwareCheckStatus.Warning;
                var revInfo = deviceSwRev.HasValue
                    ? $" • Device SW REV U{SamsungFirmwareSafetyParser.FormatSwRevChar(deviceSwRev.Value)}"
                    : string.Empty;
                modelDetail = $"One or more loaded filenames do not include a Samsung model/build identifier to cross-check against '{cleanModel}'{revInfo}.";
            }
            else
            {
                modelStatus = FirmwareCheckStatus.Pass;
                var revInfo = deviceSwRev.HasValue
                    ? $" • Device SW REV U{SamsungFirmwareSafetyParser.FormatSwRevChar(deviceSwRev.Value)}"
                    : string.Empty;
                modelDetail = $"Model OK ({cleanModel}, CSC: {samsungDiagnostics.SalesCodeCsc ?? "Unknown"}, BL: {samsungDiagnostics.BootloaderVersion ?? "Unknown"}){revInfo}.";
            }
        }
        else if (pkgMinSwRev.HasValue)
        {
            modelDetail = $"Loaded package binary SW REV U{SamsungFirmwareSafetyParser.FormatSwRevChar(pkgMinSwRev.Value)} detected. Connect in ADB before flashing if you want automatic anti-rollback comparison.";
        }
        checks.Add(new FirmwareCompatibilityCheck(5, "Samsung Model & SW REV Anti-Rollback", modelStatus, modelDetail));

        var liveInfo = downloadInfo ?? await downloadClient.DetectDownloadModeDeviceAsync(transportMode, cancellationToken).ConfigureAwait(false) switch
        {
            { IsSuccess: true, Value: var v } => v,
            _ => null,
        };
        var lokeReady = transportMode == SamsungOdinTransportMode.NativeLokeUsb && liveInfo?.IsDownloadDeviceDetected == true;
        var flashReady = lokeReady || (liveInfo is { HeimdallAvailable: true, IsDownloadDeviceDetected: true })
            || (transportMode == SamsungOdinTransportMode.Auto && liveInfo?.IsDownloadDeviceDetected == true && liveInfo.DetectionMethod.Contains("Loke", StringComparison.OrdinalIgnoreCase));
        checks.Add(new FirmwareCompatibilityCheck(
            6,
            "Download Mode USB & Transport",
            flashReady ? FirmwareCheckStatus.Pass : FirmwareCheckStatus.Block,
            liveInfo is null
                ? "Unable to probe Download Mode USB / transport state."
                : transportMode == SamsungOdinTransportMode.NativeLokeUsb && !liveInfo.IsDownloadDeviceDetected
                    ? "Native Loke WinUSB target not detected in Download Mode (ensure WinUSB driver is bound to VID_04E8)."
                    : !flashReady && !liveInfo.HeimdallAvailable && transportMode != SamsungOdinTransportMode.NativeLokeUsb
                        ? "Heimdall executable not available and Native Loke WinUSB channel is not connected."
                        : !liveInfo.IsDownloadDeviceDetected
                            ? $"Transport ready ({liveInfo.HeimdallVersion ?? "Loke"}), but no Samsung device detected in Download Mode."
                            : $"Download Mode target ready via {liveInfo.DetectionMethod}{(liveInfo.HeimdallAvailable ? $" (Heimdall {liveInfo.HeimdallVersion})" : string.Empty)}."));

        var pitEntries = SamsungFirmwareSafetyParser.ParsePitEntries(capturedPitOutput);
        if (pitEntries.Count == 0)
        {
            pitEntries = slots.FirstOrDefault(s => s.Slot == SamsungOdinSlot.Pit)?.PitEntries ?? [];
        }
        var tarPartitions = slots
            .Where(s => s.Slot != SamsungOdinSlot.Pit)
            .SelectMany(s => s.Entries)
            .Where(e => e.IsAllowlistedForHeimdall)
            .Select(e => e.PartitionName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var pitStatus = FirmwareCheckStatus.Warning;
        string pitDetail;
        if (pitEntries.Count == 0)
        {
            pitDetail = "Live PIT not captured yet. Click 'Print PIT' in Download Mode to diff tar partition targets against the device PIT table.";
        }
        else if (tarPartitions.Count == 0)
        {
            pitStatus = FirmwareCheckStatus.Pass;
            pitDetail = $"Captured live PIT with {pitEntries.Count} partition definitions (no flashable tar partitions loaded to diff).";
        }
        else
        {
            var pitNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in pitEntries)
            {
                pitNames.Add(p.PartitionName);
                if (!string.IsNullOrWhiteSpace(p.FlashFileName))
                {
                    var stem = p.FlashFileName.Split('.')[0];
                    if (!string.IsNullOrWhiteSpace(stem)) pitNames.Add(stem);
                }
            }

            var unmatched = tarPartitions.Where(t => !pitNames.Contains(t)).ToList();
            var matchedCount = tarPartitions.Count - unmatched.Count;
            if (matchedCount == 0)
            {
                pitStatus = FirmwareCheckStatus.Block;
                pitDetail = $"PIT mismatch: none of {tarPartitions.Count} loaded partition(s) ({string.Join(", ", tarPartitions.Take(5))}) matched the {pitEntries.Count} captured PIT entries!";
            }
            else if (unmatched.Count > 0)
            {
                pitStatus = FirmwareCheckStatus.Warning;
                pitDetail = $"Matched {matchedCount}/{tarPartitions.Count} tar partition(s) against {pitEntries.Count} PIT entries (unlisted aliases: {string.Join(", ", unmatched.Take(5))}).";
            }
            else
            {
                pitStatus = FirmwareCheckStatus.Pass;
                pitDetail = $"All {matchedCount} tar partition(s) verified against {pitEntries.Count} captured PIT entries.";
            }
        }
        checks.Add(new FirmwareCompatibilityCheck(7, "PIT Partition Table Diff", pitStatus, pitDetail));

        var pass = checks.Count(c => c.Status == FirmwareCheckStatus.Pass);
        var warn = checks.Count(c => c.Status == FirmwareCheckStatus.Warning);
        var block = checks.Count(c => c.Status == FirmwareCheckStatus.Block);

        return Result<SamsungOdinValidationReport>.Success(new SamsungOdinValidationReport(
            CanFlash: block == 0,
            IncludesUserDataWipeCsc: wipesUserData,
            LoadedSlotCount: slots.Count,
            PassCount: pass,
            WarningCount: warn,
            BlockCount: block,
            Checks: checks,
            EvaluatedAt: timeProvider.GetUtcNow(),
            DeviceSwRevBinary: deviceSwRev,
            PackageMinSwRevBinary: pkgMinSwRev,
            PitEntryCount: pitEntries.Count,
            TransportMode: transportMode));
    }

    public Task<Result<string>> FlashOdinPackagesAsync(
        IReadOnlyList<SamsungOdinSlotPackage> loadedSlots,
        SamsungDeviceDiagnostics? samsungDiagnostics,
        bool noReboot,
        bool isAdvancedMode,
        CancellationToken cancellationToken = default) =>
        FlashOdinPackagesAsync(loadedSlots, samsungDiagnostics, noReboot, isAdvancedMode, SamsungOdinTransportMode.Auto, cancellationToken);

    public Task<Result<string>> FlashOdinPackagesAsync(
        IReadOnlyList<SamsungOdinSlotPackage> loadedSlots,
        SamsungDeviceDiagnostics? samsungDiagnostics,
        bool noReboot,
        bool isAdvancedMode,
        SamsungOdinTransportMode transportMode,
        CancellationToken cancellationToken = default) =>
        FlashOdinPackagesAsync(loadedSlots, samsungDiagnostics, noReboot, isAdvancedMode, transportMode, progress: null, cancellationToken);

    public Task<Result<string>> FlashOdinPackagesAsync(
        IReadOnlyList<SamsungOdinSlotPackage> loadedSlots,
        SamsungDeviceDiagnostics? samsungDiagnostics,
        bool noReboot,
        bool isAdvancedMode,
        SamsungOdinTransportMode transportMode,
        IProgress<SamsungFlashProgress>? progress,
        CancellationToken cancellationToken = default) =>
        FlashOdinPackagesAsync(
            loadedSlots,
            samsungDiagnostics,
            noReboot,
            isAdvancedMode,
            transportMode,
            capturedPitOutput: null,
            progress,
            cancellationToken);

    public async Task<Result<string>> FlashOdinPackagesAsync(
        IReadOnlyList<SamsungOdinSlotPackage> loadedSlots,
        SamsungDeviceDiagnostics? samsungDiagnostics,
        bool noReboot,
        bool isAdvancedMode,
        SamsungOdinTransportMode transportMode,
        string? capturedPitOutput,
        IProgress<SamsungFlashProgress>? progress,
        CancellationToken cancellationToken = default)
    {
        if (!isAdvancedMode)
        {
            return Result<string>.Failure(ErrorCode.PermissionDenied, "Samsung Download Mode flashing requires Advanced Mode.");
        }

        var slotsList = loadedSlots?.Where(s => s is not null).ToList() ?? [];
        var downloadInfoRes = await downloadClient.DetectDownloadModeDeviceAsync(transportMode, cancellationToken).ConfigureAwait(false);
        var downloadInfo = downloadInfoRes.IsSuccess ? downloadInfoRes.Value : null;
        var effectivePitOutput = capturedPitOutput;
        var hasOfflinePitSlot = slotsList.Any(s => s.Slot == SamsungOdinSlot.Pit);

        if (string.IsNullOrWhiteSpace(effectivePitOutput)
            && !hasOfflinePitSlot
            && downloadInfo is { IsDownloadDeviceDetected: true })
        {
            var livePitRes = await downloadClient.ReadPitAsync(outputPitPath: null, transportMode, cancellationToken).ConfigureAwait(false);
            if (!livePitRes.IsSuccess)
            {
                if (transportMode == SamsungOdinTransportMode.NativeLokeUsb)
                {
                    return Result<string>.Failure(
                        livePitRes.Error.Code,
                        $"Failed to read live device PIT table prior to Native Loke flashing: {livePitRes.Error.Message}");
                }
            }
            else if (SamsungFirmwareSafetyParser.ParsePitEntries(livePitRes.Value).Count > 0)
            {
                effectivePitOutput = livePitRes.Value;
            }
        }

        var validationRes = await ValidateOdinPlanAsync(
            slotsList,
            samsungDiagnostics,
            downloadInfo,
            effectivePitOutput,
            transportMode,
            cancellationToken).ConfigureAwait(false);

        if (!validationRes.IsSuccess)
        {
            return Result<string>.Failure(validationRes.Error);
        }

        if (!validationRes.Value.CanFlash)
        {
            var blockers = validationRes.Value.Checks.Where(c => c.Status == FirmwareCheckStatus.Block).Select(c => c.Detail);
            return Result<string>.Failure(ErrorCode.ValidationFailed, $"Pre-flash checks blocked flashing: {string.Join(" ", blockers)}");
        }

        var pitPath = slotsList.FirstOrDefault(s => s.Slot == SamsungOdinSlot.Pit)?.FilePath;
        var slotSummary = string.Join(", ", slotsList.Select(s => $"{s.Slot}: {Path.GetFileName(s.FilePath)}"));
        var targetLabel = samsungDiagnostics?.Model ?? "Samsung Download Device";

        var def = new OperationDefinition<string>
        {
            Name = $"Flash Samsung Odin ({slotsList.Count} slot(s)) to {targetLabel}",
            Category = OperationCategory.Firmware,
            Risk = RiskLevel.Critical,
            DeviceSerial = samsungDiagnostics?.DeviceSerial ?? "SAMSUNG_ODIN",
            LockMode = DeviceLockMode.Exclusive,
            Confirmation = new ConfirmationRequest
            {
                Title = "Flash Verified Samsung Odin Firmware?",
                Message = $"Extract and flash {slotsList.Count} Odin slot(s) onto {targetLabel} via {transportMode}? Do NOT unplug the USB cable during flashing.",
                Risk = RiskLevel.Critical,
                DataLossPossible = true,
                ConfirmButtonText = "Flash Samsung Firmware",
                DeviceSerial = samsungDiagnostics?.DeviceSerial ?? "DOWNLOAD_MODE",
                DeviceName = targetLabel,
                Details =
                [
                    $"Slots: {slotSummary}",
                    validationRes.Value.IncludesUserDataWipeCsc
                        ? "WARNING: CSC slot included — user data WILL BE WIPED!"
                        : "HOME_CSC / non-wipe configuration.",
                    "Stock Samsung firmware signing & anti-rollback SW REV are enforced by the bootloader.",
                ],
            },
            ExecuteAsync = async ctx =>
            {
                var stagingDir = Path.Combine(Path.GetTempPath(), "droidforge-odin-" + Guid.NewGuid().ToString("N"));
                try
                {
                    ctx.ReportProgress(20.0, "Re-verifying MD5 & extracting .img/.lz4 partitions into staging...");
                    progress?.Report(new SamsungFlashProgress(0, 0, "STAGING", 10.0, "Re-verifying MD5 & extracting .img/.lz4 partitions into staging..."));
                    var extracted = await SamsungTarMd5Inspector.ExtractPartitionsForFlashingAsync(
                        slotsList,
                        stagingDir,
                        ctx.CancellationToken).ConfigureAwait(false);

                    if (extracted.Count == 0)
                    {
                        return Result<string>.Failure(ErrorCode.ValidationFailed, "No flashable allowlisted partition images were extracted from loaded slots.");
                    }

                    ctx.ReportProgress(35.0, $"Flashing {extracted.Count} partition(s) via {transportMode}...");
                    long totalBytes = 0;
                    var flashProgress = new ScaledOdinProgress(p =>
                    {
                        if (p.TotalBytes > 0)
                        {
                            totalBytes = p.TotalBytes;
                        }

                        var scaled = 20.0 + (p.Percent * 0.78);
                        ctx.ReportProgress(scaled, p.Detail);
                        progress?.Report(p with { Percent = scaled });
                    });
                    var flashRes = await downloadClient.FlashOdinPartitionsAsync(
                        extracted,
                        pitPath,
                        noReboot,
                        transportMode,
                        flashProgress,
                        ctx.CancellationToken).ConfigureAwait(false);
                    if (flashRes.IsSuccess)
                    {
                        ctx.ReportProgress(100.0, flashRes.Value);
                        progress?.Report(new SamsungFlashProgress(totalBytes, totalBytes, "COMPLETE", 100.0, flashRes.Value));
                    }

                    var now = timeProvider.GetUtcNow();
                    await firmwareRepository.RecordHistoryAsync(
                        new FirmwareHistoryEntry(
                            Guid.NewGuid().ToString("N"),
                            $"odin:{samsungDiagnostics?.Model ?? "samsung"}",
                            samsungDiagnostics?.DeviceSerial ?? "DOWNLOAD_MODE",
                            $"Heimdall Flash ({string.Join("+", slotsList.Select(s => s.Slot))})",
                            flashRes.IsSuccess ? "Success" : $"Failed: {flashRes.Error.Message}",
                            now),
                        CancellationToken.None).ConfigureAwait(false);

                    return flashRes;
                }
                finally
                {
                    try
                    {
                        if (Directory.Exists(stagingDir))
                        {
                            Directory.Delete(stagingDir, recursive: true);
                        }
                    }
                    catch
                    {
                        // Best-effort staging cleanup.
                    }
                }
            },
        };

        var (_, outcome) = await operationEngine.RunAsync(def, cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    private sealed class ScaledOdinProgress(Action<SamsungFlashProgress> onReport) : IProgress<SamsungFlashProgress>
    {
        public void Report(SamsungFlashProgress value) => onReport(value);
    }
}
