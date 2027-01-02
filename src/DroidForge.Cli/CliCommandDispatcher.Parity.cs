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

        if (sub != "logcat")
        {
            return await EmitCommandErrorAsync(jsonMode, "logs", "InvalidUsage", "Specify subcommand: logcat | app.", 2, "Usage: droidforge-cli logs <logcat|app> [options]").ConfigureAwait(false);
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
}
