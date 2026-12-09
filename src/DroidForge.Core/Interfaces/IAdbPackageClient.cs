using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Core.Interfaces;

/// <summary>
/// Port interface for Android package inspection and lifecycle operations executed via official
/// <c>adb</c> / <c>pm</c> / <c>dumpsys package</c> commands using validated <see cref="DeviceSerial"/>
/// and <see cref="AndroidPackageName"/> values.
/// </summary>
public interface IAdbPackageClient
{
    Task<Result<IReadOnlyList<AndroidPackageSummary>>> ListPackagesAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default);

    Task<Result<IReadOnlyList<AndroidPackageSummary>>> ListPackagesAsync(
        DeviceSerial serial,
        int? sdkLevel,
        CancellationToken cancellationToken = default) =>
        ListPackagesAsync(serial, cancellationToken);

    Task<Result<AndroidPackageDetails>> GetPackageDetailsAsync(
        DeviceSerial serial,
        AndroidPackageName packageName,
        CancellationToken cancellationToken = default);

    Task<Result<string>> InstallApkAsync(
        DeviceSerial serial,
        string localApkPath,
        ApkInstallOptions options,
        CancellationToken cancellationToken = default);

    Task<Result<string>> InstallSplitApksAsync(
        DeviceSerial serial,
        IReadOnlyList<string> localApkPaths,
        ApkInstallOptions options,
        CancellationToken cancellationToken = default);

    Task<Result> UninstallPackageAsync(
        DeviceSerial serial,
        AndroidPackageName packageName,
        bool keepData = false,
        bool forCurrentUserOnly = false,
        CancellationToken cancellationToken = default);

    Task<Result> SetPackageEnabledAsync(
        DeviceSerial serial,
        AndroidPackageName packageName,
        bool enabled,
        CancellationToken cancellationToken = default);

    Task<Result> ForceStopPackageAsync(
        DeviceSerial serial,
        AndroidPackageName packageName,
        CancellationToken cancellationToken = default);

    Task<Result> LaunchPackageAsync(
        DeviceSerial serial,
        AndroidPackageName packageName,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result.Failure(Enums.ErrorCode.CommandFailed, "LaunchPackageAsync is not implemented by this package client."));

    Task<Result> ClearPackageDataAsync(
        DeviceSerial serial,
        AndroidPackageName packageName,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result.Failure(Enums.ErrorCode.CommandFailed, "ClearPackageDataAsync is not implemented by this package client."));

    Task<Result> GrantPermissionAsync(
        DeviceSerial serial,
        AndroidPackageName packageName,
        string permissionName,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result.Failure(Enums.ErrorCode.CommandFailed, "GrantPermissionAsync is not implemented by this package client."));

    Task<Result> RevokePermissionAsync(
        DeviceSerial serial,
        AndroidPackageName packageName,
        string permissionName,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result.Failure(Enums.ErrorCode.CommandFailed, "RevokePermissionAsync is not implemented by this package client."));

    Task<Result> RestoreSystemPackageAsync(
        DeviceSerial serial,
        AndroidPackageName packageName,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result.Failure(Enums.ErrorCode.CommandFailed, "RestoreSystemPackageAsync is not implemented by this package client."));

    Task<Result<IReadOnlyList<PackageAppOpEntry>>> GetPackageAppOpsAsync(
        DeviceSerial serial,
        AndroidPackageName packageName,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<IReadOnlyList<PackageAppOpEntry>>.Failure(
            Enums.ErrorCode.CommandFailed,
            "GetPackageAppOpsAsync is not implemented by this package client."));
}
