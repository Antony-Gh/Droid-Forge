using System.Text.Json;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using DroidForge.Infrastructure.Security;

namespace DroidForge.Cli;

public sealed partial class CliCommandDispatcher
{
    private async Task<int> RunRecoveryAsync(
        string[] args,
        bool yes,
        bool confirmDestructive,
        CancellationToken cancellationToken)
    {
        var jsonMode = HasFlag(args, "--json");
        var sub = args.FirstOrDefault(a => !a.StartsWith('-'))?.Trim().ToLowerInvariant();
        if (recoveryCenterService is null)
        {
            return await EmitCommandErrorAsync(jsonMode, "recovery", "ServiceUnavailable", "Recovery Center service is unavailable.", 4, "Recovery Center service is unavailable.").ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(sub))
        {
            return await EmitCommandErrorAsync(jsonMode, "recovery", "InvalidUsage", "Specify subcommand: guides | validate | log | reboot | sideload.", 2, "Usage: droidforge-cli recovery <guides|validate|log|reboot|sideload> [options]").ConfigureAwait(false);
        }

        switch (sub)
        {
            case "guides":
            {
                var guides = recoveryCenterService.EntryGuides;
                if (jsonMode)
                {
                    await stdout.WriteLineAsync(JsonSerializer.Serialize(new { Command = "recovery guides", Guides = guides }, JsonOptions)).ConfigureAwait(false);
                }
                else
                {
                    foreach (var g in guides)
                    {
                        await stdout.WriteLineAsync($"{g.Manufacturer,-14}  {g.AdbCommand,-22}  {g.KeyCombination}").ConfigureAwait(false);
                    }
                }

                return 0;
            }
            case "validate":
            {
                var zipPath = GetOptionValue(args, "--zip", "-z");
                var sha = GetOptionValue(args, "--sha256");
                if (string.IsNullOrWhiteSpace(zipPath))
                {
                    return await EmitCommandErrorAsync(jsonMode, "recovery validate", "InvalidUsage", "--zip <PATH> is required.", 2, "Usage: droidforge-cli recovery validate --zip <PATH.zip> [--sha256 <HEX>] [--json]").ConfigureAwait(false);
                }

                string fullZip;
                try
                {
                    fullZip = Path.GetFullPath(zipPath);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    return await EmitCommandErrorAsync(jsonMode, "recovery validate", nameof(ErrorCode.ValidationFailed), ex.Message, 2, $"Invalid OTA path: {ex.Message}").ConfigureAwait(false);
                }

                var res = await recoveryCenterService.ValidateOtaPackageAsync(fullZip, sha, cancellationToken).ConfigureAwait(false);
                if (!res.IsSuccess)
                {
                    return await EmitCommandErrorAsync(jsonMode, "recovery validate", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}").ConfigureAwait(false);
                }

                var v = res.Value;
                if (jsonMode)
                {
                    await stdout.WriteLineAsync(JsonSerializer.Serialize(new { Command = "recovery validate", Validation = v }, JsonOptions)).ConfigureAwait(false);
                }
                else
                {
                    await stdout.WriteLineAsync($"OTA ZIP {(v.IsValidOtaZip ? "VALID" : "INVALID")}: {Path.GetFileName(v.PackagePath)} (SHA-256: {v.Sha256}, device={v.TargetDevice ?? "n/a"}, build={v.PostBuild ?? "n/a"})").ConfigureAwait(false);
                }

                return v.IsValidOtaZip ? 0 : 4;
            }
            case "log":
            {
                var serial = GetOptionValue(args, "--serial", "-s");
                if (string.IsNullOrWhiteSpace(serial))
                {
                    return await EmitCommandErrorAsync(jsonMode, "recovery log", "InvalidUsage", "--serial <SERIAL> is required.", 2, "Usage: droidforge-cli recovery log --serial <SERIAL> [--json]").ConfigureAwait(false);
                }

                await toolRegistry.DetectAsync(cancellationToken).ConfigureAwait(false);
                _ = await deviceRegistry.RefreshAsync(cancellationToken).ConfigureAwait(false);
                var res = await recoveryCenterService.ReadRecoveryLogAsync(serial, cancellationToken).ConfigureAwait(false);
                if (!res.IsSuccess)
                {
                    return await EmitCommandErrorAsync(jsonMode, "recovery log", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}", serial).ConfigureAwait(false);
                }

                if (jsonMode)
                {
                    await stdout.WriteLineAsync(JsonSerializer.Serialize(new { Command = "recovery log", Result = res.Value }, JsonOptions)).ConfigureAwait(false);
                }
                else
                {
                    await stdout.WriteLineAsync($"[{res.Value.SourcePath}]").ConfigureAwait(false);
                    await stdout.WriteLineAsync(res.Value.Content).ConfigureAwait(false);
                }

                return 0;
            }
            case "reboot":
            {
                var serial = GetOptionValue(args, "--serial", "-s");
                var sideloadMode = HasFlag(args, "--sideload");
                if (string.IsNullOrWhiteSpace(serial))
                {
                    return await EmitCommandErrorAsync(jsonMode, "recovery reboot", "InvalidUsage", "--serial <SERIAL> is required.", 2, "Usage: droidforge-cli recovery reboot --serial <SERIAL> [--sideload] --yes [--json]").ConfigureAwait(false);
                }

                if (!yes)
                {
                    return await EmitCommandErrorAsync(jsonMode, "recovery reboot", "ConfirmationRequired", "Rebooting to recovery requires '--yes'.", 2, "Refused 'recovery reboot': re-run with '--yes'.", serial).ConfigureAwait(false);
                }

                await toolRegistry.DetectAsync(cancellationToken).ConfigureAwait(false);
                _ = await deviceRegistry.RefreshAsync(cancellationToken).ConfigureAwait(false);
                var res = await recoveryCenterService.RebootToRecoveryModeAsync(serial, sideloadMode, cancellationToken).ConfigureAwait(false);
                if (!res.IsSuccess)
                {
                    return await EmitCommandErrorAsync(jsonMode, "recovery reboot", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}", serial).ConfigureAwait(false);
                }

                if (jsonMode)
                {
                    await stdout.WriteLineAsync(JsonSerializer.Serialize(new { Command = "recovery reboot", Serial = serial, Sideload = sideloadMode, Success = true }, JsonOptions)).ConfigureAwait(false);
                }
                else
                {
                    await stdout.WriteLineAsync($"Rebooted '{serial}' to {(sideloadMode ? "recovery sideload" : "recovery")}").ConfigureAwait(false);
                }

                return 0;
            }
            case "sideload":
            {
                var serial = GetOptionValue(args, "--serial", "-s");
                var zipPath = GetOptionValue(args, "--zip", "-z");
                var sha = GetOptionValue(args, "--sha256");
                if (string.IsNullOrWhiteSpace(serial) || string.IsNullOrWhiteSpace(zipPath))
                {
                    return await EmitCommandErrorAsync(jsonMode, "recovery sideload", "InvalidUsage", "--serial and --zip are required.", 2, "Usage: droidforge-cli recovery sideload --serial <SERIAL> --zip <PATH.zip> [--sha256 <HEX>] --yes --confirm-destructive [--json]").ConfigureAwait(false);
                }

                if (await EnsureCriticalDestructiveApprovalAsync("recovery sideload", yes, confirmDestructive, jsonMode, serial).ConfigureAwait(false) is int denied)
                {
                    return denied;
                }

                string fullZip;
                try
                {
                    fullZip = Path.GetFullPath(zipPath);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    return await EmitCommandErrorAsync(jsonMode, "recovery sideload", nameof(ErrorCode.ValidationFailed), ex.Message, 2, $"Invalid OTA path: {ex.Message}", serial).ConfigureAwait(false);
                }

                await toolRegistry.DetectAsync(cancellationToken).ConfigureAwait(false);
                _ = await deviceRegistry.RefreshAsync(cancellationToken).ConfigureAwait(false);
                var res = await recoveryCenterService.SideloadOtaPackageAsync(serial, fullZip, sha, cancellationToken).ConfigureAwait(false);
                if (!res.IsSuccess)
                {
                    return await EmitCommandErrorAsync(jsonMode, "recovery sideload", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}", serial).ConfigureAwait(false);
                }

                if (jsonMode)
                {
                    await stdout.WriteLineAsync(JsonSerializer.Serialize(new { Command = "recovery sideload", Serial = serial, Package = fullZip, Summary = res.Value }, JsonOptions)).ConfigureAwait(false);
                }
                else
                {
                    await stdout.WriteLineAsync(res.Value).ConfigureAwait(false);
                }

                return 0;
            }
            default:
                return await EmitCommandErrorAsync(jsonMode, "recovery", "UnknownSubcommand", $"Unknown recovery subcommand '{sub}'.", 2, $"Unknown recovery subcommand '{sub}'.").ConfigureAwait(false);
        }
    }

