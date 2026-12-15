using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;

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
    ISettingsService settingsService) : ICompanionSessionService
{
    public async Task<Result<ICompanionSession>> OpenVerifiedSessionAsync(
        string serial,
        CompanionHelperProfile? profileOverride = null,
        CancellationToken cancellationToken = default)
    {
        if (!DeviceSerial.TryCreate(serial, out var validatedSerial))
        {
            return Result<ICompanionSession>.Failure(ErrorCode.ValidationFailed, "Invalid device serial.");
        }

        var profile = profileOverride ?? settingsService.Current.CompanionProfile;
        if (profile is null || string.IsNullOrWhiteSpace(profile.PackageName))
        {
            return Result<ICompanionSession>.Failure(
                ErrorCode.ValidationFailed,
                "Companion helper profile is not configured.");
        }

        if (!AndroidPackageName.TryCreate(profile.PackageName.Trim(), out var packageName, out var pkgError))
        {
            return Result<ICompanionSession>.Failure(
                ErrorCode.ValidationFailed,
                pkgError ?? $"Invalid companion package ID '{profile.PackageName}'.");
        }

        var verifyRes = await verificationService.InspectCompanionAsync(validatedSerial.Value.Value, profile, cancellationToken)
            .ConfigureAwait(false);
        if (!verifyRes.IsSuccess)
        {
            return Result<ICompanionSession>.Failure(verifyRes.Error);
        }

        if (verifyRes.Value.State != CompanionVerificationState.Verified)
        {
            return Result<ICompanionSession>.Failure(
                ErrorCode.VerificationFailed,
                $"Refusing companion connection: verification state is {verifyRes.Value.State}. {verifyRes.Value.Summary}");
        }

        var sessionToken = CompanionToken.Generate();
        return await rpcClient.OpenSessionAsync(
            validatedSerial.Value,
            packageName.Value,
            sessionToken,
            serviceClassName: null,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }
}
