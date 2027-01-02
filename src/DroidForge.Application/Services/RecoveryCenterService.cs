using System.IO.Compression;
using System.Security.Cryptography;
using DroidForge.Application.Operations;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Application.Services;

public interface IRecoveryCenterService
{
    IReadOnlyList<RecoveryEntryGuide> EntryGuides { get; }

    Task<Result<OtaPackageValidation>> ValidateOtaPackageAsync(
        string localZipPath,
        string? expectedSha256 = null,
        CancellationToken cancellationToken = default);

    Task<Result<string>> SideloadOtaPackageAsync(
        string serial,
        string localZipPath,
        string? expectedSha256 = null,
        CancellationToken cancellationToken = default);

    Task<Result<RecoveryLogResult>> ReadRecoveryLogAsync(
        string serial,
        CancellationToken cancellationToken = default);

    Task<Result> RebootToRecoveryModeAsync(
        string serial,
        bool sideloadMode,
        CancellationToken cancellationToken = default);
}

public sealed class RecoveryCenterService(
    IAdbClient adbClient,
    IAdbRecoveryClient recoveryClient,
    IDeviceRegistry deviceRegistry,
    IOperationEngine operationEngine,
    TimeProvider timeProvider) : IRecoveryCenterService
{
    public IReadOnlyList<RecoveryEntryGuide> EntryGuides { get; } =
    [
        new("Google Pixel", "Power Off -> Hold Volume Down + Power -> Select 'Recovery mode' -> Hold Power + tap Volume Up", "adb reboot recovery", "Choose 'Apply update from ADB' to enter sideload mode."),
        new("Samsung Galaxy", "Connect USB to PC -> Power Off -> Hold Volume Up + Power until Samsung logo appears", "adb reboot recovery", "USB connection to host PC is required on Android 11+ Exynos/Snapdragon models."),
        new("OnePlus / OPPO / Realme", "Power Off -> Hold Volume Down + Power -> Select Language -> Recovery / Sideload", "adb reboot recovery", "Stock recovery supports signed OEM OTA zips."),
        new("Xiaomi / Redmi / POCO", "Power Off -> Hold Volume Up + Power -> Mi Recovery -> Connect with MIAssistant", "adb reboot recovery", "Use official signed recovery ROM zips matching your exact region."),
        new("Motorola", "Power Off -> Hold Volume Down + Power -> Navigate to 'Recovery Mode' with Volume keys -> Press Power", "adb reboot recovery", "Press Power + Volume Up briefly at the 'No command' screen."),
        new("Nothing", "Power Off -> Hold Volume Down + Power -> Choose 'Recovery mode'", "adb reboot recovery", "Supports official A/B OTA sideload packages."),
    ];

    public async Task<Result<OtaPackageValidation>> ValidateOtaPackageAsync(
        string localZipPath,
        string? expectedSha256 = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(localZipPath) || !File.Exists(localZipPath))
        {
            return Result<OtaPackageValidation>.Failure(ErrorCode.ValidationFailed, "Selected OTA archive does not exist on disk.");
        }

        if (!localZipPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            return Result<OtaPackageValidation>.Failure(ErrorCode.ValidationFailed, "OTA sideload packages must be .zip archives.");
        }

        try
        {
            var fi = new FileInfo(localZipPath);
            string sha256;
            await using (var fs = new FileStream(localZipPath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true))
            {
                sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(fs, cancellationToken).ConfigureAwait(false));
            }

            if (!string.IsNullOrWhiteSpace(expectedSha256)
                && !string.Equals(sha256, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return Result<OtaPackageValidation>.Failure(
                    ErrorCode.VerificationFailed,
                    $"OTA SHA-256 mismatch! Computed {sha256[..16]}... does not match expected checksum.");
            }

            var hasPayload = false;
            var hasUpdater = false;
            string? targetDevice = null;
            string? postBuild = null;
            string? securityPatch = null;
            var notes = new List<string>();

            using var zip = ZipFile.OpenRead(localZipPath);
            if (zip.Entries.Count > FirmwareArchiveInspector.MaxZipEntries)
            {
                return Result<OtaPackageValidation>.Failure(
                    ErrorCode.ValidationFailed,
                    $"OTA archive rejected: entry count ({zip.Entries.Count:N0}) exceeds safety ceiling.");
            }

            long totalUncompressed = 0;
            foreach (var entry in zip.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (FirmwareArchiveInspector.IsUnsafeZipEntryName(entry.FullName))
                {
                    return Result<OtaPackageValidation>.Failure(
                        ErrorCode.ValidationFailed,
                        $"OTA archive rejected: unsafe ZIP path-traversal entry '{entry.FullName}'.");
                }

                if (entry.Length < 0 || totalUncompressed > FirmwareArchiveInspector.MaxTotalUncompressedBytes - entry.Length)
                {
                    return Result<OtaPackageValidation>.Failure(
                        ErrorCode.ValidationFailed,
                        "OTA archive rejected: uncompressed size exceeds safety limit (potential decompression bomb).");
                }

                totalUncompressed += entry.Length;
                if (entry.Length >= FirmwareArchiveInspector.BombRatioMinBytes && entry.CompressedLength > 0)
                {
                    var ratio = (double)entry.Length / entry.CompressedLength;
                    if (ratio > FirmwareArchiveInspector.MaxSafeCompressionRatio)
                    {
                        return Result<OtaPackageValidation>.Failure(
                            ErrorCode.ValidationFailed,
                            $"OTA archive rejected: potential decompression bomb entry '{entry.FullName}' ({ratio:F0}:1 ratio).");
                    }
                }

                var name = entry.FullName.Replace('\\', '/');
                if (name.Equals("payload.bin", StringComparison.OrdinalIgnoreCase))
                {
                    hasPayload = true;
                }
                else if (name.Equals("META-INF/com/google/android/updater-script", StringComparison.OrdinalIgnoreCase))
                {
                    hasUpdater = true;
                }
                else if (name.Equals("META-INF/com/android/metadata", StringComparison.OrdinalIgnoreCase))
                {
                    var text = await FirmwareArchiveInspector.ReadBoundedUtf8Async(
                        entry,
                        FirmwareArchiveInspector.MaxMetadataTextBytes,
                        cancellationToken).ConfigureAwait(false);
                    foreach (var line in text.Split('\n'))
                    {
                        var eq = line.IndexOf('=');
                        if (eq <= 0) continue;
                        var k = line[..eq].Trim();
                        var v = line[(eq + 1)..].Trim();
                        if (k.Equals("pre-device", StringComparison.OrdinalIgnoreCase)) targetDevice = v;
                        else if (k.Equals("post-build", StringComparison.OrdinalIgnoreCase)) postBuild = v;
                        else if (k.Equals("post-security-patch-level", StringComparison.OrdinalIgnoreCase)) securityPatch = v;
                    }
                }
            }

            var isValid = hasPayload || hasUpdater;
            if (hasPayload) notes.Add("Valid A/B OTA package (payload.bin found).");
            if (hasUpdater) notes.Add("Valid legacy recovery updater-script found.");
            if (!isValid) notes.Add("Archive does not contain payload.bin or META-INF updater-script — not a valid Android OTA zip.");
            notes.Add("Integrity notice: DroidForge validates ZIP safety and local SHA-256 only; OEM cryptographic signature verification is enforced exclusively by Android Recovery on the device.");

            return Result<OtaPackageValidation>.Success(new OtaPackageValidation(
                localZipPath,
                fi.Length,
                sha256,
                isValid,
                hasPayload,
                hasUpdater,
                targetDevice,
                postBuild,
                securityPatch,
                notes));
        }
        catch (Exception ex)
        {
            return Result<OtaPackageValidation>.Failure(ErrorCode.ValidationFailed, $"Failed to inspect OTA zip: {ex.Message}");
        }
    }

    public async Task<Result<string>> SideloadOtaPackageAsync(
        string serial,
        string localZipPath,
        string? expectedSha256 = null,
        CancellationToken cancellationToken = default)
    {
        if (!DeviceSerial.TryCreate(serial, out var validatedSerial))
        {
            return Result<string>.Failure(ErrorCode.InvalidArgument, "Invalid device serial.");
        }

        var device = deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, serial, StringComparison.Ordinal));
        if (device is null || device.Engine != DeviceEngine.Adb || device.Mode != DeviceMode.Sideload)
        {
            return Result<string>.Failure(
                ErrorCode.ValidationFailed,
                "Target device must be connected in ADB Sideload mode ('Apply update from ADB' inside Android Recovery).");
        }

        var validation = await ValidateOtaPackageAsync(localZipPath, expectedSha256, cancellationToken).ConfigureAwait(false);
        if (!validation.IsSuccess)
        {
            return Result<string>.Failure(validation.Error);
        }

        if (!validation.Value.IsValidOtaZip)
        {
            return Result<string>.Failure(
                ErrorCode.ValidationFailed,
                "Archive failed OTA validation (missing payload.bin and updater-script).");
        }

        var serialObj = validatedSerial.Value;
        var def = new OperationDefinition<string>
        {
            Name = $"ADB Sideload {Path.GetFileName(localZipPath)}",
            Category = OperationCategory.Recovery,
            Risk = RiskLevel.High,
            DeviceSerial = serialObj.Value,
            LockMode = DeviceLockMode.Exclusive,
            Confirmation = new ConfirmationRequest
            {
                Title = "Confirm Authorized ADB Sideload",
                Message = $"Sideload verified OTA package '{Path.GetFileName(localZipPath)}' to {device.DisplayName}?",
                Risk = RiskLevel.High,
                DataLossPossible = false,
                ConfirmButtonText = "Start ADB Sideload",
                DeviceSerial = serialObj.Value,
                DeviceName = device.DisplayName,
                Details =
                [
                    $"SHA-256: {validation.Value.Sha256[..24]}...",
                    $"Target Device Metadata: {validation.Value.TargetDevice ?? "Not specified in metadata"}",
                    "Stock Android Recovery verifies the OEM cryptographic signature before applying the update.",
                ],
            },
            ExecuteAsync = async ctx =>
            {
                ctx.ReportProgress(8.0, "Re-verifying live Sideload state & OTA archive SHA-256...");
                var liveDevice = deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, serialObj.Value, StringComparison.Ordinal));
                if (liveDevice is null || liveDevice.Engine != DeviceEngine.Adb || liveDevice.Mode != DeviceMode.Sideload)
                {
                    return Result<string>.Failure(
                        ErrorCode.VerificationFailed,
                        $"Aborted sideload: device is no longer in ADB Sideload mode (current: {liveDevice?.Mode.ToString() ?? "Disconnected"}).");
                }

                var recheck = await ValidateOtaPackageAsync(localZipPath, validation.Value.Sha256, ctx.CancellationToken).ConfigureAwait(false);
                if (!recheck.IsSuccess || !recheck.Value.IsValidOtaZip)
                {
                    return Result<string>.Failure(
                        ErrorCode.VerificationFailed,
                        "Aborted sideload: OTA archive changed on disk or failed re-verification before transfer.");
                }

                ctx.ReportProgress(15.0, "Streaming OTA package via adb sideload...");
                var res = await recoveryClient.SideloadPackageAsync(serialObj, localZipPath, ctx.CancellationToken).ConfigureAwait(false);
                if (res.IsSuccess)
                {
                    ctx.ReportProgress(100.0, "ADB sideload completed.");
                    return res;
                }

                return Result<string>.Failure(
                    res.Error.Code,
                    $"{res.Error.Message} — If recovery rejected the package signature or connection dropped, do not force-power-off during active flashing; wait for recovery prompt and inspect /tmp/recovery.log.",
                    res.Error.TechnicalDetails);
            },
        };

        var (_, outcome) = await operationEngine.RunAsync(def, cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    public async Task<Result<RecoveryLogResult>> ReadRecoveryLogAsync(string serial, CancellationToken cancellationToken = default)
    {
        if (!DeviceSerial.TryCreate(serial, out var validatedSerial))
        {
            return Result<RecoveryLogResult>.Failure(ErrorCode.InvalidArgument, "Invalid device serial.");
        }

        var device = deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, serial, StringComparison.Ordinal));
        if (device is null || device.Engine != DeviceEngine.Adb || device.Mode != DeviceMode.Recovery)
        {
            return Result<RecoveryLogResult>.Failure(
                ErrorCode.ValidationFailed,
                "Device must be connected in ADB Recovery mode to inspect /tmp/recovery.log.");
        }

        var res = await recoveryClient.ReadRecoveryLogAsync(validatedSerial.Value, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            return Result<RecoveryLogResult>.Failure(res.Error);
        }

        return Result<RecoveryLogResult>.Success(new RecoveryLogResult(
            validatedSerial.Value.Value,
            "/tmp/recovery.log",
            timeProvider.GetUtcNow(),
            res.Value));
    }

    public async Task<Result> RebootToRecoveryModeAsync(string serial, bool sideloadMode, CancellationToken cancellationToken = default)
    {
        if (!DeviceSerial.TryCreate(serial, out var validatedSerial))
        {
            return Result.Failure(ErrorCode.InvalidArgument, "Invalid device serial.");
        }

        var device = deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, serial, StringComparison.Ordinal));
        if (device is null || device.Engine != DeviceEngine.Adb || device.Status != DeviceStatus.Online)
        {
            return Result.Failure(ErrorCode.DeviceOffline, "An online ADB device is required to reboot into Recovery.");
        }

        var serialObj = validatedSerial.Value;
        var targetMode = sideloadMode ? RebootMode.Sideload : RebootMode.Recovery;
        var def = new OperationDefinition
        {
            Name = sideloadMode ? $"Reboot {device.DisplayName} to ADB Sideload" : $"Reboot {device.DisplayName} to Recovery",
            Category = OperationCategory.Recovery,
            Risk = RiskLevel.Medium,
            DeviceSerial = serialObj.Value,
            LockMode = DeviceLockMode.Exclusive,
            Confirmation = new ConfirmationRequest
            {
                Title = sideloadMode ? "Reboot to ADB Sideload" : "Reboot to Android Recovery",
                Message = $"Reboot {device.DisplayName} into {(sideloadMode ? "ADB Sideload" : "Android Recovery")} mode?",
                Risk = RiskLevel.Medium,
                DataLossPossible = false,
                ConfirmButtonText = "Reboot",
                DeviceSerial = serialObj.Value,
                DeviceName = device.DisplayName,
            },
            ExecuteAsync = ctx => adbClient.RebootAsync(serialObj, targetMode, ctx.CancellationToken),
        };

        var (_, outcome) = await operationEngine.RunAsync(def, cancellationToken).ConfigureAwait(false);
        return outcome;
    }
}
