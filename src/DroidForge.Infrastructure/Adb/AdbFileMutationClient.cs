using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using DroidForge.Infrastructure.Security;

namespace DroidForge.Infrastructure.Adb;

/// <summary>
/// Production <see cref="IAdbFileMutationClient"/> executing strictly allowlisted remote filesystem mutations
/// (<c>mkdir -p</c>, <c>mv -n</c>, <c>rm -f</c>, <c>rm -rf</c>) and read-only <c>/proc/mounts</c> inspection
/// through <see cref="IProcessRunner"/> (<c>ArgumentList</c>) with independent <see cref="RemotePath"/> and
/// <see cref="PosixShellEscaper"/> validation.
/// </summary>
public sealed class AdbFileMutationClient(
    IToolRegistry toolRegistry,
    IProcessRunner processRunner,
    ISettingsService settingsService) : IAdbFileMutationClient
{
    public async Task<Result<IReadOnlyList<StorageMountInfo>>> GetMountsAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default)
    {
        var procMounts = await ExecuteDeviceShellAsync(
            serial,
            ["shell", "cat", "/proc/mounts"],
            "adb shell cat /proc/mounts",
            cancellationToken).ConfigureAwait(false);

        if (procMounts.IsSuccess)
        {
            var parsed = StorageMountParsers.ParseProcMounts(procMounts.Value.StandardOutput);
            if (parsed.Count > 0)
            {
                return Result<IReadOnlyList<StorageMountInfo>>.Success(parsed);
            }
        }

        var mountCmd = await ExecuteDeviceShellAsync(
            serial,
            ["shell", "mount"],
            "adb shell mount",
            cancellationToken).ConfigureAwait(false);

        if (!mountCmd.IsSuccess)
        {
            return Result<IReadOnlyList<StorageMountInfo>>.Failure(
                procMounts.IsSuccess ? mountCmd.Error : procMounts.Error);
        }

        var fallbackParsed = StorageMountParsers.ParseMountCommandOutput(mountCmd.Value.StandardOutput);
        return Result<IReadOnlyList<StorageMountInfo>>.Success(fallbackParsed);
    }

    public async Task<Result> CreateDirectoryAsync(
        DeviceSerial serial,
        RemotePath path,
        CancellationToken cancellationToken = default)
    {
        if (path.IsProtectedSystemRoot)
        {
            return Result.Failure(
                ErrorCode.ValidationFailed,
                $"Creating protected root directory '{path.Value}' is prohibited.");
        }

        var quoted = PosixShellEscaper.Quote(path);
        var exec = await ExecuteDeviceShellAsync(
            serial,
            ["shell", $"mkdir -p {quoted}"],
            "adb shell mkdir -p",
            cancellationToken).ConfigureAwait(false);

        return exec.ToResult();
    }

    public async Task<Result> RenameAsync(
        DeviceSerial serial,
        RemotePath sourcePath,
        RemotePath destinationPath,
        CancellationToken cancellationToken = default)
    {
        if (sourcePath.IsProtectedSystemRoot || destinationPath.IsProtectedSystemRoot)
        {
            return Result.Failure(
                ErrorCode.ValidationFailed,
                "Renaming to or from a protected Android system/storage root is prohibited.");
        }

        if (string.Equals(sourcePath.Value, destinationPath.Value, StringComparison.Ordinal))
        {
            return Result.Failure(ErrorCode.ValidationFailed, "Source and destination paths are identical.");
        }

        var quotedSrc = PosixShellEscaper.Quote(sourcePath);
        var quotedDst = PosixShellEscaper.Quote(destinationPath);
        var exec = await ExecuteDeviceShellAsync(
            serial,
            ["shell", $"mv -n {quotedSrc} {quotedDst}"],
            "adb shell mv -n",
            cancellationToken).ConfigureAwait(false);

        return exec.ToResult();
    }

    public async Task<Result> CreateFileAsync(
        DeviceSerial serial,
        RemotePath path,
        CancellationToken cancellationToken = default)
    {
        if (path.IsProtectedSystemRoot)
        {
            return Result.Failure(
                ErrorCode.ValidationFailed,
                $"Creating a file at protected root '{path.Value}' is prohibited.");
        }

        var quoted = PosixShellEscaper.Quote(path);
        var exec = await ExecuteDeviceShellAsync(
            serial,
            ["shell", $"touch {quoted}"],
            "adb shell touch",
            cancellationToken).ConfigureAwait(false);

        return exec.ToResult();
    }

    public async Task<Result> CopyAsync(
        DeviceSerial serial,
        RemotePath sourcePath,
        RemotePath destinationPath,
        CancellationToken cancellationToken = default)
    {
        if (sourcePath.IsProtectedSystemRoot || destinationPath.IsProtectedSystemRoot)
        {
            return Result.Failure(
                ErrorCode.ValidationFailed,
                "Copying to or from a protected Android system/storage root is prohibited.");
        }

        if (string.Equals(sourcePath.Value, destinationPath.Value, StringComparison.Ordinal))
        {
            return Result.Failure(ErrorCode.ValidationFailed, "Source and destination paths are identical.");
        }

        var srcPrefix = sourcePath.Value.EndsWith('/') ? sourcePath.Value : sourcePath.Value + "/";
        if (destinationPath.Value.StartsWith(srcPrefix, StringComparison.Ordinal))
        {
            return Result.Failure(ErrorCode.ValidationFailed, "Cannot copy a folder into itself or one of its subdirectories.");
        }

        var quotedSrc = PosixShellEscaper.Quote(sourcePath);
        var quotedDst = PosixShellEscaper.Quote(destinationPath);
        var exec = await ExecuteDeviceShellAsync(
            serial,
            ["shell", $"cp -R {quotedSrc} {quotedDst}"],
            "adb shell cp -R",
            cancellationToken).ConfigureAwait(false);

        return exec.ToResult();
    }

    public async Task<Result> DeleteFileAsync(
        DeviceSerial serial,
        RemotePath path,
        CancellationToken cancellationToken = default)
    {
        if (path.IsProtectedSystemRoot)
        {
            return Result.Failure(
                ErrorCode.ValidationFailed,
                $"Deleting protected Android system/storage root '{path.Value}' is prohibited.");
        }

        var quoted = PosixShellEscaper.Quote(path);
        var exec = await ExecuteDeviceShellAsync(
            serial,
            ["shell", $"rm -f {quoted}"],
            "adb shell rm -f",
            cancellationToken).ConfigureAwait(false);

        return exec.ToResult();
    }

    public async Task<Result> DeleteDirectoryAsync(
        DeviceSerial serial,
        RemotePath path,
        CancellationToken cancellationToken = default)
    {
        if (path.IsProtectedSystemRoot)
        {
            return Result.Failure(
                ErrorCode.ValidationFailed,
                $"Deleting protected Android system/storage root '{path.Value}' is prohibited.");
        }

        var quoted = PosixShellEscaper.Quote(path);
        var exec = await ExecuteDeviceShellAsync(
            serial,
            ["shell", $"rm -rf {quoted}"],
            "adb shell rm -rf",
            cancellationToken).ConfigureAwait(false);

        return exec.ToResult();
    }

    private async Task<Result<ProcessResult>> ExecuteDeviceShellAsync(
        DeviceSerial serial,
        IReadOnlyList<string> deviceArgs,
        string description,
        CancellationToken cancellationToken)
    {
        var adbInfo = toolRegistry.Get(ToolKind.Adb);
        if (!adbInfo.IsAvailable || string.IsNullOrWhiteSpace(adbInfo.Path))
        {
            return Result<ProcessResult>.Failure(
                adbInfo.Status is ToolStatus.Invalid or ToolStatus.ConfiguredPathInvalid
                    ? ErrorCode.ToolInvalid
                    : ErrorCode.ToolNotFound,
                adbInfo.Message ?? "ADB executable is not available.",
                adbInfo.TechnicalDetails);
        }

        var fullArgs = new string[deviceArgs.Count + 2];
        fullArgs[0] = "-s";
        fullArgs[1] = serial.Value;
        for (var i = 0; i < deviceArgs.Count; i++)
        {
            fullArgs[i + 2] = deviceArgs[i];
        }

        var timeoutSeconds = Math.Clamp(settingsService.Current.CommandTimeoutSeconds, 3, 300);
        var result = await processRunner.RunAsync(
            new ProcessRequest
            {
                FileName = adbInfo.Path,
                Arguments = fullArgs,
                Timeout = TimeSpan.FromSeconds(timeoutSeconds),
                MaxOutputChars = 512 * 1024,
                KillEntireProcessTree = false,
                Environment = AdbEnvironmentHelper.BuildOptionalEnvironment(),
                LogDescription = description,
            },
            cancellationToken).ConfigureAwait(false);

        if (result.Cancelled)
        {
            return Result<ProcessResult>.Failure(ErrorCode.Cancelled, "ADB file operation was cancelled.");
        }

        if (result.TimedOut)
        {
            return Result<ProcessResult>.Failure(
                ErrorCode.Timeout,
                $"ADB file operation timed out after {timeoutSeconds} seconds ({description}).");
        }

        if (result.StartFailed)
        {
            return Result<ProcessResult>.Failure(
                result.AccessDenied ? ErrorCode.PermissionDenied : ErrorCode.ToolStartFailed,
                "Failed to start ADB executable.",
                LogSanitizer.Sanitize(result.StartError));
        }

        if (result.ExitCode != 0)
        {
            return Result<ProcessResult>.Failure(ClassifyFailure(result, description));
        }

        return Result<ProcessResult>.Success(result);
    }

    private static ErrorInfo ClassifyFailure(ProcessResult result, string description)
    {
        var raw = string.IsNullOrWhiteSpace(result.StandardError)
            ? result.StandardOutput
            : result.StandardError;
        var details = LogSanitizer.Sanitize($"ExitCode={result.ExitCode}; {raw.Trim()}");

        if (raw.Contains("device unauthorized", StringComparison.OrdinalIgnoreCase))
        {
            return new ErrorInfo(ErrorCode.DeviceUnauthorized, "USB debugging is not authorized on this device.", details);
        }

        if (raw.Contains("device offline", StringComparison.OrdinalIgnoreCase))
        {
            return new ErrorInfo(ErrorCode.DeviceOffline, "The target device is currently offline.", details);
        }

        if (raw.Contains("no devices/emulators found", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("device", StringComparison.OrdinalIgnoreCase) && raw.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
            return new ErrorInfo(ErrorCode.DeviceNotFound, "The target device disconnected or could not be found.", details);
        }

        if (raw.Contains("Read-only file system", StringComparison.OrdinalIgnoreCase))
        {
            return new ErrorInfo(ErrorCode.PermissionDenied, "Target filesystem is mounted read-only.", details);
        }

        if (raw.Contains("Permission denied", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("Operation not permitted", StringComparison.OrdinalIgnoreCase))
        {
            return new ErrorInfo(ErrorCode.PermissionDenied, "Android denied permission for the requested file operation.", details);
        }

        return new ErrorInfo(ErrorCode.CommandFailed, $"Android file mutation failed ({description}).", details);
    }
}