    private async Task<int> RunUnlockAsync(
        string[] args,
        bool yes,
        bool confirmDestructive,
        CancellationToken cancellationToken)
    {
        var jsonMode = HasFlag(args, "--json");
        var sub = args.FirstOrDefault(a => !a.StartsWith('-'))?.Trim().ToLowerInvariant();
        if (unlockCenterService is null)
        {
            return await EmitCommandErrorAsync(jsonMode, "unlock", "ServiceUnavailable", "Unlock Center service is unavailable.", 4, "Unlock Center service is unavailable.").ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(sub))
        {
            return await EmitCommandErrorAsync(jsonMode, "unlock", "InvalidUsage", "Specify subcommand: guides | status | execute.", 2, "Usage: droidforge-cli unlock <guides|status|execute> [options]").ConfigureAwait(false);
        }

        switch (sub)
        {
            case "guides":
            {
                var guides = unlockCenterService.OemGuides;
                if (jsonMode)
                {
                    await stdout.WriteLineAsync(JsonSerializer.Serialize(new { Command = "unlock guides", Guides = guides }, JsonOptions)).ConfigureAwait(false);
                }
                else
                {
                    foreach (var g in guides)
                    {
                        await stdout.WriteLineAsync($"{g.Manufacturer,-22}  standard={(g.SupportsStandardFastbootUnlock ? "yes" : "no "),-3}  {g.OfficialPortal}").ConfigureAwait(false);
                    }
                }

                return 0;
            }
            case "status":
            {
                var serial = GetOptionValue(args, "--serial", "-s");
                if (string.IsNullOrWhiteSpace(serial))
                {
                    return await EmitCommandErrorAsync(jsonMode, "unlock status", "InvalidUsage", "--serial <SERIAL> is required.", 2, "Usage: droidforge-cli unlock status --serial <SERIAL> [--json]").ConfigureAwait(false);
                }

                await toolRegistry.DetectAsync(cancellationToken).ConfigureAwait(false);
                _ = await deviceRegistry.RefreshAsync(cancellationToken).ConfigureAwait(false);
                var res = await unlockCenterService.InspectBootloaderStatusAsync(serial, cancellationToken).ConfigureAwait(false);
                if (!res.IsSuccess)
                {
                    return await EmitCommandErrorAsync(jsonMode, "unlock status", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}", serial).ConfigureAwait(false);
                }

                if (jsonMode)
                {
                    await stdout.WriteLineAsync(JsonSerializer.Serialize(new { Command = "unlock status", Status = res.Value }, JsonOptions)).ConfigureAwait(false);
                }
                else
                {
                    await stdout.WriteLineAsync($"{res.Value.Product} ({res.Value.DeviceSerial}): {res.Value.Summary}").ConfigureAwait(false);
                }

                return 0;
            }
            case "execute":
            {
                var serial = GetOptionValue(args, "--serial", "-s");
                var ackWipe = HasFlag(args, "--ack-wipe");
                if (string.IsNullOrWhiteSpace(serial))
                {
                    return await EmitCommandErrorAsync(jsonMode, "unlock execute", "InvalidUsage", "--serial <SERIAL> is required.", 2, "Usage: droidforge-cli unlock execute --serial <SERIAL> --ack-wipe --yes --confirm-destructive [--json]").ConfigureAwait(false);
                }

                if (await EnsureCriticalDestructiveApprovalAsync("unlock execute", yes, confirmDestructive, jsonMode, serial).ConfigureAwait(false) is int denied)
                {
                    return denied;
                }

                if (!ackWipe)
                {
                    return await EmitCommandErrorAsync(jsonMode, "unlock execute", "ConfirmationRequired", "Bootloader unlock erases all user data. Pass '--ack-wipe' explicitly to acknowledge.", 2, "Refused 'unlock execute': also pass '--ack-wipe' to acknowledge immediate factory reset.", serial).ConfigureAwait(false);
                }

                await toolRegistry.DetectAsync(cancellationToken).ConfigureAwait(false);
                _ = await deviceRegistry.RefreshAsync(cancellationToken).ConfigureAwait(false);
                var res = await unlockCenterService.ExecuteAuditedUnlockAsync(serial, isAdvancedMode: true, acknowledgedDataErasure: true, cancellationToken).ConfigureAwait(false);
                if (!res.IsSuccess)
                {
                    return await EmitCommandErrorAsync(jsonMode, "unlock execute", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}", serial).ConfigureAwait(false);
                }

                if (jsonMode)
                {
                    await stdout.WriteLineAsync(JsonSerializer.Serialize(new { Command = "unlock execute", Serial = serial, Summary = res.Value }, JsonOptions)).ConfigureAwait(false);
                }
                else
                {
                    await stdout.WriteLineAsync(res.Value).ConfigureAwait(false);
                }

                return 0;
            }
            default:
                return await EmitCommandErrorAsync(jsonMode, "unlock", "UnknownSubcommand", $"Unknown unlock subcommand '{sub}'.", 2, $"Unknown unlock subcommand '{sub}'.").ConfigureAwait(false);
        }
    }

