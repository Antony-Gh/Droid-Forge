using System.Text.Json;
using System.Text.Json.Serialization;
using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.ValueObjects;
using DroidForge.Infrastructure.Security;

namespace DroidForge.Cli;

/// <summary>
/// Deterministic command dispatcher for <c>droidforge-cli</c>.
/// Exit codes: 0 = success, 2 = invalid usage/arguments, 3 = missing tool or target device, 4 = operation failure.
/// </summary>
public sealed partial class CliCommandDispatcher(
    IToolRegistry toolRegistry,
    IDeviceRegistry deviceRegistry,
    IDiagnosticsService diagnosticsService,
    IDeviceMaintenanceService maintenanceService,
    IAppManagerService appManagerService,
    IFleetExecutionService fleetExecutionService,
    CliConfirmationService confirmationService,
    TextWriter stdout,
    TextWriter stderr,
    IRepairCenterService? repairCenterService = null,
    IRootAccessService? rootAccessService = null,
    ISamsungOdinService? samsungOdinService = null,
    IBootPatchStagingService? bootPatchStagingService = null,
    IBackupService? backupService = null,
    IFileManagerService? fileManagerService = null,
    ITransferQueueService? transferQueueService = null,
    ICompanionSessionService? companionSessionService = null,
    IFastbootBatchService? fastbootBatchService = null,
    IRecoveryCenterService? recoveryCenterService = null,
    IUnlockCenterService? unlockCenterService = null,
    ISettingsService? settingsService = null,
    IPimSyncService? pimSyncService = null,
    ILiveLogBuffer? liveLogBuffer = null,
    IWorkstationPresetService? presetService = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public async Task<int> ExecuteAsync(string[] args, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);

        if (args.Length == 0 || IsHelpFlag(args[0]))
        {
            PrintHelp();
            return 0;
        }

        var verb = args[0].Trim().ToLowerInvariant();
        var rest = args.Skip(1).ToArray();
        var yes = HasFlag(rest, "--yes", "-y");
        var confirmDestructive = HasFlag(rest, "--confirm-destructive");
        confirmationService.AutoApproveMutations = yes;
        confirmationService.AllowDestructiveCritical = confirmDestructive;

        return verb switch
        {
            "devices" => await RunDevicesAsync(rest, cancellationToken).ConfigureAwait(false),
            "info" => await RunInfoAsync(rest, cancellationToken).ConfigureAwait(false),
            "health" => await RunHealthAsync(rest, cancellationToken).ConfigureAwait(false),
            "packages" => await RunPackagesAsync(rest, cancellationToken).ConfigureAwait(false),
            "packages-export" => await RunPackagesExportAsync(rest, yes, cancellationToken).ConfigureAwait(false),
            "packages-batch" => await RunPackagesBatchAsync(rest, yes, HasFlag(rest, "--json"), cancellationToken).ConfigureAwait(false),
            "forward" => await RunForwardListAsync(rest, cancellationToken).ConfigureAwait(false),
            "meminfo" => await RunMeminfoAsync(rest, cancellationToken).ConfigureAwait(false),
            "screenshot" => await RunScreenshotAsync(rest, cancellationToken).ConfigureAwait(false),
            "bugreport" => await RunBugreportAsync(rest, cancellationToken).ConfigureAwait(false),
            "install" => await RunInstallAsync(rest, yes, cancellationToken).ConfigureAwait(false),
            "fleet-run" => await RunFleetAsync(rest, yes, cancellationToken).ConfigureAwait(false),
            "recovery" => await RunRecoveryAsync(rest, yes, confirmDestructive, cancellationToken).ConfigureAwait(false),
            "unlock" => await RunUnlockAsync(rest, yes, confirmDestructive, cancellationToken).ConfigureAwait(false),
            "logs" => await RunLogsAsync(rest, cancellationToken).ConfigureAwait(false),
            "settings" => await RunSettingsAsync(rest, yes, cancellationToken).ConfigureAwait(false),
            "pim" => await RunPimAsync(rest, yes, cancellationToken).ConfigureAwait(false),
            "wireless" => await RunWirelessAsync(rest, yes, cancellationToken).ConfigureAwait(false),
            "preset" => await RunPresetAsync(rest, yes, cancellationToken).ConfigureAwait(false),
            "files" => await RunFilesAsync(rest, yes, cancellationToken).ConfigureAwait(false),
            "backup" => await RunBackupAsync(rest, yes, cancellationToken).ConfigureAwait(false),
            "payload" => await RunPayloadAsync(rest, yes, cancellationToken).ConfigureAwait(false),
            "companion" => await RunCompanionAsync(rest, yes, cancellationToken).ConfigureAwait(false),
            "fastboot-layout" => await RunFastbootLayoutAsync(rest, HasFlag(rest, "--json"), cancellationToken).ConfigureAwait(false),
            "fastboot-batch" => await RunFastbootBatchAsync(rest, yes, confirmDestructive, HasFlag(rest, "--json"), cancellationToken).ConfigureAwait(false),
            "firmware-hash" => await RunFirmwareHashAsync(rest, HasFlag(rest, "--json"), cancellationToken).ConfigureAwait(false),
            "firmware-avb" => await RunFirmwareAvbAsync(rest, HasFlag(rest, "--json"), cancellationToken).ConfigureAwait(false),
            "profile" => await RunProfileAppAsync(rest, HasFlag(rest, "--json"), cancellationToken).ConfigureAwait(false),
            "perfetto" => await RunPerfettoTraceAsync(rest, HasFlag(rest, "--json"), cancellationToken).ConfigureAwait(false),
            "ui-dump" => await RunUiDumpAsync(rest, HasFlag(rest, "--json"), cancellationToken).ConfigureAwait(false),
            "ui-tap" => await RunUiTapAsync(rest, yes, HasFlag(rest, "--json"), cancellationToken).ConfigureAwait(false),
            "deep-link" => await RunDeepLinkAsync(rest, yes, HasFlag(rest, "--json"), cancellationToken).ConfigureAwait(false),
            "root" => await RunRootAsync(rest, yes, confirmDestructive, cancellationToken).ConfigureAwait(false),
            "odin" => await RunOdinAsync(rest, yes, confirmDestructive, cancellationToken).ConfigureAwait(false),
            _ => await UnknownVerbAsync(verb, HasFlag(rest, "--json")).ConfigureAwait(false),
        };
    }

    private async Task<int> RunPackagesExportAsync(string[] args, bool yes, CancellationToken cancellationToken)
    {
        var jsonMode = HasFlag(args, "--json");
        var serial = GetOptionValue(args, "--serial", "-s");
        var outDir = GetOptionValue(args, "--out", "-o");
        var packages = GetAllOptionValues(args, "--package", "-p");
        if (string.IsNullOrWhiteSpace(serial) || string.IsNullOrWhiteSpace(outDir) || packages.Count == 0)
        {
            return await EmitCommandErrorAsync(jsonMode, "packages-export", "InvalidUsage", "--serial, --out <DIR>, and at least one --package <PKG> are required.", 2, "Usage: droidforge-cli packages-export --serial <SERIAL> --out <DIR> --package <PKG> [--package <PKG2>...] --yes [--json]", serial).ConfigureAwait(false);
        }

        if (!yes)
        {
            return await EmitCommandErrorAsync(jsonMode, "packages-export", "ConfirmationRequired", "Batch APK export in CLI mode requires '--yes'.", 2, "Re-run 'packages-export' with '--yes' to authorize.", serial).ConfigureAwait(false);
        }

        if (!LocalDestinationGuard.TryValidateRootDirectory(outDir, out var safeOutDir, out var dirErr))
        {
            return await EmitCommandErrorAsync(jsonMode, "packages-export", nameof(ErrorCode.ValidationFailed), dirErr ?? "Invalid destination directory.", 2, dirErr ?? "Invalid destination directory.", serial).ConfigureAwait(false);
        }

        Directory.CreateDirectory(safeOutDir);
        await toolRegistry.DetectAsync(cancellationToken).ConfigureAwait(false);
        _ = await deviceRegistry.RefreshAsync(cancellationToken).ConfigureAwait(false);

        var listRes = await appManagerService.ListPackagesAsync(serial, cancellationToken).ConfigureAwait(false);
        if (!listRes.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "packages-export", listRes.Error.Code.ToString(), listRes.Error.Message, MapResultExitCode(listRes.Error.Code), $"Error: {listRes.Error.Message}", serial).ConfigureAwait(false);
        }

        var wanted = new HashSet<string>(packages, StringComparer.Ordinal);
        var matched = listRes.Value.Where(p => wanted.Contains(p.PackageName.Value)).ToList();
        var results = new List<object>();
        var failures = 0;

        foreach (var pkg in matched)
        {
            var (_, expRes) = await appManagerService.ExportApkAsync(serial, pkg, safeOutDir, cancellationToken).ConfigureAwait(false);
            if (expRes.IsSuccess)
            {
                results.Add(new { Package = pkg.PackageName.Value, ExportedPath = expRes.Value, Success = true });
            }
            else
            {
                failures++;
                results.Add(new { Package = pkg.PackageName.Value, Error = expRes.Error.Message, Success = false });
            }
        }

        if (matched.Count == 0)
        {
            return await EmitCommandErrorAsync(jsonMode, "packages-export", nameof(ErrorCode.ValidationFailed), "None of the requested package names were found on device.", 4, "No matching packages found.", serial).ConfigureAwait(false);
        }

        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(new { Serial = serial, Requested = packages.Count, Matched = matched.Count, Failures = failures, Exports = results }, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync($"Batch exported {matched.Count - failures}/{matched.Count} package(s) -> {safeOutDir}").ConfigureAwait(false);
        }

        return failures == 0 ? 0 : 4;
    }

    private async Task<int> RunDevicesAsync(string[] args, CancellationToken cancellationToken)
    {
        var jsonMode = HasFlag(args, "--json");
        await toolRegistry.DetectAsync(cancellationToken).ConfigureAwait(false);
        var refreshRes = await deviceRegistry.RefreshAsync(cancellationToken).ConfigureAwait(false);
        if (!refreshRes.IsSuccess && deviceRegistry.Devices.Count == 0)
        {
            return await EmitCommandErrorAsync(
                jsonMode,
                command: "devices",
                code: refreshRes.Error.Code.ToString(),
                message: refreshRes.Error.Message,
                exitCode: 3,
                plainTextMessage: $"Error: {refreshRes.Error.Message}").ConfigureAwait(false);
        }

        var devices = deviceRegistry.Devices;
        if (jsonMode)
        {
            var payload = devices.Select(d => new
            {
                d.Serial,
                d.DisplayName,
                Engine = d.Engine.ToString(),
                Status = d.Status.ToString(),
                Mode = d.Mode.ToString(),
                ConnectionType = d.ConnectionType.ToString(),
                AndroidVersion = d.Info?.AndroidVersion,
                SdkLevel = d.Info?.SdkLevel,
                Manufacturer = d.Info?.Manufacturer,
                Model = d.Info?.Model,
            });
            await stdout.WriteLineAsync(JsonSerializer.Serialize(payload, JsonOptions)).ConfigureAwait(false);
            return 0;
        }

        if (devices.Count == 0)
        {
            await stdout.WriteLineAsync("No Android devices detected.").ConfigureAwait(false);
            return 0;
        }

        foreach (var d in devices)
        {
            await stdout.WriteLineAsync($"{d.Serial}\t{d.Engine}\t{d.Status}\t{d.Mode}\t{d.DisplayName}").ConfigureAwait(false);
        }

        return 0;
    }

    private async Task<int> RunInfoAsync(string[] args, CancellationToken cancellationToken)
    {
        var serial = GetOptionValue(args, "--serial", "-s");
        var jsonMode = HasFlag(args, "--json");
        if (string.IsNullOrWhiteSpace(serial))
        {
            return await EmitCommandErrorAsync(
                jsonMode,
                command: "info",
                code: "InvalidUsage",
                message: "Missing required '--serial' argument.",
                exitCode: 2,
                plainTextMessage: "Usage: droidforge-cli info --serial <SERIAL> [--json]").ConfigureAwait(false);
        }

        await toolRegistry.DetectAsync(cancellationToken).ConfigureAwait(false);
        _ = await deviceRegistry.RefreshAsync(cancellationToken).ConfigureAwait(false);
        var device = deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, serial, StringComparison.Ordinal));
        if (device is null)
        {
            return await EmitCommandErrorAsync(
                jsonMode,
                command: "info",
                code: nameof(ErrorCode.DeviceNotFound),
                message: $"Device '{serial}' was not found or is offline.",
                exitCode: 3,
                plainTextMessage: $"Device '{serial}' was not found or is offline.",
                serial: serial).ConfigureAwait(false);
        }

        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(new
            {
                device.Serial,
                device.DisplayName,
                Engine = device.Engine.ToString(),
                Status = device.Status.ToString(),
                Mode = device.Mode.ToString(),
                IdentityDigest = DeviceIdentityHasher.Compute(device),
                device.Info?.Manufacturer,
                device.Info?.Model,
                device.Info?.AndroidVersion,
                device.Info?.SdkLevel,
                device.Info?.SecurityPatch,
                LockState = device.Info?.LockState.ToString(),
                device.Info?.ActiveSlot,
                BatteryPercent = device.Info?.Battery?.Percent,
            }, JsonOptions)).ConfigureAwait(false);
            return 0;
        }

        await stdout.WriteLineAsync($"Device:   {device.DisplayName} ({device.Serial})").ConfigureAwait(false);
        await stdout.WriteLineAsync($"Engine:   {device.Engine} / {device.Status} / {device.Mode}").ConfigureAwait(false);
        if (device.Info is { } info)
        {
            await stdout.WriteLineAsync($"Android:  {info.AndroidVersion ?? "N/A"} (SDK {info.SdkLevel?.ToString() ?? "N/A"}, Patch {info.SecurityPatch ?? "N/A"})").ConfigureAwait(false);
            await stdout.WriteLineAsync($"Security: Bootloader={info.LockState}, Slot={info.ActiveSlot ?? "N/A"}").ConfigureAwait(false);
        }

        return 0;
    }

    private async Task<int> RunHealthAsync(string[] args, CancellationToken cancellationToken)
    {
        var jsonMode = HasFlag(args, "--json");
        await toolRegistry.DetectAsync(cancellationToken).ConfigureAwait(false);
        _ = await deviceRegistry.RefreshAsync(cancellationToken).ConfigureAwait(false);

        var conn = deviceRegistry.ConnectionState;
        var diagnostics = diagnosticsService.Evaluate(conn, deviceRegistry.Devices, maskSerials: false);

        if (jsonMode)
        {
            var payload = new
            {
                Adb = new { conn.AdbTool.IsAvailable, Status = conn.AdbTool.Status.ToString(), conn.AdbTool.Version, conn.AdbTool.Path },
                Fastboot = new { conn.FastbootTool.IsAvailable, Status = conn.FastbootTool.Status.ToString(), conn.FastbootTool.Version, conn.FastbootTool.Path },
                Scrcpy = new { conn.ScrcpyTool.IsAvailable, Status = conn.ScrcpyTool.Status.ToString(), conn.ScrcpyTool.Version, conn.ScrcpyTool.Path },
                conn.IsUsbMonitorActive,
                conn.UsbMonitorDescription,
                conn.IsDaemonTrackingActive,
                conn.TotalConnectedDevices,
                conn.AuthorizedDevices,
                Diagnostics = diagnostics.Select(d => new { Severity = d.Severity.ToString(), d.Title, d.Summary, d.Remediation }),
            };
            await stdout.WriteLineAsync(JsonSerializer.Serialize(payload, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync($"ADB:      {(conn.AdbTool.IsAvailable ? conn.AdbTool.Version ?? "Available" : conn.AdbTool.Status.ToString())}").ConfigureAwait(false);
            await stdout.WriteLineAsync($"Fastboot: {(conn.FastbootTool.IsAvailable ? conn.FastbootTool.Version ?? "Available" : conn.FastbootTool.Status.ToString())}").ConfigureAwait(false);
            await stdout.WriteLineAsync($"USB Mon:  {conn.UsbMonitorDescription}").ConfigureAwait(false);
            await stdout.WriteLineAsync($"Daemon:   {conn.DaemonTrackingDescription}").ConfigureAwait(false);
            await stdout.WriteLineAsync($"Devices:  {conn.AuthorizedDevices}/{conn.TotalConnectedDevices} authorized").ConfigureAwait(false);
        }

        return conn.AdbTool.IsAvailable ? 0 : 3;
    }

    private async Task<int> RunPackagesAsync(string[] args, CancellationToken cancellationToken)
    {
        var serial = GetOptionValue(args, "--serial", "-s");
        var scopeRaw = GetOptionValue(args, "--scope");
        var jsonMode = HasFlag(args, "--json");
        if (string.IsNullOrWhiteSpace(serial))
        {
            return await EmitCommandErrorAsync(
                jsonMode,
                command: "packages",
                code: "InvalidUsage",
                message: "Missing required '--serial' argument.",
                exitCode: 2,
                plainTextMessage: "Usage: droidforge-cli packages --serial <SERIAL> [--scope user|system|disabled|archived|all] [--json]").ConfigureAwait(false);
        }

        var scope = PackageListScope.All;
        if (!string.IsNullOrWhiteSpace(scopeRaw) && !Enum.TryParse<PackageListScope>(scopeRaw.Trim(), ignoreCase: true, out scope))
        {
            return await EmitCommandErrorAsync(
                jsonMode,
                command: "packages",
                code: "InvalidUsage",
                message: $"Invalid '--scope' value '{scopeRaw}'. Expected user, system, disabled, archived, or all.",
                exitCode: 2,
                plainTextMessage: $"Invalid '--scope' value '{scopeRaw}'. Expected user, system, disabled, archived, or all.",
                serial: serial).ConfigureAwait(false);
        }

        await toolRegistry.DetectAsync(cancellationToken).ConfigureAwait(false);
        _ = await deviceRegistry.RefreshAsync(cancellationToken).ConfigureAwait(false);

        var res = await appManagerService.ListPackagesAsync(serial, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            var exitCode = res.Error.Code is ErrorCode.DeviceNotFound or ErrorCode.DeviceOffline or ErrorCode.ToolNotFound ? 3 : 4;
            return await EmitCommandErrorAsync(
                jsonMode,
                command: "packages",
                code: res.Error.Code.ToString(),
                message: res.Error.Message,
                exitCode: exitCode,
                plainTextMessage: $"Error: {res.Error.Message}",
                serial: serial).ConfigureAwait(false);
        }

        var filtered = res.Value
            .Where(p => scope switch
            {
                PackageListScope.User => !p.IsSystemApp,
                PackageListScope.System => p.IsSystemApp,
                PackageListScope.Disabled => p.IsDisabled,
                PackageListScope.Archived => p.IsArchived,
                _ => true,
            })
            .OrderBy(p => p.PackageName.Value, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (jsonMode)
        {
            var payload = new
            {
                Command = "packages",
                Serial = serial,
                Scope = scope.ToString(),
                Count = filtered.Length,
                Packages = filtered.Select(p => new
                {
                    PackageName = p.PackageName.Value,
                    p.IsSystemApp,
                    p.IsDisabled,
                    p.IsArchived,
                    p.IsSleeping,
                    p.InstallerPackage,
                    p.BaseApkPath,
                }),
            };
            await stdout.WriteLineAsync(JsonSerializer.Serialize(payload, JsonOptions)).ConfigureAwait(false);
            return 0;
        }

        if (filtered.Length == 0)
        {
            await stdout.WriteLineAsync($"No packages matched scope '{scope}'.").ConfigureAwait(false);
            return 0;
        }

        foreach (var p in filtered)
        {
            var kind = p.IsSystemApp ? "system" : "user";
            var state = p.IsArchived ? "archived" : (p.IsDisabled ? "disabled" : (p.IsSleeping ? "sleeping" : "enabled"));
            await stdout.WriteLineAsync($"{p.PackageName.Value}\t{kind}\t{state}\t{p.InstallerPackage ?? "-"}").ConfigureAwait(false);
        }

        return 0;
    }

    private async Task<int> RunForwardListAsync(string[] args, CancellationToken cancellationToken)
    {
        var serial = GetOptionValue(args, "--serial", "-s");
        var jsonMode = HasFlag(args, "--json");
        if (string.IsNullOrWhiteSpace(serial))
        {
            return await EmitCommandErrorAsync(
                jsonMode,
                command: "forward",
                code: "InvalidUsage",
                message: "Missing required '--serial' argument.",
                exitCode: 2,
                plainTextMessage: "Usage: droidforge-cli forward --serial <SERIAL> [--json]").ConfigureAwait(false);
        }

        await toolRegistry.DetectAsync(cancellationToken).ConfigureAwait(false);
        _ = await deviceRegistry.RefreshAsync(cancellationToken).ConfigureAwait(false);

        var res = await maintenanceService.ListPortForwardsAsync(serial, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            var exitCode = res.Error.Code is ErrorCode.DeviceNotFound or ErrorCode.DeviceOffline or ErrorCode.ToolNotFound ? 3 : 4;
            return await EmitCommandErrorAsync(
                jsonMode,
                command: "forward",
                code: res.Error.Code.ToString(),
                message: res.Error.Message,
                exitCode: exitCode,
                plainTextMessage: $"Error: {res.Error.Message}",
                serial: serial).ConfigureAwait(false);
        }

        var rules = res.Value;
        if (jsonMode)
        {
            var payload = new
            {
                Command = "forward",
                Serial = serial,
                Count = rules.Count,
                Rules = rules.Select(r => new
                {
                    Direction = r.Direction.ToString(),
                    r.HostPort,
                    r.DevicePort,
                    r.RawLocalSpec,
                    r.RawRemoteSpec,
                    r.MappingSummary,
                }),
            };
            await stdout.WriteLineAsync(JsonSerializer.Serialize(payload, JsonOptions)).ConfigureAwait(false);
            return 0;
        }

        if (rules.Count == 0)
        {
            await stdout.WriteLineAsync("No active ADB forward or reverse tunnels.").ConfigureAwait(false);
            return 0;
        }

        foreach (var r in rules)
        {
            await stdout.WriteLineAsync($"{r.DirectionLabel}\t{r.MappingSummary}").ConfigureAwait(false);
        }

        return 0;
    }

    private async Task<int> RunMeminfoAsync(string[] args, CancellationToken cancellationToken)
    {
        var serial = GetOptionValue(args, "--serial", "-s");
        var jsonMode = HasFlag(args, "--json");
        if (string.IsNullOrWhiteSpace(serial))
        {
            return await EmitCommandErrorAsync(
                jsonMode,
                command: "meminfo",
                code: "InvalidUsage",
                message: "Missing required '--serial' argument.",
                exitCode: 2,
                plainTextMessage: "Usage: droidforge-cli meminfo --serial <SERIAL> [--json]").ConfigureAwait(false);
        }

        if (repairCenterService is null)
        {
            return await EmitCommandErrorAsync(
                jsonMode,
                command: "meminfo",
                code: nameof(ErrorCode.CommandFailed),
                message: "Memory diagnostics service is unavailable.",
                exitCode: 4,
                plainTextMessage: "Error: Memory diagnostics service is unavailable.",
                serial: serial).ConfigureAwait(false);
        }

        await toolRegistry.DetectAsync(cancellationToken).ConfigureAwait(false);
        _ = await deviceRegistry.RefreshAsync(cancellationToken).ConfigureAwait(false);

        var res = await repairCenterService.GetMemoryDiagnosticsAsync(serial, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            var exitCode = res.Error.Code is ErrorCode.DeviceNotFound or ErrorCode.DeviceOffline or ErrorCode.ToolNotFound ? 3 : 4;
            return await EmitCommandErrorAsync(
                jsonMode,
                command: "meminfo",
                code: res.Error.Code.ToString(),
                message: res.Error.Message,
                exitCode: exitCode,
                plainTextMessage: $"Error: {res.Error.Message}",
                serial: serial).ConfigureAwait(false);
        }

        var mem = res.Value;
        if (jsonMode)
        {
            var payload = new
            {
                Command = "meminfo",
                Serial = serial,
                mem.TotalRamKilobytes,
                mem.FreeRamKilobytes,
                mem.UsedPssKilobytes,
                mem.OverviewSummary,
                TopProcesses = mem.TopProcesses.Select(p => new
                {
                    p.ProcessName,
                    p.TotalPssKilobytes,
                    p.PssDisplay,
                }),
            };
            await stdout.WriteLineAsync(JsonSerializer.Serialize(payload, JsonOptions)).ConfigureAwait(false);
            return 0;
        }

        await stdout.WriteLineAsync(mem.OverviewSummary).ConfigureAwait(false);
        foreach (var proc in mem.TopProcesses)
        {
            await stdout.WriteLineAsync($"  {proc.PssDisplay,10}  {proc.ProcessName}").ConfigureAwait(false);
        }

        return 0;
    }

    private async Task<int> RunScreenshotAsync(string[] args, CancellationToken cancellationToken)
    {
        var serial = GetOptionValue(args, "--serial", "-s");
        var outPath = GetOptionValue(args, "--out", "-o");
        var jsonMode = HasFlag(args, "--json");
        if (string.IsNullOrWhiteSpace(serial) || string.IsNullOrWhiteSpace(outPath))
        {
            return await EmitCommandErrorAsync(
                jsonMode,
                command: "screenshot",
                code: "InvalidUsage",
                message: "Missing required '--serial' or '--out' argument.",
                exitCode: 2,
                plainTextMessage: "Usage: droidforge-cli screenshot --serial <SERIAL> --out <PATH.png> [--json]",
                serial: serial).ConfigureAwait(false);
        }

        if (!TryValidateHostOutputPath(outPath, out var validatedOutPath, out var pathError))
        {
            return await EmitCommandErrorAsync(
                jsonMode,
                command: "screenshot",
                code: nameof(ErrorCode.ValidationFailed),
                message: pathError ?? "Invalid screenshot output path.",
                exitCode: 2,
                plainTextMessage: $"Error: {pathError}",
                serial: serial).ConfigureAwait(false);
        }

        await toolRegistry.DetectAsync(cancellationToken).ConfigureAwait(false);
        _ = await deviceRegistry.RefreshAsync(cancellationToken).ConfigureAwait(false);
        var (_, outcome) = await maintenanceService.CaptureScreenshotAsync(serial, validatedOutPath, cancellationToken).ConfigureAwait(false);
        if (!outcome.IsSuccess)
        {
            var exitCode = outcome.Error.Code is ErrorCode.DeviceNotFound or ErrorCode.DeviceOffline or ErrorCode.ToolNotFound ? 3 : 4;
            return await EmitCommandErrorAsync(
                jsonMode,
                command: "screenshot",
                code: outcome.Error.Code.ToString(),
                message: outcome.Error.Message,
                exitCode: exitCode,
                plainTextMessage: $"Error: {outcome.Error.Message}",
                serial: serial).ConfigureAwait(false);
        }

        if (jsonMode)
        {
            var payload = new
            {
                Command = "screenshot",
                Serial = serial,
                OutputPath = outcome.Value,
                SizeBytes = File.Exists(outcome.Value) ? new FileInfo(outcome.Value).Length : (long?)null,
            };
            await stdout.WriteLineAsync(JsonSerializer.Serialize(payload, JsonOptions)).ConfigureAwait(false);
            return 0;
        }

        await stdout.WriteLineAsync(outcome.Value).ConfigureAwait(false);
        return 0;
    }

    private async Task<int> RunBugreportAsync(string[] args, CancellationToken cancellationToken)
    {
        var serial = GetOptionValue(args, "--serial", "-s");
        var outPath = GetOptionValue(args, "--out", "-o");
        var jsonMode = HasFlag(args, "--json");
        if (string.IsNullOrWhiteSpace(serial) || string.IsNullOrWhiteSpace(outPath))
        {
            return await EmitCommandErrorAsync(
                jsonMode,
                command: "bugreport",
                code: "InvalidUsage",
                message: "Missing required '--serial' or '--out' argument.",
                exitCode: 2,
                plainTextMessage: "Usage: droidforge-cli bugreport --serial <SERIAL> --out <PATH.zip> [--yes] [--json]",
                serial: serial).ConfigureAwait(false);
        }

        if (!TryValidateHostOutputPath(outPath, out var validatedOutPath, out var pathError))
        {
            return await EmitCommandErrorAsync(
                jsonMode,
                command: "bugreport",
                code: nameof(ErrorCode.ValidationFailed),
                message: pathError ?? "Invalid bugreport output path.",
                exitCode: 2,
                plainTextMessage: $"Error: {pathError}",
                serial: serial).ConfigureAwait(false);
        }

        await toolRegistry.DetectAsync(cancellationToken).ConfigureAwait(false);
        _ = await deviceRegistry.RefreshAsync(cancellationToken).ConfigureAwait(false);
        var (_, outcome) = await maintenanceService.CaptureBugreportAsync(serial, validatedOutPath, cancellationToken).ConfigureAwait(false);
        if (!outcome.IsSuccess)
        {
            var exitCode = outcome.Error.Code is ErrorCode.DeviceNotFound or ErrorCode.DeviceOffline or ErrorCode.ToolNotFound ? 3 : 4;
            return await EmitCommandErrorAsync(
                jsonMode,
                command: "bugreport",
                code: outcome.Error.Code.ToString(),
                message: outcome.Error.Message,
                exitCode: exitCode,
                plainTextMessage: $"Error: {outcome.Error.Message}",
                serial: serial).ConfigureAwait(false);
        }

        if (jsonMode)
        {
            var payload = new
            {
                Command = "bugreport",
                Serial = serial,
                OutputPath = outcome.Value,
                SizeBytes = File.Exists(outcome.Value) ? new FileInfo(outcome.Value).Length : (long?)null,
            };
            await stdout.WriteLineAsync(JsonSerializer.Serialize(payload, JsonOptions)).ConfigureAwait(false);
            return 0;
        }

        await stdout.WriteLineAsync(outcome.Value).ConfigureAwait(false);
        return 0;
    }

    private async Task<int> RunInstallAsync(string[] args, bool yes, CancellationToken cancellationToken)
    {
        var serial = GetOptionValue(args, "--serial", "-s");
        var apkPaths = GetAllOptionValues(args, "--apk", "-a");
        var jsonMode = HasFlag(args, "--json");
        if (string.IsNullOrWhiteSpace(serial) || apkPaths.Count == 0)
        {
            return await EmitCommandErrorAsync(
                jsonMode,
                command: "install",
                code: "InvalidUsage",
                message: "Missing required '--serial' or '--apk' argument.",
                exitCode: 2,
                plainTextMessage: "Usage: droidforge-cli install --serial <SERIAL> --apk <PATH.apk> [--apk ...] [--replace] [--grant] [--yes] [--json]",
                serial: serial).ConfigureAwait(false);
        }

        if (!yes)
        {
            return await EmitCommandErrorAsync(
                jsonMode,
                command: "install",
                code: "ConfirmationRequired",
                message: "Installing APKs in CLI mode requires '--yes'.",
                exitCode: 2,
                plainTextMessage: "Refused 'install': re-run with '--yes' to authorize APK installation.",
                serial: serial).ConfigureAwait(false);
        }

        string[] fullPaths;
        try
        {
            fullPaths = apkPaths.Select(Path.GetFullPath).ToArray();
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return await EmitCommandErrorAsync(
                jsonMode,
                command: "install",
                code: nameof(ErrorCode.ValidationFailed),
                message: $"Invalid APK file path: {ex.Message}",
                exitCode: 2,
                plainTextMessage: $"Error: Invalid APK file path: {ex.Message}",
                serial: serial).ConfigureAwait(false);
        }

        await toolRegistry.DetectAsync(cancellationToken).ConfigureAwait(false);
        _ = await deviceRegistry.RefreshAsync(cancellationToken).ConfigureAwait(false);

        var options = new ApkInstallOptions
        {
            ReplaceExisting = HasFlag(args, "--replace", "-r"),
            GrantRuntimePermissions = HasFlag(args, "--grant", "-g"),
        };

        var (_, outcome) = await appManagerService.InstallApksAsync(serial, fullPaths, options, cancellationToken).ConfigureAwait(false);
        if (!outcome.IsSuccess)
        {
            var exitCode = outcome.Error.Code is ErrorCode.DeviceNotFound or ErrorCode.DeviceOffline or ErrorCode.ToolNotFound ? 3 : 4;
            return await EmitCommandErrorAsync(
                jsonMode,
                command: "install",
                code: outcome.Error.Code.ToString(),
                message: outcome.Error.Message,
                exitCode: exitCode,
                plainTextMessage: $"Error: {outcome.Error.Message}",
                serial: serial).ConfigureAwait(false);
        }

        if (jsonMode)
        {
            var payload = new
            {
                Command = "install",
                Serial = serial,
                ApkPaths = fullPaths,
                options.ReplaceExisting,
                options.GrantRuntimePermissions,
                Summary = outcome.Value,
            };
            await stdout.WriteLineAsync(JsonSerializer.Serialize(payload, JsonOptions)).ConfigureAwait(false);
            return 0;
        }

        await stdout.WriteLineAsync(outcome.Value).ConfigureAwait(false);
        return 0;
    }

    private async Task<int> RunFleetAsync(string[] args, bool yes, CancellationToken cancellationToken)
    {
        var profilePath = GetOptionValue(args, "--profile", "-p");
        var outPath = GetOptionValue(args, "--out", "-o");
        var maskSerials = HasFlag(args, "--mask-serials");
        var jsonMode = HasFlag(args, "--json");
        if (string.IsNullOrWhiteSpace(profilePath))
        {
            return await EmitCommandErrorAsync(
                jsonMode,
                command: "fleet-run",
                code: "InvalidUsage",
                message: "Missing required '--profile' argument.",
                exitCode: 2,
                plainTextMessage: "Usage: droidforge-cli fleet-run --profile <PROFILE.json> [--out <REPORT.json>] [--mask-serials] [--json] --yes").ConfigureAwait(false);
        }

        if (!yes)
        {
            return await EmitCommandErrorAsync(
                jsonMode,
                command: "fleet-run",
                code: "ConfirmationRequired",
                message: "Refused: 'fleet-run' modifies connected devices. Re-run with '--yes' after reviewing the profile.",
                exitCode: 2,
                plainTextMessage: "Refused: 'fleet-run' modifies connected devices. Re-run with '--yes' after reviewing the profile.").ConfigureAwait(false);
        }

        string fullProfilePath;
        try
        {
            fullProfilePath = Path.GetFullPath(profilePath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return await EmitCommandErrorAsync(
                jsonMode,
                command: "fleet-run",
                code: nameof(ErrorCode.ValidationFailed),
                message: $"Invalid profile path: {ex.Message}",
                exitCode: 2,
                plainTextMessage: $"Error: Invalid profile path: {ex.Message}").ConfigureAwait(false);
        }

        if (!File.Exists(fullProfilePath))
        {
            return await EmitCommandErrorAsync(
                jsonMode,
                command: "fleet-run",
                code: "ProfileNotFound",
                message: $"Profile file not found: {fullProfilePath}",
                exitCode: 2,
                plainTextMessage: $"Profile file not found: {fullProfilePath}").ConfigureAwait(false);
        }

        string json;
        try
        {
            json = await File.ReadAllTextAsync(fullProfilePath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return await EmitCommandErrorAsync(
                jsonMode,
                command: "fleet-run",
                code: nameof(ErrorCode.StorageError),
                message: $"Failed to read profile file: {ex.Message}",
                exitCode: 2,
                plainTextMessage: $"Failed to read profile file: {ex.Message}").ConfigureAwait(false);
        }

        var parsed = DeviceProfileSerializer.ParseAndValidate(json);
        if (!parsed.IsSuccess)
        {
            return await EmitCommandErrorAsync(
                jsonMode,
                command: "fleet-run",
                code: parsed.Error.Code.ToString(),
                message: $"Invalid profile: {parsed.Error.Message}",
                exitCode: 2,
                plainTextMessage: $"Invalid profile: {parsed.Error.Message}").ConfigureAwait(false);
        }

        await toolRegistry.DetectAsync(cancellationToken).ConfigureAwait(false);
        _ = await deviceRegistry.RefreshAsync(cancellationToken).ConfigureAwait(false);
        var targets = deviceRegistry.Devices
            .Where(d => d.Engine == DeviceEngine.Adb && d.Status == DeviceStatus.Online && d.Mode == DeviceMode.System)
            .ToArray();
        if (targets.Length == 0)
        {
            return await EmitCommandErrorAsync(
                jsonMode,
                command: "fleet-run",
                code: nameof(ErrorCode.DeviceNotFound),
                message: "No online ADB (System mode) devices are connected.",
                exitCode: 3,
                plainTextMessage: "No online ADB (System mode) devices are connected.").ConfigureAwait(false);
        }

        var res = await fleetExecutionService.ExecuteProfileAsync(parsed.Value, targets, maskSerials, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            return await EmitCommandErrorAsync(
                jsonMode,
                command: "fleet-run",
                code: res.Error.Code.ToString(),
                message: res.Error.Message,
                exitCode: 4,
                plainTextMessage: $"Error: {res.Error.Message}").ConfigureAwait(false);
        }

        var reportJson = fleetExecutionService.ExportReportJson(res.Value);
        if (!string.IsNullOrWhiteSpace(outPath))
        {
            if (!TryValidateHostOutputPath(outPath, out var validatedOutPath, out var pathError))
            {
                return await EmitCommandErrorAsync(
                    jsonMode,
                    command: "fleet-run",
                    code: nameof(ErrorCode.ValidationFailed),
                    message: pathError ?? "Invalid fleet report output path.",
                    exitCode: 2,
                    plainTextMessage: $"Error: {pathError}").ConfigureAwait(false);
            }

            try
            {
                await AtomicFileWriter.WriteAllTextAsync(validatedOutPath, reportJson, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                return await EmitCommandErrorAsync(
                    jsonMode,
                    command: "fleet-run",
                    code: nameof(ErrorCode.StorageError),
                    message: $"Error writing fleet report: {ex.Message}",
                    exitCode: 4,
                    plainTextMessage: $"Error writing fleet report: {ex.Message}").ConfigureAwait(false);
            }
        }

        if (jsonMode)
        {
            await stdout.WriteLineAsync(reportJson).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync($"{res.Value.ProfileName}: {res.Value.SucceededDevices}/{res.Value.Devices.Count} device(s) succeeded, {res.Value.FailedOrBlockedDevices} failed/blocked.").ConfigureAwait(false);
        }

        return res.Value.FailedOrBlockedDevices == 0 ? 0 : 4;
    }

    private async Task<int> EmitCommandErrorAsync(
        bool jsonMode,
        string command,
        string code,
        string message,
        int exitCode,
        string plainTextMessage,
        string? serial = null)
    {
        if (jsonMode)
        {
            var (redactedMessage, _) = LogcatPrivacyRedactor.Redact(LogSanitizer.Sanitize(message));
            var payload = new
            {
                Error = new
                {
                    Code = code,
                    Message = redactedMessage,
                    Command = command,
                    ExitCode = exitCode,
                    Serial = serial,
                },
            };
            await stdout.WriteLineAsync(JsonSerializer.Serialize(payload, JsonOptions)).ConfigureAwait(false);
            return exitCode;
        }

        await stderr.WriteLineAsync(plainTextMessage).ConfigureAwait(false);
        return exitCode;
    }

    private Task<int> UnknownVerbAsync(string verb, bool jsonMode) =>
        EmitCommandErrorAsync(
            jsonMode,
            command: verb,
            code: "UnknownCommand",
            message: $"Unknown command '{verb}'. Run 'droidforge-cli --help' for usage.",
            exitCode: 2,
            plainTextMessage: $"Unknown command '{verb}'. Run 'droidforge-cli --help' for usage.");

    private static bool TryValidateHostOutputPath(string rawOutPath, out string validatedPath, out string? error)
    {
        validatedPath = string.Empty;
        try
        {
            var candidate = Path.GetFullPath(rawOutPath);
            var dir = Path.GetDirectoryName(candidate);
            var fileName = Path.GetFileName(candidate);
            if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrWhiteSpace(fileName))
            {
                error = "Output file path must include a directory and file name.";
                return false;
            }

            if (!LocalDestinationGuard.TryResolveContainedPath(dir, [fileName], out var resolved, out var resolveError)
                || string.IsNullOrWhiteSpace(resolved))
            {
                error = resolveError;
                return false;
            }

            if (!LocalDestinationGuard.TryEnsureNoReparsePointEscape(dir, resolved, out var reparseError))
            {
                error = reparseError;
                return false;
            }

            validatedPath = resolved;
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"Invalid output file path: {ex.Message}";
            return false;
        }
    }

    private void PrintHelp()
    {
        stdout.WriteLine("droidforge-cli — Headless automation CLI for DroidForge");
        stdout.WriteLine();
        stdout.WriteLine("Commands:");
        stdout.WriteLine("  devices [--json]                                  List connected ADB & Fastboot devices");
        stdout.WriteLine("  info --serial <SERIAL> [--json]                   Inspect device hardware, Android & security state");
        stdout.WriteLine("  health [--json]                                   Check ADB/Fastboot/scrcpy readiness & diagnostics");
        stdout.WriteLine("  packages --serial <SERIAL> [--scope <SCOPE>] [--json]      List installed packages (user/system/disabled/archived/all)");
        stdout.WriteLine("  packages-export --serial <SERIAL> --out <DIR> --package <PKG>... --yes [--json]  Batch export .apk/.apks bundles");
        stdout.WriteLine("  packages-batch <audit|enable|disable|rollback> [options] [--yes] [--json]       Batch App Manager operations");
        stdout.WriteLine("  forward --serial <SERIAL> [--json]                         List active ADB forward & reverse port rules");
        stdout.WriteLine("  meminfo --serial <SERIAL> [--json]                         Read device RAM & top process memory usage");
        stdout.WriteLine("  screenshot --serial <SERIAL> --out <PATH.png> [--json]     Capture lossless PNG screenshot");
        stdout.WriteLine("  bugreport --serial <SERIAL> --out <PATH.zip> [--json]      Capture full ADB diagnostic bugreport");
        stdout.WriteLine("  install --serial <SERIAL> --apk <PATH> [--replace] [--grant] [--yes] [--json]  Install APK or split APKs");
        stdout.WriteLine("  fleet-run --profile <JSON> [--out <JSON>] [--json] --yes   Apply validated DeviceProfile across connected fleet");
        stdout.WriteLine("  files <roots|ls|mkdir|get|put> [options]          Browse Android storage & transfer files (SHA-256 verified)");
        stdout.WriteLine("  backup <list|presets|create|verify|preview|restore> [options]  Manage SHA-256 verified device backups");
        stdout.WriteLine("  payload <inspect|extract> [options]               Inspect & extract pure-.NET AOSP payload.bin partitions (--base-dir for incremental)");
        stdout.WriteLine("  companion <telemetry|clipboard-get|clipboard-set> [options]    Query DFCP/1 telemetry & sync clipboard");
        stdout.WriteLine("  fastboot-layout --serial <SERIAL> [--json]                     Inspect Fastboot dynamic super & A/B slot layout");
        stdout.WriteLine("  fastboot-batch <inspect|run> [options] [--yes --confirm-destructive]  Inspect or execute allowlisted flash-all profiles");
        stdout.WriteLine("  firmware-hash --file <ARCHIVE> --checksum <HEX|FILE> [--json]  Verify firmware image against SHA-256/SHA-512");
        stdout.WriteLine("  firmware-avb --file <IMG> [--json]                             Inspect AVB0/AVBf vbmeta & rollback safety metadata");
        stdout.WriteLine("  profile --serial <SERIAL> --package <PKG> [--jank] [--json]   Profile app CPU/RAM/Net or frame-jank stats");
        stdout.WriteLine("  perfetto --serial <SERIAL> --out <PATH.pftrace> [--preset ui|cpu|startup|memory] [--duration 10] [--buffer-mb 16] [--json]");
        stdout.WriteLine("  ui-dump --serial <SERIAL> [--clickable-only] [--json]          Dump foreground Android UI Automator view hierarchy");
        stdout.WriteLine("  ui-tap --serial <SERIAL> --x <INT> --y <INT> --yes [--json]    Inject touchscreen tap at UI node center coordinates");
        stdout.WriteLine("  deep-link --serial <SERIAL> --uri <URI> [--package <PKG>] --yes [--json]  Launch validated ACTION_VIEW deep link");
        stdout.WriteLine("  root <probe|verify|security|modules|module-enable|module-disable|dump-boot|backup-app|restore-app|app-inspect|read-pref|sqlite-schema|ls|dmesg> [options] (--yes; restore-app adds --confirm-destructive)");
        stdout.WriteLine("  odin <info|detect|pit|inspect|validate|flash|wrap-boot> [options] (flash requires --yes --confirm-destructive)");
        stdout.WriteLine("  recovery <guides|validate|log|reboot|sideload> [options] (sideload requires --yes --confirm-destructive)");
        stdout.WriteLine("  unlock <guides|status|execute> [options] (execute requires --ack-wipe --yes --confirm-destructive)");
        stdout.WriteLine("  logs <logcat|app|crashes> [options]                            Capture privacy-redacted logcat, inspect app logs, or extract Crash/ANR events");
        stdout.WriteLine("  settings <show|set> [options] (--yes)                          Inspect or persist workstation preferences");
        stdout.WriteLine("  pim export --serial <SERIAL> --out <PATH.json> --yes [--json]  Export consent-gated Contacts, SMS & Call Logs");
        stdout.WriteLine("  wireless <mdns|pair|connect|disconnect> [options] (--yes)     Discover mDNS services, pair, connect or disconnect wireless ADB");
        stdout.WriteLine("  preset <export|import|apply> --file <PATH.json> [--serial <SERIAL>] [--yes] [--json]  Export or apply allowlisted workstation presets");
        stdout.WriteLine();
        stdout.WriteLine("Safety Tiers: Ordinary mutations require '--yes'. Critical operations with possible data loss require BOTH '--yes' and '--confirm-destructive'.");
    }

    private async Task<int?> EnsureCriticalDestructiveApprovalAsync(
        string command,
        bool yes,
        bool confirmDestructive,
        bool jsonMode,
        string? serial = null)
    {
        if (yes && confirmDestructive)
        {
            return null;
        }

        var message = !yes && !confirmDestructive
            ? $"Critical destructive operation '{command}' requires both '--yes' and '--confirm-destructive'."
            : !yes
                ? $"Critical destructive operation '{command}' also requires '--yes' alongside '--confirm-destructive'."
                : $"Critical destructive operation '{command}' requires '--confirm-destructive' in addition to '--yes' to acknowledge possible data loss.";

        return await EmitCommandErrorAsync(
            jsonMode,
            command,
            "ConfirmationRequired",
            message,
            2,
            $"Refused '{command}': re-run with BOTH '--yes' and '--confirm-destructive' to confirm possible data loss.",
            serial).ConfigureAwait(false);
    }

    private static int MapResultExitCode(ErrorCode code) => code switch
    {
        ErrorCode.DeviceNotFound or ErrorCode.DeviceOffline or ErrorCode.DeviceUnauthorized
            or ErrorCode.ToolNotFound or ErrorCode.ToolInvalid or ErrorCode.ToolStartFailed => 3,
        ErrorCode.InvalidArgument => 2,
        _ => 4,
    };

    private static bool IsHelpFlag(string arg) =>
        arg.Equals("--help", StringComparison.OrdinalIgnoreCase)
        || arg.Equals("-h", StringComparison.OrdinalIgnoreCase)
        || arg.Equals("help", StringComparison.OrdinalIgnoreCase);

    private static bool HasFlag(string[] args, params string[] names) =>
        args.Any(a => names.Any(n => a.Equals(n, StringComparison.OrdinalIgnoreCase)));

    private static string? GetOptionValue(string[] args, params string[] names)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (names.Any(n => args[i].Equals(n, StringComparison.OrdinalIgnoreCase)))
            {
                return args[i + 1];
            }
        }

        return null;
    }

    private static IReadOnlyList<string> GetAllOptionValues(string[] args, params string[] names)
    {
        var values = new List<string>();
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (names.Any(n => args[i].Equals(n, StringComparison.OrdinalIgnoreCase)))
            {
                values.Add(args[i + 1]);
            }
        }

        return values;
    }
}
