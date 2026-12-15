using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Infrastructure.Adb;

/// <summary>
/// Production <see cref="IAdbPackageClient"/> executing official Android Package Manager (<c>pm</c>),
/// <c>dumpsys package</c>, <c>am force-stop</c>, <c>adb install</c>, and <c>adb install-multiple</c>
/// directly through <see cref="IProcessRunner"/> (<c>ArgumentList</c>) with explicit <c>-s &lt;serial&gt;</c>
/// binding and validated <see cref="AndroidPackageName"/> identifiers.
/// </summary>
public sealed class AdbPackageClient(
    IToolRegistry toolRegistry,
    IProcessRunner processRunner,
    ISettingsService settingsService) : IAdbPackageClient
{
    public Task<Result<IReadOnlyList<AndroidPackageSummary>>> ListPackagesAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default) =>
        ListPackagesAsync(serial, sdkLevel: null, cancellationToken);

    public async Task<Result<IReadOnlyList<AndroidPackageSummary>>> ListPackagesAsync(
        DeviceSerial serial,
        int? sdkLevel,
        CancellationToken cancellationToken = default)
    {
        // Query full package list with APK paths and installer, falling back to -f if -i is unsupported on older builds.
        var fullRes = await RunAdbAsync(serial, ["shell", "pm", "list", "packages", "-f", "-i"], "pm list packages -f -i", timeoutOverride: null, cancellationToken)
            .ConfigureAwait(false);
        if (!fullRes.IsSuccess || string.IsNullOrWhiteSpace(fullRes.Value.StandardOutput))
        {
            fullRes = await RunAdbAsync(serial, ["shell", "pm", "list", "packages", "-f"], "pm list packages -f", timeoutOverride: null, cancellationToken)
                .ConfigureAwait(false);
            if (!fullRes.IsSuccess)
            {
                return Result<IReadOnlyList<AndroidPackageSummary>>.Failure(fullRes.Error);
            }
        }

        var sysRes = await RunAdbAsync(serial, ["shell", "pm", "list", "packages", "-s"], "pm list packages -s", timeoutOverride: null, cancellationToken)
            .ConfigureAwait(false);
        var disRes = await RunAdbAsync(serial, ["shell", "pm", "list", "packages", "-d"], "pm list packages -d", timeoutOverride: null, cancellationToken)
            .ConfigureAwait(false);
        var launchableRes = await RunAdbAsync(
            serial,
            ["shell", "cmd", "package", "query-activities", "--brief", "-a", "android.intent.action.MAIN", "-c", "android.intent.category.LAUNCHER"],
            "cmd package query-activities",
            timeoutOverride: TimeSpan.FromSeconds(15),
            cancellationToken).ConfigureAwait(false);
        var queryArchived = sdkLevel is null || sdkLevel >= 35;
        Result<ProcessResult>? archivedRes = null;
        if (queryArchived)
        {
            archivedRes = await RunAdbAsync(
                serial,
                ["shell", "pm", "list", "packages", "--archived"],
                "pm list packages --archived",
                timeoutOverride: TimeSpan.FromSeconds(10),
                cancellationToken).ConfigureAwait(false);
        }

        var sysSet = sysRes.IsSuccess ? AdbPackageParsers.ParseSimplePackageSet(sysRes.Value.StandardOutput) : [];
        var disSet = disRes.IsSuccess ? AdbPackageParsers.ParseSimplePackageSet(disRes.Value.StandardOutput) : [];
        var launchableSet = launchableRes.IsSuccess ? AdbPackageParsers.ParseLaunchablePackages(launchableRes.Value.StandardOutput) : [];
        var archivedSet = archivedRes is { IsSuccess: true } archived
            && !LooksLikePmOptionError(archived.Value.StandardOutput, archived.Value.StandardError)
            ? AdbPackageParsers.ParseSimplePackageSet(archived.Value.StandardOutput)
            : [];

        var parsed = AdbPackageParsers.ParsePackageList(fullRes.Value.StandardOutput, sysSet, disSet, launchableSet, archivedSet);
        return Result<IReadOnlyList<AndroidPackageSummary>>.Success(parsed);
    }

    public async Task<Result<AndroidPackageDetails>> GetPackageDetailsAsync(
        DeviceSerial serial,
        AndroidPackageName packageName,
        CancellationToken cancellationToken = default)
    {
        var pathRes = await RunAdbAsync(serial, ["shell", "pm", "path", packageName.Value], "pm path", timeoutOverride: null, cancellationToken)
            .ConfigureAwait(false);
        var apkPaths = pathRes.IsSuccess ? AdbPackageParsers.ParsePackagePaths(pathRes.Value.StandardOutput) : [];

        var dumpRes = await RunAdbAsync(serial, ["shell", "dumpsys", "package", packageName.Value], "dumpsys package", timeoutOverride: TimeSpan.FromSeconds(25), cancellationToken)
            .ConfigureAwait(false);
        if (!dumpRes.IsSuccess && apkPaths.Count == 0)
        {
            return Result<AndroidPackageDetails>.Failure(dumpRes.Error);
        }

        var details = AdbPackageParsers.ParsePackageDetails(
            packageName,
            dumpRes.IsSuccess ? dumpRes.Value.StandardOutput : null,
            apkPaths);
        return Result<AndroidPackageDetails>.Success(details);
    }

    public async Task<Result<string>> InstallApkAsync(
        DeviceSerial serial,
        string localApkPath,
        ApkInstallOptions options,
        CancellationToken cancellationToken = default)
    {
        var args = new List<string> { "install" };
        AppendInstallFlags(args, options);
        args.Add(localApkPath);

        var exec = await RunAdbAsync(serial, args, "adb install", timeoutOverride: TimeSpan.FromMinutes(4), cancellationToken)
            .ConfigureAwait(false);
        return EvaluateInstallOutput(exec);
    }

    public async Task<Result<string>> InstallSplitApksAsync(
        DeviceSerial serial,
        IReadOnlyList<string> localApkPaths,
        ApkInstallOptions options,
        CancellationToken cancellationToken = default)
    {
        var args = new List<string> { "install-multiple" };
        AppendInstallFlags(args, options);
        args.AddRange(localApkPaths);

        var exec = await RunAdbAsync(serial, args, "adb install-multiple", timeoutOverride: TimeSpan.FromMinutes(5), cancellationToken)
            .ConfigureAwait(false);
        return EvaluateInstallOutput(exec);
    }

    public async Task<Result> UninstallPackageAsync(
        DeviceSerial serial,
        AndroidPackageName packageName,
        bool keepData = false,
        bool forCurrentUserOnly = false,
        CancellationToken cancellationToken = default)
    {
        var args = new List<string> { "shell", "pm", "uninstall" };
        if (keepData)
        {
            args.Add("-k");
        }

        if (forCurrentUserOnly)
        {
            args.Add("--user");
            args.Add("0");
        }

        args.Add(packageName.Value);

        var exec = await RunAdbAsync(serial, args, "pm uninstall", timeoutOverride: TimeSpan.FromSeconds(45), cancellationToken)
            .ConfigureAwait(false);
        if (!exec.IsSuccess)
        {
            return Result.Failure(exec.Error);
        }

        var combined = $"{exec.Value.StandardOutput}\n{exec.Value.StandardError}";
        if (combined.Contains("Success", StringComparison.OrdinalIgnoreCase))
        {
            return Result.Success();
        }

        return Result.Failure(
            ErrorCode.CommandFailed,
            $"Uninstall did not report Success: {combined.Trim()}");
    }

    public async Task<Result> RestoreSystemPackageAsync(
        DeviceSerial serial,
        AndroidPackageName packageName,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<string> args = ["shell", "cmd", "package", "install-existing", packageName.Value];
        var exec = await RunAdbAsync(serial, args, "cmd package install-existing", timeoutOverride: TimeSpan.FromSeconds(45), cancellationToken)
            .ConfigureAwait(false);
        if (!exec.IsSuccess)
        {
            return Result.Failure(exec.Error);
        }

        var combined = $"{exec.Value.StandardOutput}\n{exec.Value.StandardError}".Trim();
        if ((combined.Contains("installed for user", StringComparison.OrdinalIgnoreCase)
                || combined.Contains("Success", StringComparison.OrdinalIgnoreCase))
            && !combined.Contains("Exception", StringComparison.OrdinalIgnoreCase)
            && !combined.Contains("failed", StringComparison.OrdinalIgnoreCase))
        {
            return Result.Success();
        }

        if (combined.Contains("Exception", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("SecurityException", StringComparison.OrdinalIgnoreCase))
        {
            return Result.Failure(ErrorCode.PermissionDenied, $"Android denied restoring system package: {combined}");
        }

        return Result.Failure(
            ErrorCode.CommandFailed,
            string.IsNullOrWhiteSpace(combined)
                ? $"System package restore failed for '{packageName.Value}'."
                : $"System package restore failed: {combined}");
    }

    public async Task<Result> SetPackageEnabledAsync(
        DeviceSerial serial,
        AndroidPackageName packageName,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<string> args = enabled
            ? ["shell", "pm", "enable", packageName.Value]
            : ["shell", "pm", "disable-user", "--user", "0", packageName.Value];

        var exec = await RunAdbAsync(serial, args, enabled ? "pm enable" : "pm disable-user", timeoutOverride: TimeSpan.FromSeconds(30), cancellationToken)
            .ConfigureAwait(false);
        if (!exec.IsSuccess)
        {
            return Result.Failure(exec.Error);
        }

        var combined = $"{exec.Value.StandardOutput}\n{exec.Value.StandardError}";
        if (combined.Contains("Exception", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("SecurityException", StringComparison.OrdinalIgnoreCase))
        {
            return Result.Failure(ErrorCode.PermissionDenied, $"Android denied changing package state: {combined.Trim()}");
        }

        return Result.Success();
    }

    public async Task<Result> ForceStopPackageAsync(
        DeviceSerial serial,
        AndroidPackageName packageName,
        CancellationToken cancellationToken = default)
    {
        var exec = await RunAdbAsync(serial, ["shell", "am", "force-stop", packageName.Value], "am force-stop", timeoutOverride: TimeSpan.FromSeconds(20), cancellationToken)
            .ConfigureAwait(false);
        return exec.ToResult();
    }

    public async Task<Result> LaunchPackageAsync(
        DeviceSerial serial,
        AndroidPackageName packageName,
        CancellationToken cancellationToken = default)
    {
        var candidateComponents = new List<string>();
        void AddCandidates(IEnumerable<string> components)
        {
            foreach (var c in components)
            {
                if (!candidateComponents.Contains(c, StringComparer.Ordinal))
                {
                    candidateComponents.Add(c);
                }
            }
        }

        // 1. Resolve the explicit MAIN/LAUNCHER activity first (matches home-screen launch behavior, including Deep Sleeping apps).
        var resolveLauncherExec = await RunAdbAsync(
            serial,
            ["shell", "cmd", "package", "resolve-activity", "--brief", "-a", "android.intent.action.MAIN", "-c", "android.intent.category.LAUNCHER", packageName.Value],
            "cmd package resolve-activity (launcher)",
            timeoutOverride: TimeSpan.FromSeconds(15),
            cancellationToken).ConfigureAwait(false);
        if (resolveLauncherExec.IsSuccess)
        {
            AddCandidates(AdbPackageParsers.ParseResolvedComponents(resolveLauncherExec.Value.StandardOutput, packageName.Value));
        }

        // 2. If needed, query all MAIN/LAUNCHER activities for this package (handles activity-alias and multi-launcher packages).
        if (candidateComponents.Count == 0)
        {
            var queryExec = await RunAdbAsync(
                serial,
                ["shell", "cmd", "package", "query-activities", "--brief", "-a", "android.intent.action.MAIN", "-c", "android.intent.category.LAUNCHER", packageName.Value],
                "cmd package query-activities",
                timeoutOverride: TimeSpan.FromSeconds(15),
                cancellationToken).ConfigureAwait(false);
            if (queryExec.IsSuccess)
            {
                AddCandidates(AdbPackageParsers.ParseResolvedComponents(queryExec.Value.StandardOutput, packageName.Value));
            }
        }

        // 3. Fallback: plain resolve-activity --brief <pkg> (older Android builds).
        if (candidateComponents.Count == 0)
        {
            var resolvePlainExec = await RunAdbAsync(
                serial,
                ["shell", "cmd", "package", "resolve-activity", "--brief", packageName.Value],
                "cmd package resolve-activity",
                timeoutOverride: TimeSpan.FromSeconds(15),
                cancellationToken).ConfigureAwait(false);
            if (resolvePlainExec.IsSuccess)
            {
                AddCandidates(AdbPackageParsers.ParseResolvedComponents(resolvePlainExec.Value.StandardOutput, packageName.Value));
            }
        }

        // 4. Fallback: parse MAIN + LAUNCHER directly from dumpsys package (handles OEM builds where resolve-activity omits sleeping/alias entries).
        if (candidateComponents.Count == 0)
        {
            var dumpExec = await RunAdbAsync(
                serial,
                ["shell", "dumpsys", "package", packageName.Value],
                "dumpsys package (launch)",
                timeoutOverride: TimeSpan.FromSeconds(20),
                cancellationToken).ConfigureAwait(false);
            if (dumpExec.IsSuccess)
            {
                AddCandidates(AdbPackageParsers.ParseMainLauncherComponentsFromDumpsys(dumpExec.Value.StandardOutput, packageName.Value));
            }
        }

        // Attempt am start with home-screen launcher intent flags first, then plain component start.
        foreach (var component in candidateComponents)
        {
            var launcherStartExec = await RunAdbAsync(
                serial,
                ["shell", "am", "start", "-a", "android.intent.action.MAIN", "-c", "android.intent.category.LAUNCHER", "-f", "0x10200000", "-n", component],
                "am start (launcher)",
                timeoutOverride: TimeSpan.FromSeconds(20),
                cancellationToken).ConfigureAwait(false);
            if (IsAmStartSuccessful(launcherStartExec))
            {
                return Result.Success();
            }

            var plainStartExec = await RunAdbAsync(
                serial,
                ["shell", "am", "start", "-n", component],
                "am start",
                timeoutOverride: TimeSpan.FromSeconds(20),
                cancellationToken).ConfigureAwait(false);
            if (IsAmStartSuccessful(plainStartExec))
            {
                return Result.Success();
            }
        }

        // 5. Final fallback: monkey launcher intent (standard LAUNCHER, then LEANBACK_LAUNCHER for Android TV apps).
        foreach (var category in new[] { "android.intent.category.LAUNCHER", "android.intent.category.LEANBACK_LAUNCHER" })
        {
            var monkeyExec = await RunAdbAsync(
                serial,
                ["shell", "monkey", "-p", packageName.Value, "-c", category, "1"],
                "monkey launch",
                timeoutOverride: TimeSpan.FromSeconds(20),
                cancellationToken).ConfigureAwait(false);

            if (monkeyExec.IsSuccess)
            {
                var combined = $"{monkeyExec.Value.StandardOutput}\n{monkeyExec.Value.StandardError}";
                if (!combined.Contains("No activities found", StringComparison.OrdinalIgnoreCase)
                    && !combined.Contains("monkey aborted", StringComparison.OrdinalIgnoreCase))
                {
                    return Result.Success();
                }
            }
        }

        return Result.Failure(
            ErrorCode.ValidationFailed,
            $"'{packageName.Value}' could not be launched (it may have no home-screen launcher activity or be restricted by the system).");
    }

    public async Task<Result> ClearPackageDataAsync(
        DeviceSerial serial,
        AndroidPackageName packageName,
        CancellationToken cancellationToken = default)
    {
        var exec = await RunAdbAsync(
            serial,
            ["shell", "pm", "clear", packageName.Value],
            "pm clear",
            timeoutOverride: TimeSpan.FromSeconds(30),
            cancellationToken).ConfigureAwait(false);

        if (!exec.IsSuccess)
        {
            return Result.Failure(exec.Error);
        }

        var combined = $"{exec.Value.StandardOutput}\n{exec.Value.StandardError}";
        if (combined.Contains("Success", StringComparison.OrdinalIgnoreCase)
            && !combined.Contains("Failed", StringComparison.OrdinalIgnoreCase)
            && !combined.Contains("Exception", StringComparison.OrdinalIgnoreCase))
        {
            return Result.Success();
        }

        if (combined.Contains("SecurityException", StringComparison.OrdinalIgnoreCase))
        {
            return Result.Failure(ErrorCode.PermissionDenied, $"Android denied clearing app data: {combined.Trim()}");
        }

        return Result.Failure(ErrorCode.CommandFailed, $"Could not clear app data: {combined.Trim()}");
    }

    public Task<Result> GrantPermissionAsync(
        DeviceSerial serial,
        AndroidPackageName packageName,
        string permissionName,
        CancellationToken cancellationToken = default) =>
        ChangePermissionAsync(serial, packageName, permissionName, grant: true, cancellationToken);

    public Task<Result> RevokePermissionAsync(
        DeviceSerial serial,
        AndroidPackageName packageName,
        string permissionName,
        CancellationToken cancellationToken = default) =>
        ChangePermissionAsync(serial, packageName, permissionName, grant: false, cancellationToken);

    private async Task<Result> ChangePermissionAsync(
        DeviceSerial serial,
        AndroidPackageName packageName,
        string permissionName,
        bool grant,
        CancellationToken cancellationToken)
    {
        if (!AndroidPackageDetails.IsValidPermissionName(permissionName))
        {
            return Result.Failure(ErrorCode.ValidationFailed, $"'{permissionName}' is not a valid Android permission identifier.");
        }

        var verb = grant ? "grant" : "revoke";
        var exec = await RunAdbAsync(
            serial,
            ["shell", "pm", verb, packageName.Value, permissionName],
            $"pm {verb}",
            timeoutOverride: TimeSpan.FromSeconds(20),
            cancellationToken).ConfigureAwait(false);

        if (!exec.IsSuccess)
        {
            var errMsg = exec.Error.TechnicalDetails ?? exec.Error.Message;
            return Result.Failure(ClassifyPermissionChangeError(errMsg), FormatPermissionChangeError(permissionName, grant, errMsg));
        }

        var combined = $"{exec.Value.StandardOutput}\n{exec.Value.StandardError}".Trim();
        if (combined.Contains("Exception", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("not a changeable", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("Unknown permission", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("Operation not allowed", StringComparison.OrdinalIgnoreCase))
        {
            return Result.Failure(ClassifyPermissionChangeError(combined), FormatPermissionChangeError(permissionName, grant, combined));
        }

        return Result.Success();
    }

    private static ErrorCode ClassifyPermissionChangeError(string message) =>
        message.Contains("not a changeable", StringComparison.OrdinalIgnoreCase)
        || message.Contains("SecurityException", StringComparison.OrdinalIgnoreCase)
        || message.Contains("Operation not allowed", StringComparison.OrdinalIgnoreCase)
            ? ErrorCode.PermissionDenied
            : ErrorCode.CommandFailed;

    private static string FormatPermissionChangeError(string permissionName, bool grant, string raw) =>
        raw.Contains("not a changeable", StringComparison.OrdinalIgnoreCase)
            ? $"'{permissionName}' is an install-time or signature permission and cannot be toggled at runtime."
            : $"Failed to {(grant ? "grant" : "revoke")} '{permissionName}': {raw}";

    private static bool LooksLikePmOptionError(string stdout, string stderr)
    {
        var combined = $"{stdout}\n{stderr}";
        return combined.Contains("Error:", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("Unknown option", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("Exception", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAmStartSuccessful(Result<ProcessResult> exec)
    {
        if (!exec.IsSuccess)
        {
            return false;
        }

        var combined = $"{exec.Value.StandardOutput}\n{exec.Value.StandardError}";
        return !combined.Contains("Error:", StringComparison.OrdinalIgnoreCase)
            && !combined.Contains("Exception", StringComparison.OrdinalIgnoreCase)
            && !combined.Contains("does not exist", StringComparison.OrdinalIgnoreCase)
            && !combined.Contains("Unable to resolve", StringComparison.OrdinalIgnoreCase)
            && !combined.Contains("Permission Denial", StringComparison.OrdinalIgnoreCase);
    }

    private static void AppendInstallFlags(List<string> args, ApkInstallOptions options)
    {
        if (options.ReplaceExisting)
        {
            args.Add("-r");
        }

        if (options.AllowDowngrade)
        {
            args.Add("-d");
        }

        if (options.GrantRuntimePermissions)
        {
            args.Add("-g");
        }

        if (options.AllowTestPackages)
        {
            args.Add("-t");
        }

        if (options.BypassLowTargetSdkBlock)
        {
            args.Add("--bypass-low-target-sdk-block");
        }
    }

    private static Result<string> EvaluateInstallOutput(Result<ProcessResult> exec)
    {
        if (!exec.IsSuccess)
        {
            var raw = exec.Error.TechnicalDetails ?? exec.Error.Message;
            return Result<string>.Failure(ErrorCode.CommandFailed, ApkInstallErrorTranslator.Translate(raw), raw);
        }

        var combined = $"{exec.Value.StandardOutput}\n{exec.Value.StandardError}".Trim();
        if (combined.Contains("Success", StringComparison.OrdinalIgnoreCase)
            && !combined.Contains("INSTALL_FAILED", StringComparison.OrdinalIgnoreCase)
            && !combined.Contains("INSTALL_PARSE_FAILED", StringComparison.OrdinalIgnoreCase))
        {
            return Result<string>.Success(combined);
        }

        return Result<string>.Failure(ErrorCode.CommandFailed, ApkInstallErrorTranslator.Translate(combined), combined);
    }

    private async Task<Result<ProcessResult>> RunAdbAsync(
        DeviceSerial serial,
        IReadOnlyList<string> deviceArgs,
        string description,
        TimeSpan? timeoutOverride,
        CancellationToken cancellationToken)
    {
        var adbInfo = toolRegistry.Get(ToolKind.Adb);
        if (!adbInfo.IsAvailable || string.IsNullOrWhiteSpace(adbInfo.Path))
        {
            return Result<ProcessResult>.Failure(
                ErrorCode.ToolNotFound,
                "ADB is not configured or could not be found. Check Settings to configure Platform-Tools.");
        }

        var args = new List<string>(deviceArgs.Count + 2) { "-s", serial.Value };
        args.AddRange(deviceArgs);

        var timeoutSeconds = Math.Clamp(settingsService.Current.CommandTimeoutSeconds, 5, 300);
        var request = new ProcessRequest
        {
            FileName = adbInfo.Path,
            Arguments = args,
            Timeout = timeoutOverride ?? TimeSpan.FromSeconds(timeoutSeconds),
            MaxOutputChars = 2 * 1024 * 1024,
            KillEntireProcessTree = false,
            Environment = AdbEnvironmentHelper.BuildOptionalEnvironment(),
            LogDescription = description,
        };

        var result = await processRunner.RunAsync(request, cancellationToken).ConfigureAwait(false);
        if (result.Cancelled)
        {
            return Result<ProcessResult>.Failure(ErrorCode.Cancelled, $"{description} was cancelled.");
        }

        if (result.TimedOut)
        {
            return Result<ProcessResult>.Failure(ErrorCode.Timeout, $"{description} timed out.");
        }

        if (result.StartFailed)
        {
            return Result<ProcessResult>.Failure(
                result.AccessDenied ? ErrorCode.PermissionDenied : ErrorCode.ToolStartFailed,
                "Failed to start ADB executable.",
                result.StartError);
        }

        if (result.ExitCode != 0)
        {
            var detail = string.IsNullOrWhiteSpace(result.StandardError)
                ? result.StandardOutput.Trim()
                : result.StandardError.Trim();
            return Result<ProcessResult>.Failure(
                ErrorCode.CommandFailed,
                string.IsNullOrWhiteSpace(detail) ? $"{description} failed (exit {result.ExitCode})." : detail,
                detail);
        }

        return Result<ProcessResult>.Success(result);
    }

    public async Task<Result<IReadOnlyList<PackageAppOpEntry>>> GetPackageAppOpsAsync(
        DeviceSerial serial,
        AndroidPackageName packageName,
        CancellationToken cancellationToken = default)
    {
        var exec = await RunAdbAsync(
            serial,
            ["shell", "cmd", "appops", "get", packageName.Value],
            "cmd appops get",
            timeoutOverride: TimeSpan.FromSeconds(20),
            cancellationToken).ConfigureAwait(false);

        if (!exec.IsSuccess)
        {
            return Result<IReadOnlyList<PackageAppOpEntry>>.Failure(exec.Error);
        }

        var entries = AdbPackageParsers.ParseAppOpsOutput(exec.Value.StandardOutput);
        return Result<IReadOnlyList<PackageAppOpEntry>>.Success(entries);
    }
}