    private async Task<int> RunLogsAsync(string[] args, CancellationToken cancellationToken)
    {
        var jsonMode = HasFlag(args, "--json");
        var sub = args.FirstOrDefault(a => !a.StartsWith('-'))?.Trim().ToLowerInvariant() ?? "logcat";

        if (sub == "app")
        {
            if (liveLogBuffer is null)
            {
                return await EmitCommandErrorAsync(jsonMode, "logs app", "ServiceUnavailable", "Application live log buffer is unavailable.", 4, "Application live log buffer is unavailable.").ConfigureAwait(false);
            }

            var limitRaw = GetOptionValue(args, "--limit", "-n");
            var limit = int.TryParse(limitRaw, out var parsed) ? Math.Clamp(parsed, 1, 500) : 100;
            var entries = liveLogBuffer.Entries.TakeLast(limit).ToArray();
            if (jsonMode)
            {
                await stdout.WriteLineAsync(JsonSerializer.Serialize(new { Command = "logs app", Count = entries.Length, Entries = entries }, JsonOptions)).ConfigureAwait(false);
            }
            else
            {
                foreach (var entry in entries)
                {
                    await stdout.WriteLineAsync($"{entry.Timestamp:HH:mm:ss} [{entry.Severity}] {entry.Source}: {entry.Message}").ConfigureAwait(false);
                }
            }

            return 0;
        }

        if (sub == "crashes")
        {
            if (repairCenterService is null)
            {
                return await EmitCommandErrorAsync(jsonMode, "logs crashes", "ServiceUnavailable", "Repair Center service is unavailable.", 4, "Repair Center service is unavailable.").ConfigureAwait(false);
            }

            var crashSerial = GetOptionValue(args, "--serial", "-s");
            var pkgFilter = GetOptionValue(args, "--package", "-p");
            var redactCrashes = !HasFlag(args, "--no-redact");
            if (string.IsNullOrWhiteSpace(crashSerial))
            {
                return await EmitCommandErrorAsync(jsonMode, "logs crashes", "InvalidUsage", "--serial <SERIAL> is required.", 2, "Usage: droidforge-cli logs crashes --serial <SERIAL> [--package <PKG>] [--no-redact] [--json]").ConfigureAwait(false);
            }

            await toolRegistry.DetectAsync(cancellationToken).ConfigureAwait(false);
            _ = await deviceRegistry.RefreshAsync(cancellationToken).ConfigureAwait(false);
            var crashRes = await repairCenterService.ExtractCrashAnrDiagnosticsAsync(crashSerial, pkgFilter, redactCrashes, cancellationToken).ConfigureAwait(false);
            if (!crashRes.IsSuccess)
            {
                return await EmitCommandErrorAsync(jsonMode, "logs crashes", crashRes.Error.Code.ToString(), crashRes.Error.Message, MapResultExitCode(crashRes.Error.Code), $"Error: {crashRes.Error.Message}", crashSerial).ConfigureAwait(false);
            }

            if (jsonMode)
            {
                await stdout.WriteLineAsync(JsonSerializer.Serialize(new { Command = "logs crashes", Report = crashRes.Value }, JsonOptions)).ConfigureAwait(false);
            }
            else
            {
                await stdout.WriteLineAsync(crashRes.Value.Summary).ConfigureAwait(false);
                await stdout.WriteLineAsync(crashRes.Value.RawReport).ConfigureAwait(false);
            }

            return 0;
        }

        if (sub != "logcat")
        {
            return await EmitCommandErrorAsync(jsonMode, "logs", "InvalidUsage", "Specify subcommand: logcat | app | crashes.", 2, "Usage: droidforge-cli logs <logcat|app|crashes> [options]").ConfigureAwait(false);
        }

        if (repairCenterService is null)
        {
            return await EmitCommandErrorAsync(jsonMode, "logs logcat", "ServiceUnavailable", "Repair Center service is unavailable.", 4, "Repair Center service is unavailable.").ConfigureAwait(false);
        }

        var serial = GetOptionValue(args, "--serial", "-s");
        if (string.IsNullOrWhiteSpace(serial))
        {
            return await EmitCommandErrorAsync(jsonMode, "logs logcat", "InvalidUsage", "--serial <SERIAL> is required.", 2, "Usage: droidforge-cli logs logcat --serial <SERIAL> [--buffer main|system|crash|events|all] [--lines 500] [--no-redact] [--json]").ConfigureAwait(false);
        }

        var bufferRaw = GetOptionValue(args, "--buffer", "-b") ?? "Main";
        if (!Enum.TryParse<LogcatBuffer>(bufferRaw, ignoreCase: true, out var buffer))
        {
            return await EmitCommandErrorAsync(jsonMode, "logs logcat", "InvalidUsage", $"Invalid buffer '{bufferRaw}'. Expected crash|main|system|events|all.", 2, $"Invalid buffer '{bufferRaw}'.").ConfigureAwait(false);
        }

        var linesRaw = GetOptionValue(args, "--lines", "-n");
        var maxLines = int.TryParse(linesRaw, out var parsedLines) ? Math.Clamp(parsedLines, 1, 5000) : 500;
        var redact = !HasFlag(args, "--no-redact");

        await toolRegistry.DetectAsync(cancellationToken).ConfigureAwait(false);
        _ = await deviceRegistry.RefreshAsync(cancellationToken).ConfigureAwait(false);
        var res = await repairCenterService.CaptureLogcatAsync(serial, buffer, maxLines, redact, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "logs logcat", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}", serial).ConfigureAwait(false);
        }

        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(new { Command = "logs logcat", Capture = res.Value }, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync(res.Value.Content).ConfigureAwait(false);
        }

