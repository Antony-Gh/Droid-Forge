using DroidForge.Application.UseCases;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Protocols;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Application.Services;

public enum EmbeddedMirrorSetupAction
{
    Ready = 0,
    FfmpegMissing = 1,
    InstallAndPinLocalApk = 2,
    UpgradeAndPinLocalApk = 3,
    PinAlreadyInstalled = 4,
    PickCompanionApk = 5,
    DeviceNotReady = 6,
}

public sealed record EmbeddedMirrorPreflightResult(
    EmbeddedMirrorSetupAction Action,
    bool IsFfmpegReady,
    FfmpegStatusInfo FfmpegStatus,
    CompanionVerificationResult? CompanionStatus,
    CompanionApkCandidate? LocalApkCandidate,
    LocalApkInspection? LocalApkDetails,
    CompanionHelperProfile? ProposedProfile,
    string Summary);

/// <summary>
/// Automates embedded mirroring and companion helper readiness checks, local APK discovery,
/// ADB installation, and user-confirmed X.509 SHA-256 signer pinning across platforms.
/// </summary>
public interface IEmbeddedMirrorSetupService
{
    Task<Result<EmbeddedMirrorPreflightResult>> InspectPrerequisitesAsync(
        string serial,
        CancellationToken cancellationToken = default);

    Task<Result<CompanionVerificationResult>> InstallAndPinCompanionAsync(
        string serial,
        string localApkPath,
        CancellationToken cancellationToken = default);

    Task<Result<CompanionVerificationResult>> PinInstalledCompanionAsync(
        string serial,
        CancellationToken cancellationToken = default);
}

