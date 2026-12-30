using System.Text;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;

namespace DroidForge.Application.Services;

/// <summary>
/// Pure-.NET parser for read-only Magisk Zygisk / DenyList and Android Verified Boot (AVB) / A-B boot-slot diagnostics.
/// </summary>
public static class RootSecurityDiagnosticsParser
{
    public static RootSecurityDiagnostics Parse(
        string deviceSerial,
        RootProvider provider,
        IReadOnlyDictionary<string, string> properties,
        string? magiskSqliteOutput,
        string? denyListStatusOutput,
        string? denyListEntriesOutput,
        string? bootCtlSlotOutput,
        string? zygiskModuleMarkerOutput,
        bool usedRootPrivileges,
        DateTimeOffset capturedAt)
    {
        ArgumentNullException.ThrowIfNull(properties);

        static string? PickProp(IReadOnlyDictionary<string, string> map, params string[] keys)
        {
            foreach (var k in keys)
            {
                if (map.TryGetValue(k, out var val) && !string.IsNullOrWhiteSpace(val))
                {
                    return val.Trim();
                }
            }
            return null;
        }

        var verifiedBootState = PickProp(properties, "ro.boot.verifiedbootstate", "ro.boot.flash.verifiedbootstate");
        var vbmetaState = PickProp(properties, "ro.boot.vbmeta.device_state");
        var bootloaderLockedProp = PickProp(properties, "ro.boot.flash.locked");
        var verityMode = PickProp(properties, "ro.boot.veritymode", "partition.system.verified", "partition.vendor.verified");
        var activeSlotSuffix = PickProp(properties, "ro.boot.slot_suffix");
        var abUpdateRaw = PickProp(properties, "ro.build.ab_update");
        var dynamicRaw = PickProp(properties, "ro.boot.dynamic_partitions", "ro.boot.dynamic_partitions_retrofit");

        var supportsAb = string.Equals(abUpdateRaw, "true", StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrWhiteSpace(activeSlotSuffix);
        var dynamicPartitions = string.Equals(dynamicRaw, "true", StringComparison.OrdinalIgnoreCase);

        bool? zygiskEnabled = null;
        bool? denyListEnforced = null;

        if (!string.IsNullOrWhiteSpace(magiskSqliteOutput))
        {
            foreach (var rawLine in magiskSqliteOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var sepIdx = rawLine.IndexOf('|');
                if (sepIdx <= 0 || sepIdx >= rawLine.Length - 1)
                {
                    continue;
                }

                var key = rawLine[..sepIdx].Trim();
                var val = rawLine[(sepIdx + 1)..].Trim();
                if (string.Equals(key, "zygisk", StringComparison.OrdinalIgnoreCase))
                {
                    if (val == "1" || string.Equals(val, "true", StringComparison.OrdinalIgnoreCase)) zygiskEnabled = true;
                    else if (val == "0" || string.Equals(val, "false", StringComparison.OrdinalIgnoreCase)) zygiskEnabled = false;
                }
                else if (string.Equals(key, "denylist", StringComparison.OrdinalIgnoreCase))
                {
                    if (val == "1" || string.Equals(val, "true", StringComparison.OrdinalIgnoreCase)) denyListEnforced = true;
                    else if (val == "0" || string.Equals(val, "false", StringComparison.OrdinalIgnoreCase)) denyListEnforced = false;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(denyListStatusOutput))
        {
            if (denyListStatusOutput.Contains("not enforced", StringComparison.OrdinalIgnoreCase)
                || denyListStatusOutput.Contains("disabled", StringComparison.OrdinalIgnoreCase))
            {
                denyListEnforced = false;
            }
            else if (denyListStatusOutput.Contains("enforced", StringComparison.OrdinalIgnoreCase))
            {
                denyListEnforced = true;
            }
        }

        if (zygiskEnabled is null && !string.IsNullOrWhiteSpace(zygiskModuleMarkerOutput))
        {
            if (zygiskModuleMarkerOutput.Contains("__DF_ZYGISK_MOD_ACTIVE", StringComparison.Ordinal))
            {
                zygiskEnabled = true;
            }
            else if (zygiskModuleMarkerOutput.Contains("__DF_ZYGISK_MOD_DISABLED", StringComparison.Ordinal))
            {
                zygiskEnabled = false;
            }
        }

        var entries = new SortedSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(denyListEntriesOutput))
        {
            foreach (var rawLine in denyListEntriesOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (rawLine.StartsWith('#')
                    || rawLine.Contains("inaccessible", StringComparison.OrdinalIgnoreCase)
                    || rawLine.Contains("not found", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Magisk outputs either "pkg|process" or "pkg". Keep clean lines only.
                if (rawLine.Contains('.', StringComparison.Ordinal))
                {
                    entries.Add(rawLine);
                }
            }
        }

        string? bootCtlSummary = null;
        if (!string.IsNullOrWhiteSpace(bootCtlSlotOutput))
        {
            var trimmed = bootCtlSlotOutput.Trim();
            bootCtlSummary = trimmed switch
            {
                "0" => "slot 0 (_a)",
                "1" => "slot 1 (_b)",
                _ => trimmed,
            };
        }

        var sb = new StringBuilder();
        sb.Append("AVB=");
        sb.Append(string.IsNullOrWhiteSpace(verifiedBootState) ? "unknown" : verifiedBootState);
        if (!string.IsNullOrWhiteSpace(vbmetaState))
        {
            sb.Append($" (vbmeta:{vbmetaState})");
        }
        if (!string.IsNullOrWhiteSpace(verityMode))
        {
            sb.Append($", verity={verityMode}");
        }
        sb.Append(supportsAb
            ? $", A/B slot={activeSlotSuffix ?? bootCtlSummary ?? "active"}"
            : ", A-only partition layout");
        if (dynamicPartitions)
        {
            sb.Append(" (dynamic)");
        }

        if (usedRootPrivileges)
        {
            var zLabel = zygiskEnabled switch
            {
                true => "enabled",
                false => "disabled",
                null => "n/a",
            };
            var dlLabel = denyListEnforced switch
            {
                true => $"enforced ({entries.Count} rule(s))",
                false => $"inactive ({entries.Count} rule(s))",
                null => "n/a",
            };
            sb.Append($"; {provider}: Zygisk={zLabel}, DenyList={dlLabel}");
        }
        else
        {
            sb.Append("; Verify Root Access for Zygisk/DenyList & bootctl inspection.");
        }

        return new RootSecurityDiagnostics(
            DeviceSerial: deviceSerial,
            Provider: provider,
            ZygiskEnabled: zygiskEnabled,
            DenyListEnforced: denyListEnforced,
            DenyListEntries: entries.ToList(),
            VerifiedBootState: verifiedBootState,
            VbmetaDeviceState: vbmetaState,
            BootloaderLockedProp: bootloaderLockedProp,
            VerityMode: verityMode,
            SupportsAbSlots: supportsAb,
            ActiveSlotSuffix: activeSlotSuffix,
            DynamicPartitions: dynamicPartitions,
            BootCtlCurrentSlotSummary: bootCtlSummary,
            UsedRootPrivileges: usedRootPrivileges,
            CapturedAt: capturedAt,
            Summary: sb.ToString());
    }
}
