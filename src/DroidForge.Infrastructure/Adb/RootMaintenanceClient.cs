using System.Formats.Tar;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using DroidForge.Infrastructure.Security;

namespace DroidForge.Infrastructure.Adb;

/// <summary>
/// Strictly allowlisted <see cref="IRootMaintenanceClient"/> built on explicit typed commands over ADB.
/// Never accepts arbitrary user shell commands; validates module IDs, <see cref="RemotePath"/>,
/// <see cref="AndroidPackageName"/>, and <see cref="RootPartitionTarget"/> independently.
/// </summary>
public sealed partial class RootMaintenanceClient(
    IToolRegistry toolRegistry,
    IProcessRunner processRunner,
    ISettingsService settingsService,
    IAdbSyncClient syncClient,
    IAdbPackageClient packageClient,
    TimeProvider timeProvider) : IRootMaintenanceClient
{
    private const string ProbeSeparator = "__DF_SEP__";
    private const string ModulesBasePath = "/data/adb/modules";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private static readonly IReadOnlySet<string> StandardBinaryAllowlist = new HashSet<string>(StringComparer.Ordinal)
    {
        "su",
        "/system/bin/su",
        "/system/xbin/su",
        "/sbin/su",
        "/vendor/bin/su",
        "/debug_ramdisk/su",
        "/data/adb/ksu/bin/su",
        "/data/adb/ap/bin/su",
    };

    public async Task<Result<RootCapabilities>> ProbeNonIntrusiveAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default)
    {
        const string probeCmd =
            "which su 2>/dev/null || true; " +
            "ls -1 /system/bin/su /system/xbin/su /sbin/su /vendor/bin/su /debug_ramdisk/su /data/adb/ksu/bin/su /data/adb/ap/bin/su 2>/dev/null || true; " +
            "echo " + ProbeSeparator + "; " +
            "getenforce 2>/dev/null || true; " +
            "echo " + ProbeSeparator + "; " +
            "(test -d /data/adb/magisk && echo __DF_MAGISK) 2>/dev/null || true; " +
            "(test -x /data/adb/ksu/bin/ksud -o -d /data/adb/ksu && echo __DF_KSU) 2>/dev/null || true; " +
            "(test -d /data/adb/ap && echo __DF_APATCH) 2>/dev/null || true; " +
            "(command -v magisk >/dev/null 2>&1 && echo __DF_MAGISK_BIN) || true; " +
            "(command -v ksud >/dev/null 2>&1 && echo __DF_KSU_BIN) || true";

        var exec = await ExecuteAdbAsync(serial, ["shell", probeCmd], "non-intrusive root probe", TimeSpan.FromSeconds(10), cancellationToken)
            .ConfigureAwait(false);
        if (!exec.IsSuccess)
        {
            return Result<RootCapabilities>.Failure(exec.Error);
        }

        var parts = exec.Value.StandardOutput.Split(ProbeSeparator, StringSplitOptions.None);
        var suSection = parts.Length > 0 ? parts[0] : string.Empty;
        var selinuxSection = parts.Length > 1 ? parts[1].Trim() : string.Empty;
        var markerSection = parts.Length > 2 ? parts[2] : string.Empty;

        var suPath = suSection
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(l => l.Contains("/su", StringComparison.Ordinal) && !l.Contains("No such file", StringComparison.OrdinalIgnoreCase));

        var provider = DetectProviderFromMarkers(markerSection, suPath);
        var suPresent = !string.IsNullOrWhiteSpace(suPath) || provider != RootProvider.None;
        var selinux = NormalizeSelinux(selinuxSection);

        return Result<RootCapabilities>.Success(new RootCapabilities(
            DeviceSerial: serial.Value,
            IsSuBinaryPresent: suPresent,
            IsRootGranted: false,
            Provider: provider,
            SuBinaryPath: suPath,
            ManagerVersion: null,
            SelinuxMode: selinux,
            UidSummary: null,
            CheckedAt: timeProvider.GetUtcNow(),
            Notes: suPresent
                ? "Binary/framework markers detected non-intrusively without triggering a superuser prompt."
                : "No su binary detected on device."));
    }

    public async Task<Result<RootCapabilities>> VerifySuIdAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default)
    {
        var probe = await ProbeNonIntrusiveAsync(serial, cancellationToken).ConfigureAwait(false);
        var suBin = probe.IsSuccess && !string.IsNullOrWhiteSpace(probe.Value.SuBinaryPath)
            ? probe.Value.SuBinaryPath!
            : "su";

        if (!TryNormalizeSuBinary(suBin, out var safeSu))
        {
            safeSu = "su";
        }

        const string verifyInner =
            "id; echo " + ProbeSeparator + "; " +
            "getenforce 2>/dev/null || true; echo " + ProbeSeparator + "; " +
            "(magisk -V 2>/dev/null || magisk -v 2>/dev/null || true); echo " + ProbeSeparator + "; " +
            "(/data/adb/ksu/bin/ksud -V 2>/dev/null || ksud -V 2>/dev/null || true); echo " + ProbeSeparator + "; " +
            "(/data/adb/ap/bin/apd -V 2>/dev/null || true)";

        var suCmd = $"{FormatSuExecutable(safeSu)} -c {PosixShellEscaper.QuoteRaw(verifyInner)}";
        var exec = await ExecuteAdbAsync(serial, ["shell", suCmd], "explicit root verification (su -c id)", TimeSpan.FromSeconds(15), cancellationToken)
            .ConfigureAwait(false);

        if (!exec.IsSuccess)
        {
            var errMsg = $"{exec.Error.Message} {exec.Error.TechnicalDetails}";
            var isDenied = exec.Error.Code == ErrorCode.PermissionDenied
                || errMsg.Contains("Permission denied", StringComparison.OrdinalIgnoreCase)
                || errMsg.Contains("Access denied", StringComparison.OrdinalIgnoreCase)
                || errMsg.Contains("Rejected", StringComparison.OrdinalIgnoreCase)
                || errMsg.Contains("not allowed", StringComparison.OrdinalIgnoreCase);
            if (isDenied)
            {
                return Result<RootCapabilities>.Success(new RootCapabilities(
                    serial.Value,
                    probe.IsSuccess && probe.Value.IsSuBinaryPresent,
                    IsRootGranted: false,
                    probe.IsSuccess ? probe.Value.Provider : RootProvider.None,
                    suBin == "su" ? null : suBin,
                    null,
                    probe.IsSuccess ? probe.Value.SelinuxMode : null,
                    null,
                    timeProvider.GetUtcNow(),
                    "Superuser request was denied or blocked on the device."));
            }

            return Result<RootCapabilities>.Failure(exec.Error);
        }

        var parts = exec.Value.StandardOutput.Split(ProbeSeparator, StringSplitOptions.None);
        var idOut = parts.Length > 0 ? parts[0].Trim() : string.Empty;
        var selinuxOut = parts.Length > 1 ? NormalizeSelinux(parts[1]) : (probe.IsSuccess ? probe.Value.SelinuxMode : null);
        var magiskVer = parts.Length > 2 ? CleanVersionLine(parts[2]) : null;
        var ksuVer = parts.Length > 3 ? CleanVersionLine(parts[3]) : null;
        var apVer = parts.Length > 4 ? CleanVersionLine(parts[4]) : null;

        var granted = idOut.Contains("uid=0(", StringComparison.Ordinal);
        var provider = !string.IsNullOrWhiteSpace(magiskVer)
            ? RootProvider.Magisk
            : !string.IsNullOrWhiteSpace(ksuVer)
                ? RootProvider.KernelSU
                : !string.IsNullOrWhiteSpace(apVer)
                    ? RootProvider.APatch
                    : probe.IsSuccess && probe.Value.Provider != RootProvider.None
                        ? probe.Value.Provider
                        : (granted ? RootProvider.Generic : RootProvider.None);

        var managerVersion = magiskVer ?? ksuVer ?? apVer;
        return Result<RootCapabilities>.Success(new RootCapabilities(
            DeviceSerial: serial.Value,
            IsSuBinaryPresent: granted || (probe.IsSuccess && probe.Value.IsSuBinaryPresent),
            IsRootGranted: granted,
            Provider: provider,
            SuBinaryPath: safeSu == "su" ? ((probe.IsSuccess ? probe.Value.SuBinaryPath : null) ?? (granted ? "su" : null)) : safeSu,
            ManagerVersion: managerVersion,
            SelinuxMode: selinuxOut,
            UidSummary: granted ? idOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() : idOut,
            CheckedAt: timeProvider.GetUtcNow(),
            Notes: granted ? "Root shell verified via explicit su -c id." : "su did not return uid=0(root)."));
    }

    public async Task<Result<IReadOnlyList<RootModuleInfo>>> ListModulesAsync(
        DeviceSerial serial,
        string? suBinaryPath = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryNormalizeSuBinary(suBinaryPath, out var safeSu))
        {
            return Result<IReadOnlyList<RootModuleInfo>>.Failure(ErrorCode.ValidationFailed, "Invalid su binary path.");
        }

        const string inner =
            "if [ -d /data/adb/modules ]; then " +
            "for d in /data/adb/modules/*; do " +
            "[ -d \"$d\" ] || continue; " +
            "echo \"__MOD_BEGIN__\"; " +
            "echo \"__ID=$(basename \"$d\")\"; " +
            "[ -f \"$d/disable\" ] && echo \"__DISABLED=1\" || echo \"__DISABLED=0\"; " +
            "[ -f \"$d/remove\" ] && echo \"__REMOVE=1\" || echo \"__REMOVE=0\"; " +
            "[ -f \"$d/update\" ] && echo \"__UPDATE=1\" || echo \"__UPDATE=0\"; " +
            "[ -f \"$d/module.prop\" ] && cat \"$d/module.prop\" 2>/dev/null; " +
            "echo \"__MOD_END__\"; " +
            "done; " +
            "fi";

        var exec = await ExecuteRootShellAsync(serial, safeSu, inner, "list Magisk/KernelSU modules", TimeSpan.FromSeconds(15), cancellationToken)
            .ConfigureAwait(false);
        if (!exec.IsSuccess)
        {
            return Result<IReadOnlyList<RootModuleInfo>>.Failure(exec.Error);
        }

        var modules = ParseModulesOutput(exec.Value.StandardOutput);
        return Result<IReadOnlyList<RootModuleInfo>>.Success(modules);
    }

    public async Task<Result> SetModuleEnabledAsync(
        DeviceSerial serial,
        string moduleId,
        bool enabled,
        string? suBinaryPath = null,
        CancellationToken cancellationToken = default)
    {
        if (!ValidateModuleId(moduleId, out var safeId, out var err) || !TryNormalizeSuBinary(suBinaryPath, out var safeSu))
        {
            return Result.Failure(ErrorCode.ValidationFailed, err ?? "Invalid root module identifier.");
        }

        var disableFlagPath = PosixShellEscaper.QuoteRaw($"{ModulesBasePath}/{safeId}/disable");
        var moduleDirPath = PosixShellEscaper.QuoteRaw($"{ModulesBasePath}/{safeId}");
        var inner = enabled
            ? $"[ -d {moduleDirPath} ] && rm -f {disableFlagPath}"
            : $"[ -d {moduleDirPath} ] && touch {disableFlagPath}";

        var res = await ExecuteRootShellAsync(serial, safeSu, inner, $"toggle module {safeId} enabled={enabled}", TimeSpan.FromSeconds(10), cancellationToken)
            .ConfigureAwait(false);
        return res.ToResult();
    }

    public async Task<Result> SetModulePendingRemoveAsync(
        DeviceSerial serial,
        string moduleId,
        bool pendingRemove,
        string? suBinaryPath = null,
        CancellationToken cancellationToken = default)
    {
        if (!ValidateModuleId(moduleId, out var safeId, out var err) || !TryNormalizeSuBinary(suBinaryPath, out var safeSu))
        {
            return Result.Failure(ErrorCode.ValidationFailed, err ?? "Invalid root module identifier.");
        }

        var removeFlagPath = PosixShellEscaper.QuoteRaw($"{ModulesBasePath}/{safeId}/remove");
        var moduleDirPath = PosixShellEscaper.QuoteRaw($"{ModulesBasePath}/{safeId}");
        var inner = pendingRemove
            ? $"[ -d {moduleDirPath} ] && touch {removeFlagPath}"
            : $"[ -d {moduleDirPath} ] && rm -f {removeFlagPath}";

        var res = await ExecuteRootShellAsync(serial, safeSu, inner, $"set module {safeId} remove={pendingRemove}", TimeSpan.FromSeconds(10), cancellationToken)
            .ConfigureAwait(false);
        return res.ToResult();
    }

    public async Task<Result<string>> InstallModuleZipAsync(
        DeviceSerial serial,
        string localZipPath,
        RootProvider providerHint,
        string? suBinaryPath = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(localZipPath)
            || !File.Exists(localZipPath)
            || !localZipPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            return Result<string>.Failure(ErrorCode.ValidationFailed, "Select an existing module .zip package.");
        }

        if (!TryNormalizeSuBinary(suBinaryPath, out var safeSu))
        {
            return Result<string>.Failure(ErrorCode.ValidationFailed, "Invalid su binary path.");
        }

        var tempRemote = RemotePath.Create($"/data/local/tmp/df_mod_{Guid.NewGuid():N}.zip");
        await using (var fs = new FileStream(localZipPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true))
        {
            var push = await syncClient.SendFileAsync(serial, fs, fs.Length, tempRemote, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!push.IsSuccess)
            {
                return Result<string>.Failure(push.Error);
            }
        }

        try
        {
            var quotedTemp = PosixShellEscaper.Quote(tempRemote);
            var inner = providerHint switch
            {
                RootProvider.KernelSU => $"(command -v ksud >/dev/null 2>&1 && ksud module install {quotedTemp}) || (/data/adb/ksu/bin/ksud module install {quotedTemp})",
                RootProvider.APatch => $"(/data/adb/ap/bin/apd module install {quotedTemp}) || magisk --install-module {quotedTemp}",
                _ => $"(command -v magisk >/dev/null 2>&1 && magisk --install-module {quotedTemp}) || (/data/adb/ksu/bin/ksud module install {quotedTemp})",
            };

            var exec = await ExecuteRootShellAsync(serial, safeSu, inner, "install root module zip", TimeSpan.FromSeconds(120), cancellationToken)
                .ConfigureAwait(false);
            if (!exec.IsSuccess)
            {
                return Result<string>.Failure(exec.Error);
            }

            var output = string.IsNullOrWhiteSpace(exec.Value.StandardOutput)
                ? exec.Value.StandardError
                : exec.Value.StandardOutput;
            return Result<string>.Success(string.IsNullOrWhiteSpace(output)
                ? "Module installed. Reboot the device to activate module changes."
                : output.Trim());
        }
        finally
        {
            await CleanupTempRemotePathAsync(serial, tempRemote).ConfigureAwait(false);
        }
    }

    public async Task<Result<RootPartitionDumpResult>> ExtractPartitionImageAsync(
        DeviceSerial serial,
        RootPartitionTarget target,
        string localDestinationDirectory,
        string? suBinaryPath = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryNormalizeSuBinary(suBinaryPath, out var safeSu))
        {
            return Result<RootPartitionDumpResult>.Failure(ErrorCode.ValidationFailed, "Invalid su binary path.");
        }

        if (!LocalDestinationGuard.TryValidateRootDirectory(localDestinationDirectory, out var validatedDest, out var destErr))
        {
            return Result<RootPartitionDumpResult>.Failure(ErrorCode.ValidationFailed, destErr ?? "Choose a valid local folder for partition image output.");
        }

        var slotRes = await ExecuteAdbAsync(serial, ["shell", "getprop", "ro.boot.slot_suffix"], "query slot suffix", TimeSpan.FromSeconds(5), cancellationToken)
            .ConfigureAwait(false);
        var slotSuffix = slotRes.IsSuccess ? slotRes.Value.StandardOutput.Trim() : string.Empty;
        if (slotSuffix is not ("_a" or "_b"))
        {
            slotSuffix = string.Empty;
        }

        var candidates = ResolvePartitionCandidates(target, slotSuffix);
        var tempRemote = RemotePath.Create($"/data/local/tmp/df_part_{Guid.NewGuid():N}.img");
        var quotedTemp = PosixShellEscaper.Quote(tempRemote);

        var locateScript = new StringBuilder();
        locateScript.Append("SRC=''; ");
        foreach (var cand in candidates)
        {
            var blockPath = PosixShellEscaper.QuoteRaw($"/dev/block/by-name/{cand}");
            locateScript.Append($"[ -e {blockPath} ] && SRC={blockPath} && [ -n \"$SRC\" ] && break; ");
        }
        locateScript.Append($"[ -z \"$SRC\" ] && echo __DF_NO_PARTITION && exit 2; ");
        locateScript.Append($"echo \"__DF_SRC=$SRC\"; ");
        locateScript.Append($"dd if=\"$SRC\" of={quotedTemp} bs=4194304 2>&1 && chmod 0644 {quotedTemp}");

        try
        {
            var dumpExec = await ExecuteRootShellAsync(serial, safeSu, locateScript.ToString(), $"dump {target} partition image", TimeSpan.FromSeconds(180), cancellationToken)
                .ConfigureAwait(false);
            if (!dumpExec.IsSuccess)
            {
                return Result<RootPartitionDumpResult>.Failure(
                    dumpExec.Error.Code,
                    dumpExec.ValueOrDefaultOutputContains("__DF_NO_PARTITION")
                        ? $"Block device for {target} was not found under /dev/block/by-name."
                        : dumpExec.Error.Message,
                    dumpExec.Error.TechnicalDetails);
            }

            var resolvedBlock = dumpExec.Value.StandardOutput
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault(l => l.StartsWith("__DF_SRC=", StringComparison.Ordinal))?
                ["__DF_SRC=".Length..].Trim() ?? $"/dev/block/by-name/{candidates[0]}";

            var partFileName = Path.GetFileName(resolvedBlock);
            if (string.IsNullOrWhiteSpace(partFileName))
            {
                partFileName = target.ToString().ToLowerInvariant();
            }

            var outFileName = $"{partFileName}_{serial.Value}_{timeProvider.GetUtcNow():yyyyMMdd_HHmmss}.img";
            var outPath = Path.Combine(validatedDest, outFileName);

            var statRes = await syncClient.StatAsync(serial, tempRemote, followSymlinks: true, cancellationToken).ConfigureAwait(false);
            var expectedSize = statRes.IsSuccess ? (long?)statRes.Value.Size : null;

            await using (var outStream = new FileStream(outPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 64 * 1024, useAsync: true))
            {
                var recv = await syncClient.ReceiveFileAsync(serial, tempRemote, outStream, expectedSize, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (!recv.IsSuccess)
                {
                    return Result<RootPartitionDumpResult>.Failure(recv.Error);
                }
            }

            string sha256;
            await using (var hashStream = new FileStream(outPath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true))
            {
                sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(hashStream, cancellationToken).ConfigureAwait(false));
            }

            return Result<RootPartitionDumpResult>.Success(new RootPartitionDumpResult(
                serial.Value,
                target,
                partFileName,
                resolvedBlock,
                outPath,
                new FileInfo(outPath).Length,
                sha256,
                timeProvider.GetUtcNow()));
        }
        finally
        {
            await CleanupTempRemotePathAsync(serial, tempRemote).ConfigureAwait(false);
        }
    }

    public async Task<Result<RootAppBackupResult>> BackupAppAndPrivateDataAsync(
        DeviceSerial serial,
        AndroidPackageName packageName,
        string localDestinationRootDirectory,
        string? suBinaryPath = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryNormalizeSuBinary(suBinaryPath, out var safeSu))
        {
            return Result<RootAppBackupResult>.Failure(ErrorCode.ValidationFailed, "Invalid su binary path.");
        }

        if (!LocalDestinationGuard.TryValidateRootDirectory(localDestinationRootDirectory, out var validatedDest, out var destErr))
        {
            return Result<RootAppBackupResult>.Failure(ErrorCode.ValidationFailed, destErr ?? "Choose a valid local destination directory.");
        }

        var detailsRes = await packageClient.GetPackageDetailsAsync(serial, packageName, cancellationToken).ConfigureAwait(false);
        var remoteApkPath = detailsRes.IsSuccess ? detailsRes.Value.BaseApkPath : null;
        if (string.IsNullOrWhiteSpace(remoteApkPath))
        {
            var pmPathRes = await ExecuteAdbAsync(serial, ["shell", "pm", "path", packageName.Value], "resolve base.apk path", TimeSpan.FromSeconds(10), cancellationToken)
                .ConfigureAwait(false);
            if (pmPathRes.IsSuccess)
            {
                remoteApkPath = pmPathRes.Value.StandardOutput
                    .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(l => l.StartsWith("package:", StringComparison.Ordinal))
                    .Select(l => l["package:".Length..].Trim())
                    .FirstOrDefault();
            }
        }

        var now = timeProvider.GetUtcNow();
        var backupDir = Path.Combine(validatedDest, $"rootapp_{packageName.Value}_{now:yyyyMMdd_HHmmss}");
        Directory.CreateDirectory(backupDir);

        string? localApkPath = null;
        string? apkSha256 = null;
        long totalBytes = 0;
        if (!string.IsNullOrWhiteSpace(remoteApkPath)
            && RemotePath.TryCreate(remoteApkPath, out var parsedApkNullable)
            && parsedApkNullable is { } parsedApkPath)
        {
            localApkPath = Path.Combine(backupDir, "base.apk");
            await using var apkOut = new FileStream(localApkPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 64 * 1024, useAsync: true);
            var recvApk = await syncClient.ReceiveFileAsync(serial, parsedApkPath, apkOut, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (recvApk.IsSuccess)
            {
                apkOut.Position = 0;
                apkSha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(apkOut, cancellationToken).ConfigureAwait(false));
                totalBytes += apkOut.Length;
            }
            else
            {
                apkOut.Close();
                try { File.Delete(localApkPath); } catch { }
                localApkPath = null;
            }
        }

        var tempDataTar = RemotePath.Create($"/data/local/tmp/df_appdata_{Guid.NewGuid():N}.tar");
        var quotedPkgDir = PosixShellEscaper.QuoteRaw($"/data/user/0/{packageName.Value}");
        var quotedPkgName = PosixShellEscaper.QuoteRaw(packageName.Value);
        var quotedTar = PosixShellEscaper.Quote(tempDataTar);

        var tarScript =
            $"[ -d {quotedPkgDir} ] || {{ echo __DF_NO_DATA_DIR; exit 2; }}; " +
            $"UID_VAL=$(stat -c %u {quotedPkgDir} 2>/dev/null || echo 0); " +
            $"echo \"__DF_UID=$UID_VAL\"; " +
            $"tar -cpf {quotedTar} -C /data/user/0 {quotedPkgName} && " +
            $"((chown shell:shell {quotedTar} 2>/dev/null && chmod 0600 {quotedTar}) || chmod 0644 {quotedTar})";

        try
        {
            var tarExec = await ExecuteRootShellAsync(serial, safeSu, tarScript, $"archive /data/user/0/{packageName.Value}", TimeSpan.FromSeconds(180), cancellationToken)
                .ConfigureAwait(false);
            if (!tarExec.IsSuccess)
            {
                return Result<RootAppBackupResult>.Failure(tarExec.Error);
            }

            var sourceUid = 0;
            var uidLine = tarExec.Value.StandardOutput
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault(l => l.StartsWith("__DF_UID=", StringComparison.Ordinal));
            if (uidLine is not null)
            {
                _ = int.TryParse(uidLine["__DF_UID=".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out sourceUid);
            }

            var localTarPath = Path.Combine(backupDir, "data.tar");
            await using (var tarOut = new FileStream(localTarPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 64 * 1024, useAsync: true))
            {
                var recvTar = await syncClient.ReceiveFileAsync(serial, tempDataTar, tarOut, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (!recvTar.IsSuccess)
                {
                    return Result<RootAppBackupResult>.Failure(recvTar.Error);
                }
            }

            string dataSha256;
            await using (var tarHashStream = new FileStream(localTarPath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true))
            {
                dataSha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(tarHashStream, cancellationToken).ConfigureAwait(false));
                totalBytes += tarHashStream.Length;
            }

            var manifest = new RootAppArchiveManifest
            {
                FormatVersion = 1,
                DeviceSerial = serial.Value,
                PackageName = packageName.Value,
                SourceUid = sourceUid,
                CreatedAt = now,
                ApkFileName = localApkPath is null ? null : "base.apk",
                ApkSha256 = apkSha256,
                DataTarFileName = "data.tar",
                DataTarSha256 = dataSha256,
                TotalBytes = totalBytes,
            };

            var manifestJson = JsonSerializer.Serialize(manifest, JsonOptions);
            var manifestSha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(manifestJson)));
            var manifestPath = Path.Combine(backupDir, "root-app-manifest.json");
            await File.WriteAllTextAsync(manifestPath, manifestJson, Encoding.UTF8, cancellationToken).ConfigureAwait(false);

            return Result<RootAppBackupResult>.Success(new RootAppBackupResult(
                serial.Value,
                packageName.Value,
                backupDir,
                localApkPath,
                localTarPath,
                manifestPath,
                totalBytes,
                manifestSha256,
                sourceUid,
                now));
        }
        finally
        {
            await CleanupTempRemotePathAsync(serial, tempDataTar).ConfigureAwait(false);
        }
    }

    public async Task<Result<RootAppRestoreResult>> RestoreAppAndPrivateDataAsync(
        DeviceSerial serial,
        string backupDirectory,
        bool restoreApk,
        string? suBinaryPath = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryNormalizeSuBinary(suBinaryPath, out var safeSu))
        {
            return Result<RootAppRestoreResult>.Failure(ErrorCode.ValidationFailed, "Invalid su binary path.");
        }

        if (!LocalDestinationGuard.TryValidateRootDirectory(backupDirectory, out var canonicalRoot, out var dirErr)
            || !Directory.Exists(canonicalRoot)
            || !LocalDestinationGuard.TryEnsureNoReparsePointEscape(canonicalRoot, canonicalRoot, out dirErr))
        {
            return Result<RootAppRestoreResult>.Failure(
                ErrorCode.ValidationFailed,
                dirErr ?? "Selected root app backup folder does not exist.");
        }

        if (!LocalDestinationGuard.TryResolveContainedPath(canonicalRoot, ["root-app-manifest.json"], out var manifestPath, out var manPathErr)
            || !LocalDestinationGuard.TryEnsureNoReparsePointEscape(canonicalRoot, manifestPath, out manPathErr))
        {
            return Result<RootAppRestoreResult>.Failure(ErrorCode.ValidationFailed, manPathErr ?? "Invalid manifest path.");
        }

        if (!File.Exists(manifestPath))
        {
            return Result<RootAppRestoreResult>.Failure(ErrorCode.ValidationFailed, "Folder does not contain a valid root-app-manifest.json file.");
        }

        var manifestJson = await File.ReadAllTextAsync(manifestPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        var manifest = JsonSerializer.Deserialize<RootAppArchiveManifest>(manifestJson, JsonOptions);
        if (manifest is null
            || !AndroidPackageName.TryCreate(manifest.PackageName, out var pkgNullable, out _)
            || pkgNullable is not { } packageName)
        {
            return Result<RootAppRestoreResult>.Failure(ErrorCode.ValidationFailed, "Manifest contains an invalid or missing Android package identifier.");
        }

        if (!LocalDestinationGuard.TryResolveContainedPath(canonicalRoot, [manifest.DataTarFileName], out var dataTarPath, out var tarPathErr)
            || !LocalDestinationGuard.TryEnsureNoReparsePointEscape(canonicalRoot, dataTarPath, out tarPathErr))
        {
            return Result<RootAppRestoreResult>.Failure(
                ErrorCode.ValidationFailed,
                tarPathErr ?? "Manifest specifies an unsafe data.tar filename.");
        }

        if (!File.Exists(dataTarPath))
        {
            return Result<RootAppRestoreResult>.Failure(ErrorCode.ValidationFailed, "Backup archive is missing data.tar.");
        }

        await using (var tarVerifyStream = new FileStream(dataTarPath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true))
        {
            var actualDataHash = Convert.ToHexStringLower(await SHA256.HashDataAsync(tarVerifyStream, cancellationToken).ConfigureAwait(false));
            if (!string.Equals(actualDataHash, manifest.DataTarSha256, StringComparison.OrdinalIgnoreCase))
            {
                return Result<RootAppRestoreResult>.Failure(ErrorCode.VerificationFailed, "data.tar SHA-256 verification failed; aborting root restore.");
            }
        }

        var tarSafety = await ValidateAppPrivateDataTarArchiveAsync(dataTarPath, packageName.Value, cancellationToken).ConfigureAwait(false);
        if (!tarSafety.IsSuccess)
        {
            return Result<RootAppRestoreResult>.Failure(tarSafety.Error);
        }

        var apkRestored = false;
        if (restoreApk && !string.IsNullOrWhiteSpace(manifest.ApkFileName))
        {
            if (!LocalDestinationGuard.TryResolveContainedPath(canonicalRoot, [manifest.ApkFileName], out var apkPath, out var apkPathErr)
                || !LocalDestinationGuard.TryEnsureNoReparsePointEscape(canonicalRoot, apkPath, out apkPathErr))
            {
                return Result<RootAppRestoreResult>.Failure(
                    ErrorCode.ValidationFailed,
                    apkPathErr ?? "Manifest specifies an unsafe APK filename.");
            }

            if (!File.Exists(apkPath))
            {
                return Result<RootAppRestoreResult>.Failure(ErrorCode.ValidationFailed, $"Expected APK '{manifest.ApkFileName}' is missing from archive.");
            }

            if (!string.IsNullOrWhiteSpace(manifest.ApkSha256))
            {
                await using var apkVerify = new FileStream(apkPath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true);
                var actualApkHash = Convert.ToHexStringLower(await SHA256.HashDataAsync(apkVerify, cancellationToken).ConfigureAwait(false));
                if (!string.Equals(actualApkHash, manifest.ApkSha256, StringComparison.OrdinalIgnoreCase))
                {
                    return Result<RootAppRestoreResult>.Failure(ErrorCode.VerificationFailed, "base.apk SHA-256 verification failed; aborting restore.");
                }
            }

            var installRes = await packageClient.InstallApkAsync(serial, apkPath, new ApkInstallOptions { ReplaceExisting = true }, cancellationToken)
                .ConfigureAwait(false);
            if (!installRes.IsSuccess)
            {
                return Result<RootAppRestoreResult>.Failure(installRes.Error);
            }

            apkRestored = true;
        }

        var tempRemoteTar = RemotePath.Create($"/data/local/tmp/df_restore_{Guid.NewGuid():N}.tar");
        await using (var tarUploadStream = new FileStream(dataTarPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true))
        {
            var send = await syncClient.SendFileAsync(serial, tarUploadStream, tarUploadStream.Length, tempRemoteTar, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (!send.IsSuccess)
            {
                return Result<RootAppRestoreResult>.Failure(send.Error);
            }
        }

        try
        {
            var quotedPkg = PosixShellEscaper.QuoteRaw(packageName.Value);
            var quotedTargetDir = PosixShellEscaper.QuoteRaw($"/data/user/0/{packageName.Value}");
            var quotedTar = PosixShellEscaper.Quote(tempRemoteTar);
            var restoreScript =
                $"am force-stop {quotedPkg} 2>/dev/null || true; " +
                $"UID_VAL=$(stat -c %u {quotedTargetDir} 2>/dev/null || awk -v p={quotedPkg} '$1==p {{print $2}}' /data/system/packages.list 2>/dev/null | head -n 1); " +
                $"[ -z \"$UID_VAL\" ] && UID_VAL=\"{manifest.SourceUid}\"; " +
                $"[ \"$UID_VAL\" -gt 0 ] 2>/dev/null || {{ echo __DF_NO_UID; exit 2; }}; " +
                $"tar -xpf {quotedTar} -C /data/user/0 && " +
                $"chown -R \"$UID_VAL:$UID_VAL\" {quotedTargetDir} && " +
                $"RES_OUT=$(restorecon -R {quotedTargetDir} 2>&1 || true); " +
                $"echo \"__DF_RESTORE_UID=$UID_VAL\"; " +
                $"echo \"__DF_RESTORECON=$RES_OUT\"";

            var restoreExec = await ExecuteRootShellAsync(serial, safeSu, restoreScript, $"restore /data/user/0/{packageName.Value}", TimeSpan.FromSeconds(180), cancellationToken)
                .ConfigureAwait(false);
            if (!restoreExec.IsSuccess)
            {
                return Result<RootAppRestoreResult>.Failure(restoreExec.Error);
            }

            var lines = restoreExec.Value.StandardOutput
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var uidLine = lines
                .FirstOrDefault(l => l.StartsWith("__DF_RESTORE_UID=", StringComparison.Ordinal))?
                ["__DF_RESTORE_UID=".Length..] ?? manifest.SourceUid.ToString(CultureInfo.InvariantCulture);
            var restoreconOut = lines
                .FirstOrDefault(l => l.StartsWith("__DF_RESTORECON=", StringComparison.Ordinal))?
                ["__DF_RESTORECON=".Length..];
            var selinuxStatus = string.IsNullOrWhiteSpace(restoreconOut)
                ? $"restorecon -R /data/user/0/{packageName.Value} completed"
                : $"restorecon -R /data/user/0/{packageName.Value}: {restoreconOut}";

            return Result<RootAppRestoreResult>.Success(new RootAppRestoreResult(
                serial.Value,
                packageName.Value,
                canonicalRoot,
                apkRestored,
                PrivateDataRestored: true,
                OwnershipSummary: $"chown -R {uidLine}:{uidLine}",
                SelinuxRestoreStatus: selinuxStatus,
                RestoredAt: timeProvider.GetUtcNow()));
        }
        finally
        {
            await CleanupTempRemotePathAsync(serial, tempRemoteTar).ConfigureAwait(false);
        }
    }

    public async Task<Result<IReadOnlyList<AdbSyncEntry>>> ListRootDirectoryAsync(
        DeviceSerial serial,
        RemotePath path,
        string? suBinaryPath = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryNormalizeSuBinary(suBinaryPath, out var safeSu))
        {
            return Result<IReadOnlyList<AdbSyncEntry>>.Failure(ErrorCode.ValidationFailed, "Invalid su binary path.");
        }

        var quotedDir = PosixShellEscaper.Quote(path);
        var inner = $"ls -lAn {quotedDir} 2>/dev/null || ls -la {quotedDir}";
        var exec = await ExecuteRootShellAsync(serial, safeSu, inner, $"root list directory {path.Value}", TimeSpan.FromSeconds(15), cancellationToken)
            .ConfigureAwait(false);
        if (!exec.IsSuccess)
        {
            return Result<IReadOnlyList<AdbSyncEntry>>.Failure(exec.Error);
        }

        var parsed = ParseUnixLsOutput(path, exec.Value.StandardOutput);
        return Result<IReadOnlyList<AdbSyncEntry>>.Success(parsed);
    }

    public async Task<Result<byte[]>> ReadRootFileBytesAsync(
        DeviceSerial serial,
        RemotePath path,
        int maxBytes,
        string? suBinaryPath = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryNormalizeSuBinary(suBinaryPath, out var safeSu))
        {
            return Result<byte[]>.Failure(ErrorCode.ValidationFailed, "Invalid su binary path.");
        }

        var clamped = Math.Clamp(maxBytes, 1, 512 * 1024);
        var quoted = PosixShellEscaper.Quote(path);
        var inner = $"head -c {clamped.ToString(CultureInfo.InvariantCulture)} {quoted} | base64";
        var exec = await ExecuteRootShellAsync(serial, safeSu, inner, $"root read file {path.Value}", TimeSpan.FromSeconds(15), cancellationToken)
            .ConfigureAwait(false);
        if (!exec.IsSuccess)
        {
            return Result<byte[]>.Failure(exec.Error);
        }

        try
        {
            var b64 = string.Concat(exec.Value.StandardOutput.Where(c => !char.IsWhiteSpace(c)));
            return Result<byte[]>.Success(Convert.FromBase64String(b64));
        }
        catch (FormatException ex)
        {
            return Result<byte[]>.Failure(ErrorCode.MalformedOutput, "Failed to decode root file contents.", ex.Message);
        }
    }

    public async Task<Result> RootCreateDirectoryAsync(
        DeviceSerial serial,
        RemotePath path,
        string? suBinaryPath = null,
        CancellationToken cancellationToken = default)
    {
        if (path.IsProtectedSystemRoot)
        {
            return Result.Failure(ErrorCode.ValidationFailed, $"Creating protected system root '{path.Value}' is prohibited.");
        }

        if (!TryNormalizeSuBinary(suBinaryPath, out var safeSu))
        {
            return Result.Failure(ErrorCode.ValidationFailed, "Invalid su binary path.");
        }

        var exec = await ExecuteRootShellAsync(serial, safeSu, $"mkdir -p {PosixShellEscaper.Quote(path)}", "root mkdir", TimeSpan.FromSeconds(15), cancellationToken)
            .ConfigureAwait(false);
        return exec.ToResult();
    }

    public async Task<Result> RootRenameAsync(
        DeviceSerial serial,
        RemotePath sourcePath,
        RemotePath destinationPath,
        string? suBinaryPath = null,
        CancellationToken cancellationToken = default)
    {
        if (sourcePath.IsProtectedSystemRoot || destinationPath.IsProtectedSystemRoot)
        {
            return Result.Failure(ErrorCode.ValidationFailed, "Renaming protected system/storage roots is prohibited.");
        }

        if (!TryNormalizeSuBinary(suBinaryPath, out var safeSu))
        {
            return Result.Failure(ErrorCode.ValidationFailed, "Invalid su binary path.");
        }

        var inner = $"mv -n {PosixShellEscaper.Quote(sourcePath)} {PosixShellEscaper.Quote(destinationPath)}";
        var exec = await ExecuteRootShellAsync(serial, safeSu, inner, "root mv", TimeSpan.FromSeconds(15), cancellationToken)
            .ConfigureAwait(false);
        return exec.ToResult();
    }

    public async Task<Result> RootDeleteAsync(
        DeviceSerial serial,
        RemotePath path,
        bool recursive,
        string? suBinaryPath = null,
        CancellationToken cancellationToken = default)
    {
        if (path.IsProtectedRootTarget)
        {
            return Result.Failure(ErrorCode.ValidationFailed, $"Deleting protected system root '{path.Value}' is prohibited.");
        }

        if (!TryNormalizeSuBinary(suBinaryPath, out var safeSu))
        {
            return Result.Failure(ErrorCode.ValidationFailed, "Invalid su binary path.");
        }

        var flag = recursive ? "-rf" : "-f";
        var exec = await ExecuteRootShellAsync(serial, safeSu, $"rm {flag} {PosixShellEscaper.Quote(path)}", $"root rm {flag}", TimeSpan.FromSeconds(30), cancellationToken)
            .ConfigureAwait(false);
        return exec.ToResult();
    }

    public async Task<Result<string>> CaptureKernelDmesgAsync(
        DeviceSerial serial,
        string? suBinaryPath = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryNormalizeSuBinary(suBinaryPath, out var safeSu))
        {
            return Result<string>.Failure(ErrorCode.ValidationFailed, "Invalid su binary path.");
        }

        var exec = await ExecuteRootShellAsync(serial, safeSu, "dmesg -T 2>/dev/null || dmesg", "capture kernel dmesg", TimeSpan.FromSeconds(20), cancellationToken)
            .ConfigureAwait(false);
        if (!exec.IsSuccess)
        {
            return Result<string>.Failure(exec.Error);
        }

        return Result<string>.Success(exec.Value.StandardOutput);
    }

    public static bool ValidateModuleId(string? moduleId, out string normalized, out string? error)
    {
        normalized = (moduleId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalized) || !ModuleIdPattern().IsMatch(normalized))
        {
            error = "Root module ID must contain only letters, digits, '.', '_', or '-' (1–64 chars).";
            return false;
        }

        error = null;
        return true;
    }

    public static bool TryNormalizeSuBinary(string? candidate, out string safeSu)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            safeSu = "su";
            return true;
        }

        var trimmed = candidate.Trim();
        if (StandardBinaryAllowlist.Contains(trimmed))
        {
            safeSu = trimmed;
            return true;
        }

        if (RemotePath.TryCreate(trimmed, out var rp) && rp.Value.FileName.Equals("su", StringComparison.Ordinal))
        {
            safeSu = rp.Value.Value;
            return true;
        }

        safeSu = "su";
        return false;
    }

    public static IReadOnlyList<RootModuleInfo> ParseModulesOutput(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        var list = new List<RootModuleInfo>();
        var blocks = raw.Split("__MOD_BEGIN__", StringSplitOptions.RemoveEmptyEntries);
        foreach (var block in blocks)
        {
            var endIdx = block.IndexOf("__MOD_END__", StringComparison.Ordinal);
            var body = endIdx >= 0 ? block[..endIdx] : block;
            string? id = null;
            string? name = null;
            string? version = null;
            string? author = null;
            string? description = null;
            var disabled = false;
            var pendingRemove = false;
            var hasUpdate = false;

            foreach (var rawLine in body.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (rawLine.StartsWith("__ID=", StringComparison.Ordinal)) id = rawLine["__ID=".Length..].Trim();
                else if (rawLine == "__DISABLED=1") disabled = true;
                else if (rawLine == "__REMOVE=1") pendingRemove = true;
                else if (rawLine == "__UPDATE=1") hasUpdate = true;
                else
                {
                    var eq = rawLine.IndexOf('=');
                    if (eq <= 0) continue;
                    var key = rawLine[..eq].Trim();
                    var val = rawLine[(eq + 1)..].Trim();
                    if (key.Equals("name", StringComparison.OrdinalIgnoreCase)) name = val;
                    else if (key.Equals("version", StringComparison.OrdinalIgnoreCase)) version = val;
                    else if (key.Equals("author", StringComparison.OrdinalIgnoreCase)) author = val;
                    else if (key.Equals("description", StringComparison.OrdinalIgnoreCase)) description = val;
                }
            }

            if (!string.IsNullOrWhiteSpace(id) && ValidateModuleId(id, out var cleanId, out _))
            {
                list.Add(new RootModuleInfo(
                    cleanId,
                    string.IsNullOrWhiteSpace(name) ? cleanId : name,
                    version,
                    author,
                    description,
                    IsEnabled: !disabled,
                    PendingRemove: pendingRemove,
                    HasUpdate: hasUpdate,
                    ModuleDirectory: $"{ModulesBasePath}/{cleanId}"));
            }
        }

        return list.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static IReadOnlyList<AdbSyncEntry> ParseUnixLsOutput(RemotePath parentDir, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        var entries = new List<AdbSyncEntry>();
        foreach (var rawLine in raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.TrimEnd();
            if (line.Length == 0 || line.StartsWith("total ", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var match = LsLinePattern().Match(line);
            if (!match.Success)
            {
                continue;
            }

            var modeText = match.Groups["mode"].Value;
            var sizeStr = match.Groups["size"].Value;
            var dateStr = match.Groups["date"].Value;
            var timeStr = match.Groups["time"].Value;
            var namePart = match.Groups["name"].Value.Trim();

            var typeChar = modeText[0];
            if (typeChar == 'l' && namePart.Contains(" -> ", StringComparison.Ordinal))
            {
                namePart = namePart[..namePart.IndexOf(" -> ", StringComparison.Ordinal)].Trim();
            }

            if (namePart is "." or ".." || string.IsNullOrWhiteSpace(namePart))
            {
                continue;
            }

            long sizeBytes = 0;
            if (typeChar is not ('c' or 'b'))
            {
                _ = long.TryParse(sizeStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out sizeBytes);
            }

            DateTimeOffset? mtime = DateTimeOffset.TryParse($"{dateStr} {timeStr}", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedDate)
                ? parsedDate
                : null;

            uint unixMode = typeChar switch
            {
                'd' => 0x41ED, // S_IFDIR | 0755
                'l' => 0xA1FF, // S_IFLNK | 0777
                _ => 0x81A4,   // S_IFREG | 0644
            };

            var fullPath = parentDir.IsRoot
                ? $"/{namePart}"
                : $"{parentDir.Value}/{namePart}";

            entries.Add(new AdbSyncEntry
            {
                Name = namePart,
                FullPath = fullPath,
                Mode = unixMode,
                Size = typeChar == 'd' ? 0 : sizeBytes,
                ModifiedAt = mtime,
            });
        }

        return entries
            .OrderByDescending(e => e.IsDirectory || e.IsSymlink)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static IReadOnlyList<string> ResolvePartitionCandidates(RootPartitionTarget target, string slotSuffix) =>
        target switch
        {
            RootPartitionTarget.Boot => string.IsNullOrEmpty(slotSuffix) ? ["boot", "boot_a", "boot_b"] : [$"boot{slotSuffix}", "boot"],
            RootPartitionTarget.BootA => ["boot_a", "boot"],
            RootPartitionTarget.BootB => ["boot_b", "boot"],
            RootPartitionTarget.InitBoot => string.IsNullOrEmpty(slotSuffix) ? ["init_boot", "init_boot_a", "init_boot_b"] : [$"init_boot{slotSuffix}", "init_boot"],
            RootPartitionTarget.InitBootA => ["init_boot_a", "init_boot"],
            RootPartitionTarget.InitBootB => ["init_boot_b", "init_boot"],
            RootPartitionTarget.VendorBoot => string.IsNullOrEmpty(slotSuffix) ? ["vendor_boot", "vendor_boot_a", "vendor_boot_b"] : [$"vendor_boot{slotSuffix}", "vendor_boot"],
            RootPartitionTarget.Recovery => string.IsNullOrEmpty(slotSuffix) ? ["recovery", "recovery_a", "recovery_b"] : [$"recovery{slotSuffix}", "recovery"],
            _ => ["boot"],
        };

    public async Task<Result<RootSecurityDiagnostics>> InspectSecurityAndBootDiagnosticsAsync(
        DeviceSerial serial,
        string? suBinaryPath = null,
        CancellationToken cancellationToken = default)
    {
        const string adbPropsCmd =
            "for k in ro.boot.verifiedbootstate ro.boot.flash.verifiedbootstate ro.boot.vbmeta.device_state ro.boot.flash.locked ro.boot.veritymode partition.system.verified partition.vendor.verified ro.boot.slot_suffix ro.build.ab_update ro.boot.dynamic_partitions ro.boot.dynamic_partitions_retrofit; do " +
            "v=$(getprop \"$k\" 2>/dev/null); if [ -n \"$v\" ]; then echo \"$k=$v\"; fi; done; " +
            "echo " + ProbeSeparator + "; " +
            "(test -d /data/adb/magisk && echo __DF_MAGISK) 2>/dev/null || true; " +
            "(test -x /data/adb/ksu/bin/ksud -o -d /data/adb/ksu && echo __DF_KSU) 2>/dev/null || true; " +
            "(test -d /data/adb/ap && echo __DF_APATCH) 2>/dev/null || true";

        var propsExec = await ExecuteAdbAsync(serial, ["shell", adbPropsCmd], "inspect AVB and boot-slot diagnostics", TimeSpan.FromSeconds(10), cancellationToken)
            .ConfigureAwait(false);
        if (!propsExec.IsSuccess)
        {
            return Result<RootSecurityDiagnostics>.Failure(propsExec.Error);
        }

        var parts = propsExec.Value.StandardOutput.Split(ProbeSeparator, StringSplitOptions.None);
        var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (parts.Length > 0)
        {
            foreach (var line in parts[0].Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var eq = line.IndexOf('=');
                if (eq > 0 && eq < line.Length - 1)
                {
                    props[line[..eq].Trim()] = line[(eq + 1)..].Trim();
                }
            }
        }

        var markers = parts.Length > 1 ? parts[1] : string.Empty;
        var provider = DetectProviderFromMarkers(markers, suBinaryPath);

        string? sqliteOut = null;
        string? denyStatusOut = null;
        string? denyListOut = null;
        string? bootCtlOut = null;
        string? zygiskModOut = null;
        var usedRoot = false;

        if (!string.IsNullOrWhiteSpace(suBinaryPath) && TryNormalizeSuBinary(suBinaryPath, out var safeSu))
        {
            const string rootInspectScript =
                "(magisk --sqlite \"SELECT key,value FROM settings WHERE key IN ('zygisk','denylist');\" 2>/dev/null || true); " +
                "echo __DF_S1__; " +
                "(magisk --denylist status 2>&1 || true); " +
                "echo __DF_S2__; " +
                "(magisk --denylist ls 2>/dev/null || true); " +
                "echo __DF_S3__; " +
                "(bootctl get-current-slot 2>/dev/null || true); " +
                "echo __DF_S4__; " +
                "(for m in /data/adb/modules/zygisksu /data/adb/modules/rezygisk; do if [ -d \"$m\" ]; then if [ -f \"$m/disable\" ]; then echo __DF_ZYGISK_MOD_DISABLED; else echo __DF_ZYGISK_MOD_ACTIVE; fi; fi; done)";

            var suExec = await ExecuteRootShellAsync(serial, safeSu, rootInspectScript, "inspect Magisk Zygisk/DenyList & bootctl", TimeSpan.FromSeconds(10), cancellationToken)
                .ConfigureAwait(false);
            if (suExec.IsSuccess)
            {
                usedRoot = true;
                var segs = suExec.Value.StandardOutput.Split(["__DF_S1__", "__DF_S2__", "__DF_S3__", "__DF_S4__"], StringSplitOptions.None);
                sqliteOut = segs.Length > 0 ? segs[0] : null;
                denyStatusOut = segs.Length > 1 ? segs[1] : null;
                denyListOut = segs.Length > 2 ? segs[2] : null;
                bootCtlOut = segs.Length > 3 ? segs[3] : null;
                zygiskModOut = segs.Length > 4 ? segs[4] : null;
            }
        }

        return Result<RootSecurityDiagnostics>.Success(RootSecurityDiagnosticsParser.Parse(
            serial.Value,
            provider,
            props,
            sqliteOut,
            denyStatusOut,
            denyListOut,
            bootCtlOut,
            zygiskModOut,
            usedRoot,
            timeProvider.GetUtcNow()));
    }

    private static RootProvider DetectProviderFromMarkers(string markers, string? suPath)
    {
        if (markers.Contains("__DF_MAGISK", StringComparison.Ordinal)) return RootProvider.Magisk;
        if (markers.Contains("__DF_KSU", StringComparison.Ordinal) || (!string.IsNullOrWhiteSpace(suPath) && suPath.Contains("/ksu/", StringComparison.Ordinal))) return RootProvider.KernelSU;
        if (markers.Contains("__DF_APATCH", StringComparison.Ordinal) || (!string.IsNullOrWhiteSpace(suPath) && suPath.Contains("/ap/", StringComparison.Ordinal))) return RootProvider.APatch;
        return string.IsNullOrWhiteSpace(suPath) ? RootProvider.None : RootProvider.Generic;
    }

    private static string? NormalizeSelinux(string raw)
    {
        var first = raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        return first is "Enforcing" or "Permissive" or "Disabled" ? first : null;
    }

    private static string? CleanVersionLine(string raw) =>
        raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
           .FirstOrDefault(l => !l.Contains("not found", StringComparison.OrdinalIgnoreCase));

    private static string FormatSuExecutable(string safeSu) =>
        string.Equals(safeSu, "su", StringComparison.Ordinal)
            ? "su"
            : PosixShellEscaper.QuoteRaw(safeSu);

    private async Task CleanupTempRemotePathAsync(DeviceSerial serial, RemotePath tempRemote)
    {
        try
        {
            await ExecuteAdbAsync(serial, ["shell", $"rm -f {PosixShellEscaper.Quote(tempRemote)}"], "cleanup root temp file", TimeSpan.FromSeconds(5), CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private Task<Result<ProcessResult>> ExecuteRootShellAsync(
        DeviceSerial serial,
        string safeSu,
        string allowlistedInnerScript,
        string description,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var cmd = $"{FormatSuExecutable(safeSu)} -c {PosixShellEscaper.QuoteRaw(allowlistedInnerScript)}";
        return ExecuteAdbAsync(serial, ["shell", cmd], description, timeout, cancellationToken);
    }

    private async Task<Result<ProcessResult>> ExecuteAdbAsync(
        DeviceSerial serial,
        IReadOnlyList<string> deviceArgs,
        string description,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var adb = toolRegistry.Get(ToolKind.Adb);
        if (!adb.IsAvailable || string.IsNullOrWhiteSpace(adb.Path))
        {
            return Result<ProcessResult>.Failure(
                adb.Status is ToolStatus.Invalid or ToolStatus.ConfiguredPathInvalid ? ErrorCode.ToolInvalid : ErrorCode.ToolNotFound,
                adb.Message ?? "ADB executable is not available.");
        }

        var args = new string[deviceArgs.Count + 2];
        args[0] = "-s";
        args[1] = serial.Value;
        for (var i = 0; i < deviceArgs.Count; i++)
        {
            args[i + 2] = deviceArgs[i];
        }

        var configuredMin = Math.Clamp(settingsService.Current.CommandTimeoutSeconds, 3, 300);
        var effectiveTimeout = timeout.TotalSeconds < configuredMin ? TimeSpan.FromSeconds(configuredMin) : timeout;

        var res = await processRunner.RunAsync(
            new ProcessRequest
            {
                FileName = adb.Path,
                Arguments = args,
                Timeout = effectiveTimeout,
                MaxOutputChars = 4 * 1024 * 1024,
                KillEntireProcessTree = false,
                Environment = AdbEnvironmentHelper.BuildOptionalEnvironment(),
                LogDescription = description,
            },
            cancellationToken).ConfigureAwait(false);

        if (res.Cancelled) return Result<ProcessResult>.Failure(ErrorCode.Cancelled, $"Cancelled: {description}.");
        if (res.TimedOut) return Result<ProcessResult>.Failure(ErrorCode.Timeout, $"Timed out after {timeout.TotalSeconds:F0}s: {description}.");
        if (res.StartFailed) return Result<ProcessResult>.Failure(ErrorCode.ToolStartFailed, res.StartError ?? "Failed to start ADB.");

        if (res.ExitCode != 0)
        {
            var errText = string.IsNullOrWhiteSpace(res.StandardError) ? res.StandardOutput : res.StandardError;
            if (errText.Contains("Permission denied", StringComparison.OrdinalIgnoreCase)
                || errText.Contains("inaccessible or not found", StringComparison.OrdinalIgnoreCase)
                || res.ExitCode == 13)
            {
                return Result<ProcessResult>.Failure(ErrorCode.PermissionDenied, $"Root/permission denied ({description}).", LogSanitizer.Sanitize(errText));
            }

            return Result<ProcessResult>.Failure(ErrorCode.CommandFailed, $"Root command failed ({description}): {errText.Trim()}", LogSanitizer.Sanitize(errText));
        }

        return Result<ProcessResult>.Success(res);
    }

    internal static async Task<Result> ValidateAppPrivateDataTarArchiveAsync(
        string tarPath,
        string packageName,
        CancellationToken cancellationToken = default)
    {
        const int maxEntries = 50_000;
        const long maxTotalBytes = 4L * 1024 * 1024 * 1024;

        try
        {
            await using var stream = new FileStream(tarPath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true);
            using var reader = new TarReader(stream, leaveOpen: true);

            var entryCount = 0;
            long totalBytes = 0;
            var expectedPrefix = packageName + "/";

            while (await reader.GetNextEntryAsync(copyData: false, cancellationToken).ConfigureAwait(false) is { } entry)
            {
                entryCount++;
                if (entryCount > maxEntries)
                {
                    return Result.Failure(
                        ErrorCode.ValidationFailed,
                        $"Blocked data.tar restore: archive entry count exceeds safety limit ({maxEntries:N0}).");
                }

                if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.Directory))
                {
                    return Result.Failure(
                        ErrorCode.ValidationFailed,
                        $"Blocked unsafe data.tar entry '{entry.Name}': unsupported or dangerous tar entry type '{entry.EntryType}'.");
                }

                if (entry.Length < 0)
                {
                    return Result.Failure(ErrorCode.ValidationFailed, $"Blocked data.tar entry '{entry.Name}' with negative size.");
                }

                checked { totalBytes += entry.Length; }
                if (totalBytes > maxTotalBytes)
                {
                    return Result.Failure(ErrorCode.ValidationFailed, "Blocked data.tar restore: uncompressed archive size exceeds safety limit (4 GiB).");
                }

                var rawName = entry.Name;
                if (string.IsNullOrWhiteSpace(rawName)
                    || rawName.IndexOf('\0') >= 0
                    || rawName.IndexOf('\\') >= 0
                    || rawName.StartsWith('/'))
                {
                    return Result.Failure(ErrorCode.ValidationFailed, $"Blocked unsafe data.tar entry path '{rawName}'.");
                }

                var normalized = rawName.TrimEnd('/');
                if (normalized.StartsWith("./", StringComparison.Ordinal))
                {
                    normalized = normalized[2..];
                }

                if (string.IsNullOrEmpty(normalized))
                {
                    return Result.Failure(ErrorCode.ValidationFailed, $"Blocked unsafe data.tar root entry '{rawName}'.");
                }

                var segments = normalized.Split('/');
                if (segments.Any(s => string.IsNullOrEmpty(s) || s is "." or ".."))
                {
                    return Result.Failure(ErrorCode.ValidationFailed, $"Blocked data.tar traversal path '{rawName}'.");
                }

                if (!string.Equals(normalized, packageName, StringComparison.Ordinal)
                    && !normalized.StartsWith(expectedPrefix, StringComparison.Ordinal))
                {
                    return Result.Failure(
                        ErrorCode.ValidationFailed,
                        $"Blocked data.tar entry '{rawName}' escaping target package scope '{packageName}'.");
                }
            }

            if (entryCount == 0)
            {
                return Result.Failure(ErrorCode.ValidationFailed, "Blocked empty or invalid data.tar archive.");
            }

            return Result.Success();
        }
        catch (OverflowException)
        {
            return Result.Failure(ErrorCode.ValidationFailed, "Blocked data.tar restore: archive total size overflow.");
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or FormatException)
        {
            return Result.Failure(ErrorCode.ValidationFailed, $"Invalid or corrupted data.tar archive: {ex.Message}");
        }
    }

    private sealed class RootAppArchiveManifest
    {
        public int FormatVersion { get; init; }
        public string DeviceSerial { get; init; } = string.Empty;
        public string PackageName { get; init; } = string.Empty;
        public int SourceUid { get; init; }
        public DateTimeOffset CreatedAt { get; init; }
        public string? ApkFileName { get; init; }
        public string? ApkSha256 { get; init; }
        public string DataTarFileName { get; init; } = "data.tar";
        public string DataTarSha256 { get; init; } = string.Empty;
        public long TotalBytes { get; init; }
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex ModuleIdPattern();

    [GeneratedRegex(@"^(?<mode>[dlcbps-][rwxstST-]{9}[+@.]?)\s+\d+\s+\S+\s+\S+\s+(?<size>\d+(?:,\s*\d+)?)\s+(?<date>\d{4}-\d{2}-\d{2}|[A-Za-z]{3}\s+\d{1,2})\s+(?<time>\d{2}:\d{2}|\d{4})\s+(?<name>.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex LsLinePattern();
}

internal static class ResultExtensionsForRoot
{
    public static bool ValueOrDefaultOutputContains(this Result<ProcessResult> res, string token) =>
        res.Error is { } err
        && ((!string.IsNullOrEmpty(err.TechnicalDetails) && err.TechnicalDetails.Contains(token, StringComparison.Ordinal))
            || (!string.IsNullOrEmpty(err.Message) && err.Message.Contains(token, StringComparison.Ordinal)));
}