public sealed class EmbeddedMirrorSetupService(
    IDeviceRegistry deviceRegistry,
    ISettingsService settingsService,
    ICompanionVerificationService companionVerificationService,
    IAppManagerService appManagerService,
    ILocalApkInspector localApkInspector,
    IFfmpegToolManager ffmpegToolManager,
    ICompanionApkLocator? companionApkLocator = null,
    IAdbPackageClient? packageClient = null,
    IAdbSyncClient? syncClient = null) : IEmbeddedMirrorSetupService
{
    public async Task<Result<EmbeddedMirrorPreflightResult>> InspectPrerequisitesAsync(
        string serial,
        CancellationToken cancellationToken = default)
    {
        var ffmpegStatus = ffmpegToolManager.DetectInstalled();
        if (!DeviceSerial.TryCreate(serial, out var validatedSerial))
        {
            return Result<EmbeddedMirrorPreflightResult>.Success(new EmbeddedMirrorPreflightResult(
                EmbeddedMirrorSetupAction.DeviceNotReady,
                ffmpegStatus.IsAvailable,
                ffmpegStatus,
                null,
                null,
                null,
                null,
                "Device serial is invalid."));
        }

        var device = deviceRegistry.Devices.FirstOrDefault(d =>
            string.Equals(d.Serial, validatedSerial.Value.Value, StringComparison.Ordinal));
        if (device is null || device.Engine != DeviceEngine.Adb || device.Status != DeviceStatus.Online || device.Mode != DeviceMode.System)
        {
            return Result<EmbeddedMirrorPreflightResult>.Success(new EmbeddedMirrorPreflightResult(
                EmbeddedMirrorSetupAction.DeviceNotReady,
                ffmpegStatus.IsAvailable,
                ffmpegStatus,
                null,
                null,
                null,
                null,
                "Select an online ADB device in System mode before preparing embedded mirroring."));
        }

        var configuredProfile = settingsService.Current.CompanionProfile;
        var effectivePackageId = string.IsNullOrWhiteSpace(configuredProfile?.PackageName)
            ? CompanionProtocolConstants.DefaultCompanionPackageId
            : configuredProfile.PackageName.Trim();

        CompanionVerificationResult? companionStatus = null;
        if (configuredProfile is not null && !string.IsNullOrWhiteSpace(configuredProfile.PackageName))
        {
            var verifyRes = await companionVerificationService.InspectCompanionAsync(
                validatedSerial.Value.Value,
                configuredProfile,
                cancellationToken).ConfigureAwait(false);
            if (verifyRes.IsSuccess)
            {
                companionStatus = verifyRes.Value;
            }
        }

        // Discover and inspect a matching local APK candidate (if available on host disk).
        var (localCandidate, localDetails) = await FindMatchingLocalApkAsync(effectivePackageId, cancellationToken)
            .ConfigureAwait(false);

        if (companionStatus?.State == CompanionVerificationState.Verified)
        {
            if (localCandidate is not null
                && localDetails is not null
                && IsLocalApkUpgradeCandidate(
                    localDetails,
                    companionStatus.InstalledVersionCode,
                    companionStatus.ObservedSignerSha256,
                    checkSignerDifference: false))
            {
                return Result<EmbeddedMirrorPreflightResult>.Success(new EmbeddedMirrorPreflightResult(
                    EmbeddedMirrorSetupAction.UpgradeAndPinLocalApk,
                    ffmpegStatus.IsAvailable,
                    ffmpegStatus,
                    companionStatus,
                    localCandidate,
                    localDetails,
                    BuildProfileFromApk(localDetails),
                    $"Local DroidForge Companion v{localDetails.VersionName ?? localDetails.VersionCode?.ToString() ?? "?"} ready to update & pin on {device.DisplayName}."));
            }

            var action = ffmpegStatus.IsAvailable
                ? EmbeddedMirrorSetupAction.Ready
                : EmbeddedMirrorSetupAction.FfmpegMissing;

            var summary = ffmpegStatus.IsAvailable
                ? "Companion verified and LGPL FFmpeg detected. Ready for embedded mirroring."
                : "Companion is verified, but LGPL FFmpeg was not detected on this host.";

            return Result<EmbeddedMirrorPreflightResult>.Success(new EmbeddedMirrorPreflightResult(
                action,
                ffmpegStatus.IsAvailable,
                ffmpegStatus,
                companionStatus,
                localCandidate,
                localDetails,
                configuredProfile,
                summary));
        }

        // Probe the device for an existing (unpinned or pre-installed) companion package.
        var probeProfile = new CompanionHelperProfile
        {
            DisplayName = string.IsNullOrWhiteSpace(configuredProfile?.DisplayName)
                ? "DroidForge Companion"
                : configuredProfile.DisplayName,
            PackageName = effectivePackageId,
            ExpectedSignerSha256 = null,
            MinVersionCode = null,
            AllowBaseApkPullFallback = true,
        };

        var probeRes = await companionVerificationService.InspectCompanionAsync(
            validatedSerial.Value.Value,
            probeProfile,
            cancellationToken).ConfigureAwait(false);

        var probed = probeRes.IsSuccess ? probeRes.Value : null;
        var effectiveStatus = companionStatus ?? probed;
        var isInstalledOnDevice = probed is not null
            && probed.State is not CompanionVerificationState.NotInstalled
                and not CompanionVerificationState.NotConfigured;

        // If installed on device and local Release APK is strictly newer (or signer mismatched against our local APK), prefer Install/Upgrade + Pin.
        if (localCandidate is not null && localDetails is not null)
        {
            var observedOnDeviceSha = await ResolveInstalledSha256Async(
                validatedSerial.Value,
                effectivePackageId,
                probed?.ObservedSignerSha256,
                cancellationToken).ConfigureAwait(false);

            var shouldUpgrade = isInstalledOnDevice
                && IsLocalApkUpgradeCandidate(
                    localDetails,
                    probed?.InstalledVersionCode,
                    observedOnDeviceSha,
                    checkSignerDifference: true);

            var proposedFromLocal = BuildProfileFromApk(localDetails);

            if (!isInstalledOnDevice || shouldUpgrade || companionStatus?.State == CompanionVerificationState.Mismatch)
            {
                var action = isInstalledOnDevice
                    ? EmbeddedMirrorSetupAction.UpgradeAndPinLocalApk
                    : EmbeddedMirrorSetupAction.InstallAndPinLocalApk;
                var summary = isInstalledOnDevice
                    ? $"Local DroidForge Companion v{localDetails.VersionName ?? localDetails.VersionCode?.ToString() ?? "?"} ready to update & pin on {device.DisplayName}."
                    : $"Found DroidForge Companion APK ({localCandidate.SourceDescription}) ready to install & pin on {device.DisplayName}.";

                return Result<EmbeddedMirrorPreflightResult>.Success(new EmbeddedMirrorPreflightResult(
                    action,
                    ffmpegStatus.IsAvailable,
                    ffmpegStatus,
                    effectiveStatus,
                    localCandidate,
                    localDetails,
                    proposedFromLocal,
                    summary));
            }
        }

        if (isInstalledOnDevice)
        {
            var observedSha = await ResolveInstalledSha256Async(
                validatedSerial.Value,
                effectivePackageId,
                probed?.ObservedSignerSha256,
                cancellationToken).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(observedSha))
            {
                var pinProfile = new CompanionHelperProfile
                {
                    DisplayName = probeProfile.DisplayName,
                    PackageName = effectivePackageId,
                    ExpectedSignerSha256 = observedSha.Trim().ToUpperInvariant(),
                    MinVersionCode = probed?.InstalledVersionCode,
                    AllowBaseApkPullFallback = true,
                };

                var updatedProbed = probed! with { ObservedSignerSha256 = pinProfile.ExpectedSignerSha256 };
                return Result<EmbeddedMirrorPreflightResult>.Success(new EmbeddedMirrorPreflightResult(
                    EmbeddedMirrorSetupAction.PinAlreadyInstalled,
                    ffmpegStatus.IsAvailable,
                    ffmpegStatus,
                    updatedProbed,
                    localCandidate,
                    localDetails,
                    pinProfile,
                    $"'{effectivePackageId}' is installed on {device.DisplayName} and ready to pin its observed SHA-256 signer."));
            }
        }

        return Result<EmbeddedMirrorPreflightResult>.Success(new EmbeddedMirrorPreflightResult(
            EmbeddedMirrorSetupAction.PickCompanionApk,
            ffmpegStatus.IsAvailable,
            ffmpegStatus,
            effectiveStatus,
            localCandidate,
            localDetails,
            null,
            $"No local DroidForge Companion APK was found and '{effectivePackageId}' could not be auto-pinned from the device. Select the APK file to install & pin."));
    }

    private static bool IsLocalApkUpgradeCandidate(
        LocalApkInspection localDetails,
        long? installedVersionCode,
        string? observedOnDeviceSha,
        bool checkSignerDifference)
    {
        if (localDetails.VersionCode is { } localVer
            && installedVersionCode is { } deviceVer
            && localVer > deviceVer)
        {
            return true;
        }

        if (!checkSignerDifference)
        {
            return false;
        }

        var localSha = localDetails.Signing?.Sha256Fingerprint;
        return !string.IsNullOrWhiteSpace(observedOnDeviceSha)
            && !string.IsNullOrWhiteSpace(localSha)
            && !string.Equals(observedOnDeviceSha, localSha, StringComparison.OrdinalIgnoreCase);
    }

    public async Task<Result<CompanionVerificationResult>> InstallAndPinCompanionAsync(
        string serial,
        string localApkPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(localApkPath))
        {
            return Result<CompanionVerificationResult>.Failure(ErrorCode.ValidationFailed, "Companion APK path is required.");
        }

        if (!DeviceSerial.TryCreate(serial, out var validatedSerial))
        {
            return Result<CompanionVerificationResult>.Failure(ErrorCode.ValidationFailed, "Invalid device serial.");
        }

        var inspectRes = await localApkInspector.InspectAsync([localApkPath], cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (!inspectRes.IsSuccess)
        {
            return Result<CompanionVerificationResult>.Failure(inspectRes.Error);
        }

        var inspection = inspectRes.Value;
        if (string.IsNullOrWhiteSpace(inspection.PackageName))
        {
            return Result<CompanionVerificationResult>.Failure(
                ErrorCode.ValidationFailed,
                "Could not determine package name from companion APK.");
        }

        var (_, installOutcome) = await appManagerService.InstallApksAsync(
            validatedSerial.Value.Value,
            [localApkPath],
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!installOutcome.IsSuccess)
        {
            return Result<CompanionVerificationResult>.Failure(installOutcome.Error);
        }

        var pinnedProfile = BuildProfileFromApk(inspection);
        var saveRes = await settingsService.UpdateAsync(
            settingsService.Current with { CompanionProfile = pinnedProfile },
            cancellationToken).ConfigureAwait(false);
        if (!saveRes.IsSuccess)
        {
            return Result<CompanionVerificationResult>.Failure(saveRes.Error);
        }

        return await companionVerificationService.InspectCompanionAsync(
            validatedSerial.Value.Value,
            pinnedProfile,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<CompanionVerificationResult>> PinInstalledCompanionAsync(
        string serial,
        CancellationToken cancellationToken = default)
    {
        if (!DeviceSerial.TryCreate(serial, out var validatedSerial))
        {
            return Result<CompanionVerificationResult>.Failure(ErrorCode.ValidationFailed, "Invalid device serial.");
        }

        var current = settingsService.Current.CompanionProfile;
        var packageId = string.IsNullOrWhiteSpace(current?.PackageName)
            ? CompanionProtocolConstants.DefaultCompanionPackageId
            : current.PackageName.Trim();

        var probeProfile = new CompanionHelperProfile
        {
            DisplayName = string.IsNullOrWhiteSpace(current?.DisplayName) ? "DroidForge Companion" : current.DisplayName.Trim(),
            PackageName = packageId,
            ExpectedSignerSha256 = null,
            MinVersionCode = null,
            AllowBaseApkPullFallback = true,
        };

        var probeRes = await companionVerificationService.InspectCompanionAsync(
            validatedSerial.Value.Value,
            probeProfile,
            cancellationToken).ConfigureAwait(false);
        if (!probeRes.IsSuccess)
        {
            return probeRes;
        }

        if (probeRes.Value.State is CompanionVerificationState.NotInstalled or CompanionVerificationState.NotConfigured)
        {
            return Result<CompanionVerificationResult>.Failure(
                ErrorCode.ToolNotFound,
                probeRes.Value.Summary);
        }

        var observedSha = await ResolveInstalledSha256Async(
            validatedSerial.Value,
            packageId,
            probeRes.Value.ObservedSignerSha256,
            cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(observedSha))
        {
            return Result<CompanionVerificationResult>.Failure(
                ErrorCode.VerificationFailed,
                $"'{packageId}' is installed on the device, but its X.509 signing certificate SHA-256 could not be read automatically.");
        }

        var pinnedProfile = new CompanionHelperProfile
        {
            DisplayName = probeProfile.DisplayName,
            PackageName = packageId,
            ExpectedSignerSha256 = observedSha.Trim().ToUpperInvariant(),
            MinVersionCode = probeRes.Value.InstalledVersionCode ?? current?.MinVersionCode,
            AllowBaseApkPullFallback = true,
        };

        var saveRes = await settingsService.UpdateAsync(
            settingsService.Current with { CompanionProfile = pinnedProfile },
            cancellationToken).ConfigureAwait(false);
        if (!saveRes.IsSuccess)
        {
            return Result<CompanionVerificationResult>.Failure(saveRes.Error);
        }

        return await companionVerificationService.InspectCompanionAsync(
            validatedSerial.Value.Value,
            pinnedProfile,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<(CompanionApkCandidate? Candidate, LocalApkInspection? Details)> FindMatchingLocalApkAsync(
        string expectedPackageId,
        CancellationToken cancellationToken)
    {
        if (companionApkLocator is null)
        {
            return (null, null);
        }

        var candidates = companionApkLocator.DiscoverLocalApks();
        var matches = new List<(int PriorityIndex, CompanionApkCandidate Candidate, LocalApkInspection Details)>();
        for (var i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            cancellationToken.ThrowIfCancellationRequested();
            var inspectRes = await localApkInspector.InspectAsync([candidate.FilePath], cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (!inspectRes.IsSuccess)
            {
                continue;
            }

            if (string.Equals(inspectRes.Value.PackageName, expectedPackageId, StringComparison.Ordinal))
            {
                matches.Add((i, candidate, inspectRes.Value));
            }
        }

        if (matches.Count == 0)
        {
            return (null, null);
        }

        var best = matches
            .OrderByDescending(m => m.Details.Signing is not null && !string.IsNullOrWhiteSpace(m.Details.Signing.Sha256Fingerprint))
            .ThenByDescending(m => m.Details.VersionCode ?? 0L)
            .ThenByDescending(m => m.Candidate.IsReleaseBuild)
            .ThenBy(m => m.PriorityIndex)
            .First();

        return (best.Candidate, best.Details);
    }

    private async Task<string?> ResolveInstalledSha256Async(
        DeviceSerial serial,
        string packageId,
        string? observedFromDumpsys,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(observedFromDumpsys)
            && CompanionHelperProfile.TryNormalizeSha256Fingerprint(observedFromDumpsys, out var normalizedDumpsys)
            && normalizedDumpsys is not null)
        {
            return normalizedDumpsys;
        }

        if (packageClient is null || syncClient is null || !AndroidPackageName.TryCreate(packageId, out var pkgName, out _))
        {
            return null;
        }

        var detailsRes = await packageClient.GetPackageDetailsAsync(serial, pkgName.Value, cancellationToken)
            .ConfigureAwait(false);
        if (!detailsRes.IsSuccess)
        {
            return null;
        }

        var remotePathRaw = detailsRes.Value.BaseApkPath ?? detailsRes.Value.ApkPaths.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(remotePathRaw) || !RemotePath.TryCreate(remotePathRaw, out var remoteApk))
        {
            return null;
        }

        var tempApk = Path.Combine(Path.GetTempPath(), $"droidforge-pin-probe-{Guid.NewGuid():N}.apk");
        try
        {
            await using (var fs = new FileStream(tempApk, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                var recv = await syncClient.ReceiveFileAsync(serial, remoteApk.Value, fs, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                if (!recv.IsSuccess || recv.Value <= 0)
                {
                    return null;
                }

                await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            var inspectRes = await localApkInspector.InspectAsync([tempApk], cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (!inspectRes.IsSuccess || string.IsNullOrWhiteSpace(inspectRes.Value.Signing?.Sha256Fingerprint))
            {
                return null;
            }

            return inspectRes.Value.Signing.Sha256Fingerprint.Trim().ToUpperInvariant();
        }
        finally
        {
            if (File.Exists(tempApk))
            {
                try
                {
                    File.Delete(tempApk);
                }
                catch
                {
                }
            }
        }
    }

    private static CompanionHelperProfile BuildProfileFromApk(LocalApkInspection inspection) => new()
    {
        DisplayName = string.IsNullOrWhiteSpace(inspection.DisplayTitle) ? "DroidForge Companion" : inspection.DisplayTitle,
        PackageName = inspection.PackageName ?? CompanionProtocolConstants.DefaultCompanionPackageId,
        ExpectedSignerSha256 = string.IsNullOrWhiteSpace(inspection.Signing?.Sha256Fingerprint)
            ? null
            : inspection.Signing.Sha256Fingerprint.Trim().ToUpperInvariant(),
        MinVersionCode = inspection.VersionCode,
        AllowBaseApkPullFallback = true,
    };
}
