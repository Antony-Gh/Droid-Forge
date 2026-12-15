using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Application.Services;

/// <summary>
/// Provider-agnostic host-side detector and layered verifier for an optional, independently maintained
/// Android companion APK (<c>DF-REQ-08</c> Option B). Never requires a companion app or bundles APKs.
/// </summary>
public interface ICompanionVerificationService
{
    Task<Result<CompanionVerificationResult>> InspectCompanionAsync(
        string serial,
        CompanionHelperProfile? profile,
        CancellationToken cancellationToken = default);
}

public sealed class CompanionVerificationService(
    IAdbPackageClient packageClient,
    IAdbSyncClient syncClient,
    ILocalApkInspector localApkInspector,
    IDeviceRegistry deviceRegistry) : ICompanionVerificationService
{
    public async Task<Result<CompanionVerificationResult>> InspectCompanionAsync(
        string serial,
        CompanionHelperProfile? profile,
        CancellationToken cancellationToken = default)
    {
        if (profile is null || string.IsNullOrWhiteSpace(profile.PackageName))
        {
            return Result<CompanionVerificationResult>.Success(new CompanionVerificationResult(
                CompanionVerificationState.NotConfigured,
                CompanionVerificationSource.None,
                "No optional companion helper profile is configured. All standard ADB/Fastboot features remain available.",
                ["Configure an optional package profile in Settings if your workflow uses an external helper APK."]));
        }

        if (!AndroidPackageName.TryCreate(profile.PackageName.Trim(), out var parsedPackageName, out var pkgError))
        {
            return Result<CompanionVerificationResult>.Failure(
                ErrorCode.ValidationFailed,
                pkgError ?? $"Invalid companion package ID '{profile.PackageName}'.");
        }

        if (!DeviceSerial.TryCreate(serial, out var validatedSerial))
        {
            return Result<CompanionVerificationResult>.Failure(ErrorCode.ValidationFailed, "Invalid device serial.");
        }

        var device = deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, validatedSerial.Value.Value, StringComparison.Ordinal));
        if (device is null)
        {
            return Result<CompanionVerificationResult>.Failure(ErrorCode.DeviceNotFound, $"Device '{serial}' is not connected.");
        }

        if (device.Engine != DeviceEngine.Adb || device.Status != DeviceStatus.Online || device.Mode != DeviceMode.System)
        {
            return Result<CompanionVerificationResult>.Failure(
                ErrorCode.ValidationFailed,
                $"Companion verification requires an online ADB System device (current: {device.Engine}/{device.Status}/{device.Mode}).");
        }

        string? expectedDigest = null;
        if (!string.IsNullOrWhiteSpace(profile.ExpectedSignerSha256))
        {
            if (!CompanionHelperProfile.TryNormalizeSha256Fingerprint(profile.ExpectedSignerSha256, out expectedDigest)
                || expectedDigest is null)
            {
                return Result<CompanionVerificationResult>.Failure(
                    ErrorCode.ValidationFailed,
                    "Expected companion signer SHA-256 fingerprint must be 64 hexadecimal characters.");
            }
        }

        var detailsRes = await packageClient.GetPackageDetailsAsync(validatedSerial.Value, parsedPackageName.Value, cancellationToken)
            .ConfigureAwait(false);
        if (!detailsRes.IsSuccess || !LooksInstalled(detailsRes.Value))
        {
            var reason = detailsRes.IsSuccess
                ? "Package is not installed for the active Android user."
                : detailsRes.Error.Message;
            return Result<CompanionVerificationResult>.Success(new CompanionVerificationResult(
                CompanionVerificationState.NotInstalled,
                CompanionVerificationSource.None,
                $"Optional helper '{parsedPackageName.Value.Value}' is not installed on {device.DisplayName}.",
                [$"Package ID: {parsedPackageName.Value.Value}", reason]));
        }

        var pkgDetails = detailsRes.Value;
        var label = string.IsNullOrWhiteSpace(profile.DisplayName) ? parsedPackageName.Value.Value : profile.DisplayName.Trim();
        var details = new List<string>
        {
            $"Package: {parsedPackageName.Value.Value}",
            $"Version: {pkgDetails.VersionName ?? "unknown"} (code {pkgDetails.VersionCode?.ToString() ?? "?"})",
            $"APK signing scheme: {pkgDetails.ApkSigningVersion ?? "unspecified"}",
        };

        if (profile.MinVersionCode is { } minVersion && pkgDetails.VersionCode is { } installedVersion && installedVersion < minVersion)
        {
            details.Add($"Required minimum versionCode: {minVersion}");
            return Result<CompanionVerificationResult>.Success(new CompanionVerificationResult(
                CompanionVerificationState.Mismatch,
                CompanionVerificationSource.PackageMetadataOnly,
                $"'{label}' installed versionCode ({installedVersion}) is below required minimum ({minVersion}).",
                details,
                InstalledVersionCode: pkgDetails.VersionCode,
                InstalledVersionName: pkgDetails.VersionName,
                ObservedSignerSha256: pkgDetails.SigningCertSha256Digests.FirstOrDefault(),
                ApkSigningVersion: pkgDetails.ApkSigningVersion));
        }

        // Case A: No expected certificate fingerprint was pinned by the user -> report honest partial verification.
        if (expectedDigest is null)
        {
            var observed = pkgDetails.SigningCertSha256Digests.FirstOrDefault();
            var source = observed is not null
                ? CompanionVerificationSource.DumpsysSignatures
                : CompanionVerificationSource.PackageMetadataOnly;

            details.Add("No expected signing SHA-256 fingerprint is configured, so cryptographic identity was not verified.");
            if (observed is not null)
            {
                details.Add($"Observed signer SHA-256 (dumpsys): {observed}");
            }

            return Result<CompanionVerificationResult>.Success(new CompanionVerificationResult(
                CompanionVerificationState.PartiallyVerified,
                source,
                $"'{label}' is installed (metadata matched; signer not pinned).",
                details,
                InstalledVersionCode: pkgDetails.VersionCode,
                InstalledVersionName: pkgDetails.VersionName,
                ObservedSignerSha256: observed,
                ApkSigningVersion: pkgDetails.ApkSigningVersion));
        }

        // Case B Layer 1: Full certificate digest directly exposed via dumpsys package.
        if (pkgDetails.SigningCertSha256Digests.Count > 0)
        {
            var matched = pkgDetails.SigningCertSha256Digests.Any(d => string.Equals(d, expectedDigest, StringComparison.OrdinalIgnoreCase));
            var observed = pkgDetails.SigningCertSha256Digests[0];
            details.Add($"Expected SHA-256: {expectedDigest}");
            details.Add($"Observed SHA-256 (dumpsys): {observed}");

            return Result<CompanionVerificationResult>.Success(new CompanionVerificationResult(
                matched ? CompanionVerificationState.Verified : CompanionVerificationState.Mismatch,
                CompanionVerificationSource.DumpsysSignatures,
                matched
                    ? $"'{label}' verified cryptographically via ADB package metadata."
                    : $"Signer mismatch for '{label}': installed certificate differs from expected profile fingerprint.",
                details,
                InstalledVersionCode: pkgDetails.VersionCode,
                InstalledVersionName: pkgDetails.VersionName,
                ObservedSignerSha256: observed,
                ApkSigningVersion: pkgDetails.ApkSigningVersion));
        }

        // Case C Layer 2: Opt-in base.apk pull + LocalApkInspector X.509 extraction.
        details.Add("ADB dumpsys package metadata did not expose full X.509 certificate bytes.");
        if (!profile.AllowBaseApkPullFallback)
        {
            details.Add("Opt-in base.apk pull fallback is disabled; cryptographic identity cannot be verified from metadata alone.");
            return Result<CompanionVerificationResult>.Success(new CompanionVerificationResult(
                CompanionVerificationState.Unverifiable,
                CompanionVerificationSource.PackageMetadataOnly,
                $"'{label}' is installed, but its signing certificate could not be verified cryptographically.",
                details,
                InstalledVersionCode: pkgDetails.VersionCode,
                InstalledVersionName: pkgDetails.VersionName,
                ObservedSignerSha256: null,
                ApkSigningVersion: pkgDetails.ApkSigningVersion));
        }

        var remotePathRaw = pkgDetails.BaseApkPath ?? pkgDetails.ApkPaths.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(remotePathRaw) || !RemotePath.TryCreate(remotePathRaw, out var remoteApk))
        {
            details.Add("Device did not report a readable base.apk path.");
            return Result<CompanionVerificationResult>.Success(new CompanionVerificationResult(
                CompanionVerificationState.Unverifiable,
                CompanionVerificationSource.PackageMetadataOnly,
                $"'{label}' signing certificate is unverifiable (base.apk path unavailable).",
                details,
                InstalledVersionCode: pkgDetails.VersionCode,
                InstalledVersionName: pkgDetails.VersionName,
                ApkSigningVersion: pkgDetails.ApkSigningVersion));
        }

        var tempApk = Path.Combine(Path.GetTempPath(), $"droidforge-companion-{Guid.NewGuid():N}.apk");
        try
        {
            await using (var fs = new FileStream(tempApk, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                var recv = await syncClient.ReceiveFileAsync(
                    validatedSerial.Value,
                    remoteApk.Value,
                    fs,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                if (!recv.IsSuccess || recv.Value <= 0)
                {
                    details.Add($"Could not pull base.apk for local inspection: {(recv.IsSuccess ? "empty file" : recv.Error.Message)}");
                    return Result<CompanionVerificationResult>.Success(new CompanionVerificationResult(
                        CompanionVerificationState.Unverifiable,
                        CompanionVerificationSource.PackageMetadataOnly,
                        $"'{label}' signing certificate is unverifiable (base.apk pull denied or failed).",
                        details,
                        InstalledVersionCode: pkgDetails.VersionCode,
                        InstalledVersionName: pkgDetails.VersionName,
                        ApkSigningVersion: pkgDetails.ApkSigningVersion));
                }

                await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            var inspectRes = await localApkInspector.InspectAsync([tempApk], null, cancellationToken).ConfigureAwait(false);
            if (!inspectRes.IsSuccess || string.IsNullOrWhiteSpace(inspectRes.Value.Signing?.Sha256Fingerprint))
            {
                details.Add(inspectRes.IsSuccess
                    ? "Pulled base.apk did not contain an extractable v1/v2/v3 X.509 certificate."
                    : $"Local APK inspection failed: {inspectRes.Error.Message}");
                return Result<CompanionVerificationResult>.Success(new CompanionVerificationResult(
                    CompanionVerificationState.Unverifiable,
                    CompanionVerificationSource.PackageMetadataOnly,
                    $"'{label}' signing certificate could not be extracted from pulled base.apk.",
                    details,
                    InstalledVersionCode: pkgDetails.VersionCode,
                    InstalledVersionName: pkgDetails.VersionName,
                    ApkSigningVersion: pkgDetails.ApkSigningVersion));
            }

            var observedFingerprint = inspectRes.Value.Signing!.Sha256Fingerprint!.Trim().ToUpperInvariant();
            var matchedPulled = string.Equals(observedFingerprint, expectedDigest, StringComparison.OrdinalIgnoreCase);
            details.Add($"Expected SHA-256: {expectedDigest}");
            details.Add($"Observed SHA-256 (base.apk): {observedFingerprint}");

            return Result<CompanionVerificationResult>.Success(new CompanionVerificationResult(
                matchedPulled ? CompanionVerificationState.Verified : CompanionVerificationState.Mismatch,
                CompanionVerificationSource.PulledBaseApk,
                matchedPulled
                    ? $"'{label}' verified cryptographically via local base.apk inspection."
                    : $"Signer mismatch for '{label}': pulled base.apk certificate differs from expected profile fingerprint.",
                details,
                InstalledVersionCode: pkgDetails.VersionCode,
                InstalledVersionName: pkgDetails.VersionName,
                ObservedSignerSha256: observedFingerprint,
                ApkSigningVersion: pkgDetails.ApkSigningVersion));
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
                    // Best-effort cleanup of temp inspection artifact.
                }
            }
        }
    }

    private static bool LooksInstalled(AndroidPackageDetails details) =>
        details.VersionCode is not null
        || !string.IsNullOrWhiteSpace(details.VersionName)
        || !string.IsNullOrWhiteSpace(details.BaseApkPath)
        || details.ApkPaths.Count > 0;
}