        return 0;
    }

    private async Task<int> RunSettingsAsync(string[] args, bool yes, CancellationToken cancellationToken)
    {
        var jsonMode = HasFlag(args, "--json");
        var sub = args.FirstOrDefault(a => !a.StartsWith('-'))?.Trim().ToLowerInvariant() ?? "show";
        if (settingsService is null)
        {
            return await EmitCommandErrorAsync(jsonMode, "settings", "ServiceUnavailable", "Settings service is unavailable.", 4, "Settings service is unavailable.").ConfigureAwait(false);
        }

        if (sub == "show")
        {
            var cur = settingsService.Current;
            if (jsonMode)
            {
                await stdout.WriteLineAsync(JsonSerializer.Serialize(new { Command = "settings show", Settings = cur }, JsonOptions)).ConfigureAwait(false);
            }
            else
            {
                await stdout.WriteLineAsync($"Theme={cur.ThemeMode}, Language={cur.UiLanguageCode}, MaskSerials={cur.MaskSerialNumbers}, StartInAdvancedMode={cur.StartInAdvancedMode}").ConfigureAwait(false);
            }

            return 0;
        }

        if (sub != "set")
        {
            return await EmitCommandErrorAsync(jsonMode, "settings", "InvalidUsage", "Specify subcommand: show | set.", 2, "Usage: droidforge-cli settings <show|set> [options]").ConfigureAwait(false);
        }

        if (!yes)
        {
            return await EmitCommandErrorAsync(jsonMode, "settings set", "ConfirmationRequired", "Updating settings requires '--yes'.", 2, "Refused 'settings set': re-run with '--yes'.").ConfigureAwait(false);
        }

        var next = settingsService.Current;
        if (GetOptionValue(args, "--theme") is { } themeRaw)
        {
            if (!Enum.TryParse<AppThemeMode>(themeRaw, ignoreCase: true, out var theme))
            {
                return await EmitCommandErrorAsync(jsonMode, "settings set", "InvalidUsage", $"Invalid theme '{themeRaw}'. Use dark|light|system.", 2, $"Invalid theme '{themeRaw}'.").ConfigureAwait(false);
            }

            next = next with { ThemeMode = theme };
        }

        if (GetOptionValue(args, "--language", "--lang") is { } langRaw)
        {
            next = next with { UiLanguageCode = langRaw.Trim().ToLowerInvariant() };
        }

        if (GetOptionValue(args, "--mask-serials") is { } maskRaw)
        {
            if (!bool.TryParse(maskRaw, out var mask))
            {
                return await EmitCommandErrorAsync(jsonMode, "settings set", "InvalidUsage", $"Invalid --mask-serials value '{maskRaw}'. Use true|false.", 2, $"Invalid boolean '{maskRaw}'.").ConfigureAwait(false);
            }

            next = next with { MaskSerialNumbers = mask };
        }

        if (GetOptionValue(args, "--advanced") is { } advRaw)
        {
            if (!bool.TryParse(advRaw, out var adv))
            {
                return await EmitCommandErrorAsync(jsonMode, "settings set", "InvalidUsage", $"Invalid --advanced value '{advRaw}'. Use true|false.", 2, $"Invalid boolean '{advRaw}'.").ConfigureAwait(false);
            }

            next = next with { StartInAdvancedMode = adv };
        }

        var saveRes = await settingsService.UpdateAsync(next, cancellationToken).ConfigureAwait(false);
        if (!saveRes.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "settings set", saveRes.Error.Code.ToString(), saveRes.Error.Message, 2, $"Error: {saveRes.Error.Message}").ConfigureAwait(false);
        }

        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(new { Command = "settings set", Settings = settingsService.Current }, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync("Settings updated and persisted.").ConfigureAwait(false);
        }

        return 0;
    }

    private async Task<int> RunPimAsync(string[] args, bool yes, CancellationToken cancellationToken)
    {
        var jsonMode = HasFlag(args, "--json");
        var sub = args.FirstOrDefault(a => !a.StartsWith('-'))?.Trim().ToLowerInvariant();
        if (pimSyncService is null)
        {
            return await EmitCommandErrorAsync(jsonMode, "pim", "ServiceUnavailable", "PIM sync service is unavailable.", 4, "PIM sync service is unavailable.").ConfigureAwait(false);
        }

        if (sub != "export")
        {
            return await EmitCommandErrorAsync(jsonMode, "pim", "InvalidUsage", "Usage: droidforge-cli pim export --serial <SERIAL> --out <PATH.json> [--no-contacts] [--no-sms] [--no-call-logs] [--mask-serials] --yes [--json]", 2, "Usage: droidforge-cli pim export --serial <SERIAL> --out <PATH.json> --yes [--json]").ConfigureAwait(false);
        }

        var serial = GetOptionValue(args, "--serial", "-s");
        var outPath = GetOptionValue(args, "--out", "-o");
        if (string.IsNullOrWhiteSpace(serial) || string.IsNullOrWhiteSpace(outPath))
        {
            return await EmitCommandErrorAsync(jsonMode, "pim export", "InvalidUsage", "--serial and --out are required.", 2, "Usage: droidforge-cli pim export --serial <SERIAL> --out <PATH.json> --yes [--json]").ConfigureAwait(false);
        }

        if (!yes)
        {
            return await EmitCommandErrorAsync(jsonMode, "pim export", "ConfirmationRequired", "PIM export requires '--yes' to consent to reading personal data.", 2, "Refused 'pim export': re-run with '--yes'.", serial).ConfigureAwait(false);
        }

        if (!TryValidateHostOutputPath(outPath, out var validatedOutPath, out var pathError))
        {
            return await EmitCommandErrorAsync(jsonMode, "pim export", nameof(ErrorCode.ValidationFailed), pathError ?? "Invalid export output path.", 2, $"Error: {pathError}", serial).ConfigureAwait(false);
        }

        await toolRegistry.DetectAsync(cancellationToken).ConfigureAwait(false);
        _ = await deviceRegistry.RefreshAsync(cancellationToken).ConfigureAwait(false);
        var res = await pimSyncService.ExportUsbPimBundleWithCsvAsync(
            serial,
            validatedOutPath,
            includeContacts: !HasFlag(args, "--no-contacts"),
            includeSms: !HasFlag(args, "--no-sms"),
            includeCallLogs: !HasFlag(args, "--no-call-logs"),
            maskSerialInOutput: HasFlag(args, "--mask-serials"),
            cancellationToken).ConfigureAwait(false);

        if (!res.IsSuccess)
        {
            return await EmitCommandErrorAsync(jsonMode, "pim export", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}", serial).ConfigureAwait(false);
        }

        if (jsonMode)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(new { Command = "pim export", Serial = serial, Summary = res.Value }, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync($"Exported {res.Value.ContactCount} contacts, {res.Value.SmsCount} SMS, {res.Value.CallLogCount} call logs -> {res.Value.JsonPath}").ConfigureAwait(false);
        }

        return 0;
    }

    private async Task<int> RunWirelessAsync(string[] args, bool yes, CancellationToken cancellationToken)
    {
        var jsonMode = HasFlag(args, "--json");
        var sub = args.FirstOrDefault(a => !a.StartsWith('-'))?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(sub))
        {
            return await EmitCommandErrorAsync(jsonMode, "wireless", "InvalidUsage", "Specify subcommand: mdns | pair | connect | disconnect.", 2, "Usage: droidforge-cli wireless <mdns|pair|connect|disconnect> [options]").ConfigureAwait(false);
        }

        await toolRegistry.DetectAsync(cancellationToken).ConfigureAwait(false);

        switch (sub)
        {
            case "mdns":
            {
                var (_, res) = await maintenanceService.DiscoverWirelessServicesAsync(cancellationToken).ConfigureAwait(false);
                if (!res.IsSuccess)
                {
                    return await EmitCommandErrorAsync(jsonMode, "wireless mdns", res.Error.Code.ToString(), res.Error.Message, MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}").ConfigureAwait(false);
                }

                if (jsonMode)
                {
                    await stdout.WriteLineAsync(JsonSerializer.Serialize(new { Command = "wireless mdns", Count = res.Value.Count, Services = res.Value }, JsonOptions)).ConfigureAwait(false);
                }
                else if (res.Value.Count == 0)
                {
                    await stdout.WriteLineAsync("No Wireless Debugging mDNS services discovered.").ConfigureAwait(false);
                }
                else
                {
                    foreach (var s in res.Value)
                    {
                        await stdout.WriteLineAsync($"{s.Kind}\t{s.Endpoint}\t{s.InstanceName}").ConfigureAwait(false);
                    }
                }

                return 0;
            }
            case "pair":
            {
                var endpoint = GetOptionValue(args, "--endpoint", "-e");
                var code = GetOptionValue(args, "--code", "-c");
                var autoConnect = HasFlag(args, "--auto-connect");
                if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(code))
                {
                    return await EmitCommandErrorAsync(jsonMode, "wireless pair", "InvalidUsage", "--endpoint <IP:PORT> and --code <CODE> are required.", 2, "Usage: droidforge-cli wireless pair --endpoint <IP:PORT> --code <CODE> [--auto-connect] --yes [--json]").ConfigureAwait(false);
                }

                if (!yes)
                {
                    return await EmitCommandErrorAsync(jsonMode, "wireless pair", "ConfirmationRequired", "Wireless pairing requires '--yes'.", 2, "Refused 'wireless pair': re-run with '--yes'.").ConfigureAwait(false);
                }

                var (_, pairRes) = await maintenanceService.PairWirelessDeviceAsync(endpoint, code, cancellationToken).ConfigureAwait(false);
                if (!pairRes.IsSuccess)
                {
                    return await EmitCommandErrorAsync(jsonMode, "wireless pair", pairRes.Error.Code.ToString(), pairRes.Error.Message, pairRes.Error.Code == ErrorCode.ValidationFailed ? 2 : MapResultExitCode(pairRes.Error.Code), $"Error: {pairRes.Error.Message}").ConfigureAwait(false);
                }

                string? connectSummary = null;
                if (autoConnect)
                {
                    var (_, connRes) = await maintenanceService.TryConnectDiscoveredHostAsync(endpoint, TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
                    if (connRes.IsSuccess)
                    {
                        connectSummary = connRes.Value;
                    }
                }

                if (jsonMode)
                {
                    await stdout.WriteLineAsync(JsonSerializer.Serialize(new { Command = "wireless pair", Endpoint = endpoint, Summary = pairRes.Value, AutoConnectedSummary = connectSummary }, JsonOptions)).ConfigureAwait(false);
                }
                else
                {
                    await stdout.WriteLineAsync(connectSummary is not null ? $"{pairRes.Value}\n{connectSummary}" : pairRes.Value).ConfigureAwait(false);
                }

                return 0;
            }
            case "connect":
            case "disconnect":
            {
                var endpoint = GetOptionValue(args, "--endpoint", "-e");
                if (string.IsNullOrWhiteSpace(endpoint))
                {
                    return await EmitCommandErrorAsync(jsonMode, $"wireless {sub}", "InvalidUsage", "--endpoint <HOST:PORT> is required.", 2, $"Usage: droidforge-cli wireless {sub} --endpoint <HOST:PORT> --yes [--json]").ConfigureAwait(false);
                }

                if (!yes)
                {
                    return await EmitCommandErrorAsync(jsonMode, $"wireless {sub}", "ConfirmationRequired", $"Wireless {sub} requires '--yes'.", 2, $"Refused 'wireless {sub}': re-run with '--yes'.").ConfigureAwait(false);
                }

                var (_, res) = sub == "connect"
                    ? await maintenanceService.ConnectWirelessDeviceAsync(endpoint, cancellationToken).ConfigureAwait(false)
                    : await maintenanceService.DisconnectWirelessDeviceAsync(endpoint, cancellationToken).ConfigureAwait(false);

                if (!res.IsSuccess)
                {
                    return await EmitCommandErrorAsync(jsonMode, $"wireless {sub}", res.Error.Code.ToString(), res.Error.Message, res.Error.Code == ErrorCode.ValidationFailed ? 2 : MapResultExitCode(res.Error.Code), $"Error: {res.Error.Message}").ConfigureAwait(false);
                }

                if (jsonMode)
                {
                    await stdout.WriteLineAsync(JsonSerializer.Serialize(new { Command = $"wireless {sub}", Endpoint = endpoint, Summary = res.Value }, JsonOptions)).ConfigureAwait(false);
                }
                else
                {
                    await stdout.WriteLineAsync(res.Value).ConfigureAwait(false);
                }

                return 0;
            }
            default:
                return await EmitCommandErrorAsync(jsonMode, "wireless", "UnknownSubcommand", $"Unknown wireless subcommand '{sub}'.", 2, $"Unknown wireless subcommand '{sub}'.").ConfigureAwait(false);
        }
    }

    private async Task<int> RunPresetAsync(string[] args, bool yes, CancellationToken cancellationToken)
    {
        var jsonMode = HasFlag(args, "--json");
        var sub = args.FirstOrDefault(a => !a.StartsWith('-'))?.Trim().ToLowerInvariant();
        if (presetService is null)
        {
            return await EmitCommandErrorAsync(jsonMode, "preset", "ServiceUnavailable", "Workstation preset service is unavailable.", 4, "Workstation preset service is unavailable.").ConfigureAwait(false);
        }

        var filePath = GetOptionValue(args, "--file", "-f");
        if (string.IsNullOrWhiteSpace(sub) || string.IsNullOrWhiteSpace(filePath))
        {
            return await EmitCommandErrorAsync(jsonMode, "preset", "InvalidUsage", "Specify <export|import|apply> and --file <PATH.json>.", 2, "Usage: droidforge-cli preset <export|import|apply> --file <PATH.json> [--name <NAME>] [--serial <SERIAL>] [--yes] [--json]").ConfigureAwait(false);
        }

        switch (sub)
        {
            case "export":
            {
                if (!TryValidateHostOutputPath(filePath, out var validatedOutPath, out var pathErr))
                {
                    return await EmitCommandErrorAsync(jsonMode, "preset export", nameof(ErrorCode.ValidationFailed), pathErr ?? "Invalid preset file path.", 2, $"Error: {pathErr}").ConfigureAwait(false);
                }

                var presetName = GetOptionValue(args, "--name", "-n") ?? "DroidForge Workstation Preset";
                bool? stayAwake = null;
                if (GetOptionValue(args, "--stay-awake") is { } stayRaw && bool.TryParse(stayRaw, out var parsedStay))
                {
                    stayAwake = parsedStay;
                }

                bool? layoutBounds = null;
                if (GetOptionValue(args, "--layout-bounds") is { } lbRaw && bool.TryParse(lbRaw, out var parsedLb))
                {
                    layoutBounds = parsedLb;
                }

                DeveloperAnimationScale? animScale = null;
                if (GetOptionValue(args, "--animation-scale") is { } animRaw
                    && Enum.TryParse<DeveloperAnimationScale>(animRaw, ignoreCase: true, out var parsedAnim))
                {
                    animScale = parsedAnim;
                }

                DeviceOnboardingRecipe? recipe = stayAwake.HasValue || layoutBounds.HasValue || animScale.HasValue
                    ? new DeviceOnboardingRecipe(stayAwake, animScale, layoutBounds)
                    : null;

                var doc = presetService.CreateFromCurrentSettings(presetName, onboardingRecipe: recipe);
                var exportRes = await presetService.ExportToFileAsync(validatedOutPath, doc, cancellationToken).ConfigureAwait(false);
                if (!exportRes.IsSuccess)
                {
                    return await EmitCommandErrorAsync(jsonMode, "preset export", exportRes.Error.Code.ToString(), exportRes.Error.Message, MapResultExitCode(exportRes.Error.Code), $"Error: {exportRes.Error.Message}").ConfigureAwait(false);
                }

                if (jsonMode)
                {
                    await stdout.WriteLineAsync(JsonSerializer.Serialize(new { Command = "preset export", File = exportRes.Value, Preset = doc }, JsonOptions)).ConfigureAwait(false);
                }
                else
                {
                    await stdout.WriteLineAsync($"Exported workstation preset '{doc.Name}' -> {exportRes.Value}").ConfigureAwait(false);
                }

                return 0;
            }
            case "import":
            case "apply":
            {
                if (!yes)
                {
                    return await EmitCommandErrorAsync(jsonMode, $"preset {sub}", "ConfirmationRequired", $"Applying a workstation preset requires '--yes'.", 2, $"Refused 'preset {sub}': re-run with '--yes'.").ConfigureAwait(false);
                }

                string fullInPath;
                try
                {
                    fullInPath = Path.GetFullPath(filePath);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    return await EmitCommandErrorAsync(jsonMode, $"preset {sub}", nameof(ErrorCode.ValidationFailed), $"Invalid preset file path: {ex.Message}", 2, $"Invalid preset file path: {ex.Message}").ConfigureAwait(false);
                }

                var importRes = await presetService.ImportFromFileAsync(fullInPath, cancellationToken).ConfigureAwait(false);
                if (!importRes.IsSuccess)
                {
                    return await EmitCommandErrorAsync(jsonMode, $"preset {sub}", importRes.Error.Code.ToString(), importRes.Error.Message, importRes.Error.Code == ErrorCode.ValidationFailed ? 2 : MapResultExitCode(importRes.Error.Code), $"Error: {importRes.Error.Message}").ConfigureAwait(false);
                }

                var serial = GetOptionValue(args, "--serial", "-s");
                if (!string.IsNullOrWhiteSpace(serial))
                {
                    await toolRegistry.DetectAsync(cancellationToken).ConfigureAwait(false);
                    _ = await deviceRegistry.RefreshAsync(cancellationToken).ConfigureAwait(false);
                }

                var applyRes = await presetService.ApplyAsync(
                    importRes.Value,
                    applySettings: !HasFlag(args, "--no-settings"),
                    targetDeviceSerial: serial,
                    cancellationToken).ConfigureAwait(false);

                if (!applyRes.IsSuccess)
                {
                    return await EmitCommandErrorAsync(jsonMode, $"preset {sub}", applyRes.Error.Code.ToString(), applyRes.Error.Message, MapResultExitCode(applyRes.Error.Code), $"Error: {applyRes.Error.Message}", serial).ConfigureAwait(false);
                }

                if (jsonMode)
                {
                    await stdout.WriteLineAsync(JsonSerializer.Serialize(new { Command = $"preset {sub}", Result = applyRes.Value }, JsonOptions)).ConfigureAwait(false);
                }
                else
                {
                    await stdout.WriteLineAsync(applyRes.Value.Summary).ConfigureAwait(false);
                }

                return 0;
            }
            default:
                return await EmitCommandErrorAsync(jsonMode, "preset", "UnknownSubcommand", $"Unknown preset subcommand '{sub}'.", 2, $"Unknown preset subcommand '{sub}'.").ConfigureAwait(false);
        }
    }
}
