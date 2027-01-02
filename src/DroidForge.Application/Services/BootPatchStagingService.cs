using System.IO.Compression;
using DroidForge.Application.UseCases;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Application.Services;

/// <summary>
/// Orchestrates the guided stock <c>boot.img</c> / <c>init_boot.img</c> patching lifecycle:
/// stock image extraction (from live root, AOSP <c>payload.bin</c> / OTA <c>.zip</c>, Fastboot <c>.zip</c>,
/// or Samsung <c>AP_*.tar.md5</c>), push to <c>/sdcard/Download</c>,
/// pulling Magisk/KernelSU-patched outputs, Odin <c>.tar.md5</c> wrapping, and Firmware Center staging.
/// </summary>
public interface IBootPatchStagingService
{
    BootPatchGuidance GetGuidanceForSelectedDevice();

    Task<Result<BootImageInspection>> PrepareStockBootImageAsync(
        string sourceFilePath,
        string workingDirectory,
        CancellationToken cancellationToken = default);

    Task<Result<string>> PushImageToDeviceDownloadAsync(
        string serial,
        string localImagePath,
        CancellationToken cancellationToken = default);

    Task<Result<BootImageInspection>> PullLatestPatchedImageAsync(
        string serial,
        string localDestinationDirectory,
        CancellationToken cancellationToken = default);

    Task<Result<OdinTarPackagedImage>> PackageForSamsungOdinTarAsync(
        string patchedImagePath,
        string outputDirectory,
        bool appendMd5Footer = true,
        CancellationToken cancellationToken = default);

    Task<Result<FirmwarePackageRecord>> StageImageInFirmwareLibraryAsync(
        string imagePath,
        string? manufacturer,
        string? model,
        CancellationToken cancellationToken = default);

    Task<Result<FirmwarePackageRecord>> StageImageInFirmwareLibraryAsync(
        string imagePath,
        string? manufacturer,
        string? model,
        string? targetPartitionOverride,
        CancellationToken cancellationToken = default) =>
        StageImageInFirmwareLibraryAsync(imagePath, manufacturer, model, cancellationToken);
}

