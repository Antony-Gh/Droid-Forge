using System.Text.Json;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;

namespace DroidForge.Cli;

public sealed partial class CliCommandDispatcher
{
    private async Task<int> RunPackagesBatchAsync(string[] args, bool yes, bool jsonMode, CancellationToken cancellationToken)
    {
        if (args.Length == 0 || IsHelpFlag(args[0]))
        {
            stdout.WriteLine("Usage:");
            stdout.WriteLine("  droidforge-cli packages-batch <enable|disable|audit> --serial <SERIAL> --package <PKG>... [--yes] [--json]");
            stdout.WriteLine("  droidforge-cli packages-batch rollback --undo-id <GUID>... --yes [--json]");
            return 0;
        }

        var sub = args[0].Trim().ToLowerInvariant();
        var subArgs = args.Skip(1).ToArray();
        var subJson = jsonMode || HasFlag(subArgs, "--json");

        if (sub == "rollback")
        {
            if (!yes)
            {
                return await EmitCommandErrorAsync(subJson, "packages-batch rollback", "ConfirmationRequired", "Batch rollback requires '--yes'.", 2, "Re-run with '--yes'.").ConfigureAwait(false);
            }

            var rawIds = GetAllOptionValues(subArgs, "--undo-id", "-u");
            if (rawIds.Count == 0)
            {
                return await EmitCommandErrorAsync(subJson, "packages-batch rollback", "InvalidUsage", "At least one --undo-id <GUID> is required.", 2, "Provide --undo-id <GUID>.").ConfigureAwait(false);
            }

            var items = new List<object>();
            var failures = 0;
            foreach (var raw in rawIds)
            {
                if (!Guid.TryParse(raw, out var id))
                {
                    return await EmitCommandErrorAsync(subJson, "packages-batch rollback", "InvalidUsage", $"Invalid GUID '{raw}'.", 2, $"Invalid GUID '{raw}'.").ConfigureAwait(false);
                }

                var res = await fleetExecutionService.RollbackUndoRecordAsync(id, cancellationToken).ConfigureAwait(false);
                items.Add(new { UndoId = id, Succeeded = res.IsSuccess, Error = res.IsSuccess ? null : res.Error.Message });
                if (!res.IsSuccess) failures++;
            }

            if (subJson) stdout.WriteLine(JsonSerializer.Serialize(new { RolledBack = items.Count - failures, Failed = failures, Items = items }, JsonOptions));
            else stdout.WriteLine($"Rollback complete: {items.Count - failures} reverted, {failures} failed.");
            return failures == 0 ? 0 : 4;
        }

        var serial = GetOptionValue(subArgs, "--serial", "-s");
        var pkgNames = GetAllOptionValues(subArgs, "--package", "-p");
        if (string.IsNullOrWhiteSpace(serial) || pkgNames.Count == 0)
        {
            return await EmitCommandErrorAsync(subJson, $"packages-batch {sub}", "InvalidUsage", "--serial and at least one --package <PKG> are required.", 2, "Usage: droidforge-cli packages-batch <enable|disable|audit> --serial <SERIAL> --package <PKG>... [--yes] [--json]", serial).ConfigureAwait(false);
        }

        if (sub is "enable" or "disable" && !yes)
        {
            return await EmitCommandErrorAsync(subJson, $"packages-batch {sub}", "ConfirmationRequired", $"Batch {sub} requires '--yes'.", 2, "Re-run with '--yes'.", serial).ConfigureAwait(false);
        }

        await PrepareDeviceListAsync(cancellationToken).ConfigureAwait(false);
        var listRes = await appManagerService.ListPackagesAsync(serial, cancellationToken).ConfigureAwait(false);
        if (!listRes.IsSuccess)
        {
            return await EmitCommandErrorAsync(subJson, $"packages-batch {sub}", listRes.Error.Code.ToString(), listRes.Error.Message, MapResultExitCode(listRes.Error.Code), listRes.Error.Message, serial).ConfigureAwait(false);
        }

        var wanted = new HashSet<string>(pkgNames, StringComparer.Ordinal);
        var matched = listRes.Value.Where(p => wanted.Contains(p.PackageName.Value)).ToList();
        if (matched.Count == 0)
        {
            return await EmitCommandErrorAsync(subJson, $"packages-batch {sub}", nameof(ErrorCode.ValidationFailed), "None of the specified package names were found on device.", 4, "No matching packages found.", serial).ConfigureAwait(false);
        }

        if (sub == "audit")
        {
            var findings = new List<object>();
            foreach (var pkg in matched)
            {
                var detRes = await appManagerService.GetPackageDetailsAsync(serial, pkg.PackageName, cancellationToken).ConfigureAwait(false);
                if (!detRes.IsSuccess)
                {
                    findings.Add(new { Package = pkg.PackageName.Value, Error = detRes.Error.Message });
                    continue;
                }

                var d = detRes.Value;
                findings.Add(new
                {
                    Package = pkg.PackageName.Value,
                    TargetSdk = d.TargetSdk,
                    Installer = d.InstallerPackage ?? "sideloaded",
                    GrantedPermissions = d.GrantedPermissions.Count,
                    Debuggable = d.IsDebuggable,
                });
            }

            if (subJson) stdout.WriteLine(JsonSerializer.Serialize(new { Audited = findings.Count, Findings = findings }, JsonOptions));
            else stdout.WriteLine($"Audited {findings.Count} package(s) cleanly.");
            return 0;
        }

        if (sub is "enable" or "disable")
        {
            var enable = sub == "enable";
            var results = new List<object>();
            var failed = 0;
            foreach (var pkg in matched)
            {
                var (_, res) = await appManagerService.SetPackageEnabledAsync(serial, pkg, enable, allowSystemModification: true, cancellationToken).ConfigureAwait(false);
                results.Add(new { Package = pkg.PackageName.Value, Enabled = enable, Succeeded = res.IsSuccess, Error = res.IsSuccess ? null : res.Error.Message });
                if (!res.IsSuccess) failed++;
            }

            if (subJson) stdout.WriteLine(JsonSerializer.Serialize(new { Action = sub, Succeeded = results.Count - failed, Failed = failed, Results = results }, JsonOptions));
            else stdout.WriteLine($"Batch {sub} complete: {results.Count - failed} succeeded, {failed} failed.");
            return failed == 0 ? 0 : 4;
        }

        return await EmitCommandErrorAsync(subJson, "packages-batch", "InvalidUsage", $"Unknown packages-batch subcommand '{sub}'.", 2, "Expected enable, disable, audit, or rollback.", serial).ConfigureAwait(false);
    }
}
