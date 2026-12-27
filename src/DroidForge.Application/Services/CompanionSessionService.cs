using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using Microsoft.Extensions.Logging;

namespace DroidForge.Application.Services;

/// <summary>
/// Application boundary that cryptographically verifies the first-party Android Companion package
/// via <see cref="ICompanionVerificationService"/> (<c>DF-REQ-08</c>) before opening an authenticated
/// <c>DFCP/1</c> loopback session.
/// </summary>
public interface ICompanionSessionService
{
    Task<Result<ICompanionSession>> OpenVerifiedSessionAsync(
        string serial,
        CompanionHelperProfile? profileOverride = null,
        CancellationToken cancellationToken = default);
}

public sealed class CompanionSessionService(
    ICompanionVerificationService verificationService,
    ICompanionRpcClient rpcClient,
    ISettingsService settingsService,
    ILogger<CompanionSessionService>? logger = null) : ICompanionSessionService
{
    public async Task<Result<ICompanionSession>> OpenVerifiedSessionAsync(
        string serial,
        CompanionHelperProfile? profileOverride = null,
        CancellationToken cancellationToken = default)
    {
        if (!DeviceSerial.TryCreate(serial, out var validatedSerial))
        {
            logger?.LogWarning("Companion session rejected invalid device serial.");
            return Result<ICompanionSession>.Failure(ErrorCode.ValidationFailed, "Invalid device serial.");
        }

        var maskedSerial = SerialMasker.Mask(validatedSerial.Value.Value);
        var profile = profileOverride ?? settingsService.Current.CompanionProfile;
        if (profile is null || string.IsNullOrWhiteSpace(profile.PackageName))
        {
            logger?.LogDebug("Companion DFCP session skipped for {Serial}: companion helper profile is not configured.", maskedSerial);
            return Result<ICompanionSession>.Failure(
                ErrorCode.ValidationFailed,
                "Companion helper profile is not configured.");
        }

        if (!AndroidPackageName.TryCreate(profile.PackageName.Trim(), out var packageName, out var pkgError))
        {
            logger?.LogWarning("Companion DFCP session rejected invalid package ID on {Serial}: {Reason}", maskedSerial, pkgError);
            return Result<ICompanionSession>.Failure(
                ErrorCode.ValidationFailed,
                pkgError ?? $"Invalid companion package ID '{profile.PackageName}'.");
        }

        var verifyRes = await verificationService.InspectCompanionAsync(validatedSerial.Value.Value, profile, cancellationToken)
            .ConfigureAwait(false);
        if (!verifyRes.IsSuccess)
        {
            logger?.LogWarning("Companion verification failed for {Serial}: {Reason}", maskedSerial, verifyRes.Error.Message);
            return Result<ICompanionSession>.Failure(verifyRes.Error);
        }

        if (verifyRes.Value.State != CompanionVerificationState.Verified)
        {
            logger?.LogWarning(
                "Refusing companion DFCP connection for {Serial}: verification state is {State} ({Summary}).",
                maskedSerial,
                verifyRes.Value.State,
                verifyRes.Value.Summary);
            return Result<ICompanionSession>.Failure(
                ErrorCode.VerificationFailed,
                $"Refusing companion connection: verification state is {verifyRes.Value.State}. {verifyRes.Value.Summary}");
        }

        var sessionToken = CompanionToken.Generate();
        var openRes = await rpcClient.OpenSessionAsync(
            validatedSerial.Value,
            packageName.Value,
            sessionToken,
            serviceClassName: null,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (!openRes.IsSuccess)
        {
            logger?.LogWarning(
                "Failed to open verified DFCP companion session for {Serial}: {Reason}",
                maskedSerial,
                openRes.Error.Message);
        }

        return openRes;
    }
}