public sealed class BootPatchStagingService(
    IDeviceRegistry deviceRegistry,
    IFileManagerService fileManagerService,
    ITransferQueueService transferQueueService,
    IFirmwareCenterService firmwareCenterService) : IBootPatchStagingService
{
    private static readonly RemotePath RemoteDownloadDir = RemotePath.Create("/sdcard/Download");
    private static readonly HashSet<string> TargetBootPartitions = new(StringComparer.OrdinalIgnoreCase)
    {
        "INIT_BOOT",
        "BOOT",
        "VENDOR_BOOT",
    };

    public BootPatchGuidance GetGuidanceForSelectedDevice()
    {
        var dev = deviceRegistry.SelectedDevice;
        var info = dev?.Info;
        var props = info?.Properties ?? [];
        var abProp = props.FirstOrDefault(p => p.Key.Equals("ro.build.ab_update", StringComparison.OrdinalIgnoreCase))?.Value;
        var dynProp = props.FirstOrDefault(p => p.Key.Equals("ro.boot.dynamic_partitions", StringComparison.OrdinalIgnoreCase))?.Value;
        var manufacturer = info?.Manufacturer ?? info?.Model ?? dev?.ListingModel;
        bool? abSlots = !string.IsNullOrWhiteSpace(info?.ActiveSlot)
            ? true
            : string.Equals(abProp, "true", StringComparison.OrdinalIgnoreCase)
                ? true
                : null;
        return BootImageInspector.RecommendPartitionTarget(
            sdkInt: info?.SdkLevel,
            manufacturer: manufacturer,
            supportsAbSlots: abSlots,
            activeSlotSuffix: info?.ActiveSlot,
            isDynamicPartitions: string.Equals(dynProp, "true", StringComparison.OrdinalIgnoreCase));
    }

    public async Task<Result<BootImageInspection>> PrepareStockBootImageAsync(
        string sourceFilePath,
        string workingDirectory,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath) || !File.Exists(sourceFilePath))
        {
            return Result<BootImageInspection>.Failure(ErrorCode.ValidationFailed, "Selected stock boot or AP archive file was not found on disk.");
        }

        if (!LocalDestinationGuard.TryValidateRootDirectory(workingDirectory, out var safeWorkDir, out var dirErr))
        {
            return Result<BootImageInspection>.Failure(ErrorCode.ValidationFailed, dirErr ?? "Invalid staging directory.");
        }

        var lower = sourceFilePath.ToLowerInvariant();
        if (lower.EndsWith(".tar", StringComparison.Ordinal) || lower.EndsWith(".tar.md5", StringComparison.Ordinal))
        {
            var inspectedSlot = await SamsungTarMd5Inspector.InspectAsync(SamsungOdinSlot.AP, sourceFilePath, cancellationToken)
                .ConfigureAwait(false);
            if (inspectedSlot.HasUnsafeEntries || inspectedSlot.Md5Verified == false)
            {
                return Result<BootImageInspection>.Failure(ErrorCode.VerificationFailed, "Samsung AP archive failed integrity or safety verification.");
            }

            var extractDir = Path.Combine(safeWorkDir, $"boot_extract_{DateTimeOffset.UtcNow:yyyyMMdd_HHmmss}");
            var extracted = await SamsungTarMd5Inspector.ExtractSpecificPartitionsAsync(
                inspectedSlot,
                extractDir,
                TargetBootPartitions,
                cancellationToken).ConfigureAwait(false);

            var chosenPath = extracted.TryGetValue("INIT_BOOT", out var initBootPath)
                ? initBootPath
                : extracted.TryGetValue("BOOT", out var bootPath)
                    ? bootPath
                    : extracted.TryGetValue("VENDOR_BOOT", out var vendorBootPath)
                        ? vendorBootPath
                        : null;

            if (string.IsNullOrWhiteSpace(chosenPath))
            {
                return Result<BootImageInspection>.Failure(
                    ErrorCode.ValidationFailed,
                    "No init_boot.img or boot.img image found inside the selected Samsung AP archive.");
            }

            var imgInfo = await BootImageInspector.InspectBootImageAsync(chosenPath, cancellationToken).ConfigureAwait(false);
            return Result<BootImageInspection>.Success(imgInfo);
        }

        if (lower.EndsWith(".zip", StringComparison.Ordinal) || lower.EndsWith(".bin", StringComparison.Ordinal))
        {
            var inspection = await FirmwareArchiveInspector.InspectAsync(sourceFilePath, cancellationToken).ConfigureAwait(false);
            if (inspection.HasUnsafeArchiveEntries)
            {
                return Result<BootImageInspection>.Failure(
                    ErrorCode.ValidationFailed,
                    $"Archive failed security/format inspection: {string.Join(" ", inspection.Notes)}");
            }

            var extractDir = Path.Combine(safeWorkDir, $"boot_extract_{DateTimeOffset.UtcNow:yyyyMMdd_HHmmss}");
            Directory.CreateDirectory(extractDir);

            if (inspection.HasPayloadBin)
            {
                var available = inspection.Partitions.Select(p => p.PartitionName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var preferred = new[] { "init_boot", "boot", "vendor_boot" }
                    .FirstOrDefault(p => available.Contains(p));
                if (string.IsNullOrWhiteSpace(preferred))
                {
                    return Result<BootImageInspection>.Failure(
                        ErrorCode.ValidationFailed,
                        "No init_boot, boot, or vendor_boot partition was found in payload.bin.");
                }

                var extRes = await PayloadBinExtractor.ExtractPartitionsAsync(
                    sourceFilePath,
                    [preferred],
                    extractDir,
                    progress: null,
                    cancellationToken).ConfigureAwait(false);
                if (!extRes.IsSuccess)
                {
                    return Result<BootImageInspection>.Failure(extRes.Error);
                }

                if (!extRes.Value.ExtractedImagePaths.TryGetValue(preferred, out var extractedImg))
                {
                    return Result<BootImageInspection>.Failure(ErrorCode.ValidationFailed, $"Partition '{preferred}' did not produce an output image.");
                }

                var imgInfo = await BootImageInspector.InspectBootImageAsync(extractedImg, cancellationToken).ConfigureAwait(false);
                return Result<BootImageInspection>.Success(imgInfo);
            }

            if (lower.EndsWith(".zip", StringComparison.Ordinal))
            {
                using var zip = ZipFile.OpenRead(sourceFilePath);
                string[] preferredEntries = ["init_boot.img", "boot.img", "vendor_boot.img"];
                ZipArchiveEntry? chosenEntry = null;
                foreach (var targetImg in preferredEntries)
                {
                    chosenEntry = zip.Entries.FirstOrDefault(e =>
                        !FirmwareArchiveInspector.IsUnsafeZipEntryName(e.FullName) &&
                        Path.GetFileName(e.FullName).Equals(targetImg, StringComparison.OrdinalIgnoreCase));
                    if (chosenEntry is not null) break;
                }

                if (chosenEntry is null)
                {
                    return Result<BootImageInspection>.Failure(
                        ErrorCode.ValidationFailed,
                        "Selected .zip does not contain payload.bin or init_boot.img / boot.img.");
                }

                var outFileName = Path.GetFileName(chosenEntry.FullName);
                if (!LocalDestinationGuard.TryResolveContainedPath(extractDir, [outFileName], out var outImgPath, out var pathErr))
                {
                    return Result<BootImageInspection>.Failure(ErrorCode.ValidationFailed, pathErr ?? "Unsafe ZIP entry name.");
                }

                await using (var entryStream = chosenEntry.Open())
                await using (var outStream = new FileStream(outImgPath, FileMode.Create, FileAccess.Write, FileShare.None, 256 * 1024, useAsync: true))
                {
                    await entryStream.CopyToAsync(outStream, cancellationToken).ConfigureAwait(false);
                }

                var imgInfo = await BootImageInspector.InspectBootImageAsync(outImgPath, cancellationToken).ConfigureAwait(false);
                return Result<BootImageInspection>.Success(imgInfo);
            }
        }

        if (lower.EndsWith(".img", StringComparison.Ordinal))
        {
            var imgInfo = await BootImageInspector.InspectBootImageAsync(sourceFilePath, cancellationToken).ConfigureAwait(false);
            return Result<BootImageInspection>.Success(imgInfo);
        }

        return Result<BootImageInspection>.Failure(
            ErrorCode.ValidationFailed,
            "Unsupported file type. Select a stock .img, OTA .zip, payload.bin, or Samsung AP_*.tar / .tar.md5 package.");
    }

    public async Task<Result<string>> PushImageToDeviceDownloadAsync(
        string serial,
        string localImagePath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(localImagePath) || !File.Exists(localImagePath))
        {
            return Result<string>.Failure(ErrorCode.ValidationFailed, "Staged stock boot image not found on disk.");
        }

        var enqueueRes = await transferQueueService.EnqueueUploadAsync(
            serial,
            localImagePath,
            RemoteDownloadDir,
            remoteFileNameOverride: Path.GetFileName(localImagePath),
            conflictPolicy: TransferConflictPolicy.OverwriteWithConfirmation,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (!enqueueRes.IsSuccess)
        {
            return Result<string>.Failure(enqueueRes.Error);
        }

        var finished = await transferQueueService.WaitForJobAsync(enqueueRes.Value.Id, cancellationToken).ConfigureAwait(false);
        if (finished is null || finished.State != TransferJobState.Completed)
        {
            return Result<string>.Failure(
                ErrorCode.CommandFailed,
                finished?.ErrorMessage ?? "Uploading boot image to /sdcard/Download did not complete.");
        }

        return Result<string>.Success($"/sdcard/Download/{Path.GetFileName(localImagePath)}");
    }

    public async Task<Result<BootImageInspection>> PullLatestPatchedImageAsync(
        string serial,
        string localDestinationDirectory,
        CancellationToken cancellationToken = default)
    {
        if (!LocalDestinationGuard.TryValidateRootDirectory(localDestinationDirectory, out var safeDest, out var dirErr))
        {
            return Result<BootImageInspection>.Failure(ErrorCode.ValidationFailed, dirErr ?? "Select a valid host destination folder.");
        }

        var listRes = await fileManagerService.ListDirectoryAsync(serial, RemoteDownloadDir, cancellationToken).ConfigureAwait(false);
        if (!listRes.IsSuccess)
        {
            return Result<BootImageInspection>.Failure(listRes.Error);
        }

        var patchedCandidate = listRes.Value.Entries
            .Where(e => !e.IsDirectory && IsPatchedBootFileName(e.Name))
            .OrderByDescending(e => e.ModifiedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();

        if (patchedCandidate is null)
        {
            return Result<BootImageInspection>.Failure(
                ErrorCode.ValidationFailed,
                "No patched image matching *patched*.img (Magisk/KernelSU/APatch) was found in /sdcard/Download.");
        }

        var remoteSource = RemotePath.Create(patchedCandidate.FullPath);
        var enqueueRes = await transferQueueService.EnqueueDownloadAsync(
            serial,
            remoteSource,
            safeDest,
            hostFileNameOverride: patchedCandidate.Name,
            conflictPolicy: TransferConflictPolicy.OverwriteWithConfirmation,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (!enqueueRes.IsSuccess)
        {
            return Result<BootImageInspection>.Failure(enqueueRes.Error);
        }

        var finished = await transferQueueService.WaitForJobAsync(enqueueRes.Value.Id, cancellationToken).ConfigureAwait(false);
        if (finished is null || finished.State != TransferJobState.Completed)
        {
            return Result<BootImageInspection>.Failure(
                ErrorCode.CommandFailed,
                finished?.ErrorMessage ?? "Pulling patched boot image from phone failed.");
        }

        var localPath = finished.DestinationPath;
        var inspected = await BootImageInspector.InspectBootImageAsync(localPath, cancellationToken).ConfigureAwait(false);
        return Result<BootImageInspection>.Success(inspected);
    }

    public async Task<Result<OdinTarPackagedImage>> PackageForSamsungOdinTarAsync(
        string patchedImagePath,
        string outputDirectory,
        bool appendMd5Footer = true,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(patchedImagePath) || !File.Exists(patchedImagePath))
        {
            return Result<OdinTarPackagedImage>.Failure(ErrorCode.ValidationFailed, "Patched .img file was not found on disk.");
        }

        if (!LocalDestinationGuard.TryValidateRootDirectory(outputDirectory, out var safeOutDir, out var dirErr))
        {
            return Result<OdinTarPackagedImage>.Failure(ErrorCode.ValidationFailed, dirErr ?? "Select a valid output folder.");
        }

        var partitionName = BootImageInspector.InferTargetPartitionName(Path.GetFileName(patchedImagePath));
        var entryImgName = $"{partitionName}.img";
        var ext = appendMd5Footer ? ".tar.md5" : ".tar";
        var stem = Path.GetFileNameWithoutExtension(patchedImagePath);
        var outTarPath = Path.Combine(safeOutDir, $"AP_PATCHED_{stem}{ext}");

        var packaged = await SamsungTarMd5Inspector.CreateSingleImageOdinTarAsync(
            patchedImagePath,
            entryImgName,
            outTarPath,
            appendMd5Footer,
            cancellationToken).ConfigureAwait(false);

        return Result<OdinTarPackagedImage>.Success(packaged);
    }

    public Task<Result<FirmwarePackageRecord>> StageImageInFirmwareLibraryAsync(
        string imagePath,
        string? manufacturer,
        string? model,
        CancellationToken cancellationToken = default) =>
        StageImageInFirmwareLibraryAsync(imagePath, manufacturer, model, targetPartitionOverride: null, cancellationToken);

    public async Task<Result<FirmwarePackageRecord>> StageImageInFirmwareLibraryAsync(
        string imagePath,
        string? manufacturer,
        string? model,
        string? targetPartitionOverride,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
        {
            return Result<FirmwarePackageRecord>.Failure(ErrorCode.ValidationFailed, "Patched .img file not found on disk.");
        }

        var parentDir = Path.GetDirectoryName(imagePath);
        if (!LocalDestinationGuard.TryValidateRootDirectory(parentDir, out var canonicalParent, out var parentErr)
            || !LocalDestinationGuard.TryEnsureNoReparsePointEscape(canonicalParent, imagePath, out parentErr))
        {
            return Result<FirmwarePackageRecord>.Failure(
                ErrorCode.ValidationFailed,
                parentErr ?? "Patched .img path failed safety validation.");
        }

        var fileName = Path.GetFileName(imagePath);
        var rawStem = Path.GetFileNameWithoutExtension(fileName).ToLowerInvariant();
        var isAlreadyAllowlisted = FirmwareArchiveInspector.IsAllowlistedPartitionName(rawStem);
        var isPatched = IsPatchedBootFileName(fileName);
        if (!isAlreadyAllowlisted && !isPatched)
        {
            return Result<FirmwarePackageRecord>.Failure(
                ErrorCode.ValidationFailed,
                $"Image '{fileName}' is not an allowlisted partition image or recognized patched boot image.");
        }

        var importPath = imagePath;
        var inspected = await BootImageInspector.InspectBootImageAsync(imagePath, cancellationToken).ConfigureAwait(false);
        if (!isAlreadyAllowlisted)
        {
            var normalizedOverride = !string.IsNullOrWhiteSpace(targetPartitionOverride)
                ? BootImageInspector.InferTargetPartitionName(targetPartitionOverride.Trim())
                : null;
            var targetPartition = FirmwareArchiveInspector.IsAllowlistedPartitionName(normalizedOverride)
                ? normalizedOverride!
                : FirmwareArchiveInspector.IsAllowlistedPartitionName(inspected.TargetPartitionName)
                    ? inspected.TargetPartitionName
                    : BootImageInspector.InferTargetPartitionName(fileName);

            var stageSubDir = Path.Combine(canonicalParent, $"df_fw_stage_{Guid.NewGuid():N}");
            Directory.CreateDirectory(stageSubDir);
            if (!LocalDestinationGuard.TryResolveContainedPath(stageSubDir, [$"{targetPartition}.img"], out var stagedPartitionPath, out var stageErr)
                || !LocalDestinationGuard.TryEnsureNoReparsePointEscape(stageSubDir, stagedPartitionPath, out stageErr))
            {
                return Result<FirmwarePackageRecord>.Failure(
                    ErrorCode.ValidationFailed,
                    stageErr ?? "Unable to prepare safe Firmware Center staging path.");
            }

            await using (var src = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true))
            await using (var dst = new FileStream(stagedPartitionPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true))
            {
                await src.CopyToAsync(dst, cancellationToken).ConfigureAwait(false);
            }

            importPath = stagedPartitionPath;
        }

        var cleanMfg = string.IsNullOrWhiteSpace(manufacturer) ? "Generic" : manufacturer.Trim();
        var cleanModel = string.IsNullOrWhiteSpace(model) ? "TargetDevice" : model.Trim();
        var importReq = new FirmwareImportRequest(
            ArchivePath: importPath,
            Manufacturer: cleanMfg,
            Model: cleanModel,
            HardwareVariant: null,
            Region: null,
            BuildNumber: $"ROOT_PATCHED_{DateTimeOffset.UtcNow:yyyyMMdd_HHmm}",
            ExpectedSha256: inspected.Sha256);

        var importRes = await firmwareCenterService.ImportPackageAsync(importReq, cancellationToken).ConfigureAwait(false);
        return importRes.IsSuccess
            ? Result<FirmwarePackageRecord>.Success(importRes.Value.Record)
            : Result<FirmwarePackageRecord>.Failure(importRes.Error);
    }

    internal static bool IsPatchedBootFileName(string name) =>
        name.EndsWith(".img", StringComparison.OrdinalIgnoreCase) &&
        (name.Contains("magisk_patched", StringComparison.OrdinalIgnoreCase) ||
         name.Contains("kernelsu_patched", StringComparison.OrdinalIgnoreCase) ||
         name.Contains("apatch_patched", StringComparison.OrdinalIgnoreCase) ||
         name.Contains("_patched", StringComparison.OrdinalIgnoreCase));
}
