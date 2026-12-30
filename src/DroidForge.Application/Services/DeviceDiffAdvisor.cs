using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Application.Services;

public sealed record DeviceDiffRow(
    string Field,
    string LeftValue,
    string RightValue,
    bool IsDifferent);

public sealed record DeviceComparisonReport(
    string LeftTitle,
    string RightTitle,
    IReadOnlyList<DeviceDiffRow> Rows,
    int DifferenceCount,
    string Summary);

/// <summary>
/// Pure-.NET comparator producing side-by-side hardware, OS, security, storage, and battery diffs
/// across two <see cref="AndroidDevice"/> instances.
/// </summary>
public static class DeviceDiffAdvisor
{
    public static DeviceComparisonReport Compare(
        AndroidDevice left,
        AndroidDevice right,
        bool maskSerials = true)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);

        var rows = new List<DeviceDiffRow>();

        void Add(string field, string? lVal, string? rVal)
        {
            var l = string.IsNullOrWhiteSpace(lVal) ? "Unavailable" : lVal.Trim();
            var r = string.IsNullOrWhiteSpace(rVal) ? "Unavailable" : rVal.Trim();
            rows.Add(new DeviceDiffRow(field, l, r, !string.Equals(l, r, StringComparison.Ordinal)));
        }

        Add("Display Name", left.DisplayName, right.DisplayName);
        Add("Serial", maskSerials ? SerialMasker.Mask(left.Serial) : left.Serial, maskSerials ? SerialMasker.Mask(right.Serial) : right.Serial);
        Add("Engine / Mode", $"{left.Engine} ({left.Mode})", $"{right.Engine} ({right.Mode})");
        Add("Connection", left.ConnectionType.ToString(), right.ConnectionType.ToString());
        Add("Manufacturer", left.Info?.Manufacturer ?? left.Info?.Brand, right.Info?.Manufacturer ?? right.Info?.Brand);
        Add("Model / Product", left.Info?.Model ?? left.FastbootInfo?.Product, right.Info?.Model ?? right.FastbootInfo?.Product);
        Add("Android / SDK", FormatAndroid(left), FormatAndroid(right));
        Add("Security Patch", left.Info?.SecurityPatch, right.Info?.SecurityPatch);
        Add("Build ID", left.Info?.BuildId, right.Info?.BuildId);
        Add("CPU ABI", left.Info?.CpuAbi, right.Info?.CpuAbi);
        Add("Hardware", left.Info?.Hardware, right.Info?.Hardware);
        Add("Kernel", left.Info?.KernelVersion, right.Info?.KernelVersion);
        Add("Baseband", left.Info?.BasebandVersion, right.Info?.BasebandVersion);
        Add("Verified Boot / Unlock", FormatSecurity(left), FormatSecurity(right));
        Add("A/B Slot", FormatSlot(left), FormatSlot(right));
        Add("Battery", FormatBattery(left), FormatBattery(right));
        Add("Internal Storage", FormatStorage(left.Info?.Storage), FormatStorage(right.Info?.Storage));
        Add("Shared Storage", FormatStorage(left.Info?.SharedStorage), FormatStorage(right.Info?.SharedStorage));

        var diffs = rows.Count(r => r.IsDifferent);
        var summary = $"{diffs} difference(s) across {rows.Count} attributes ({left.DisplayName} vs {right.DisplayName}).";
        return new DeviceComparisonReport(left.DisplayName, right.DisplayName, rows, diffs, summary);
    }

    private static string FormatAndroid(AndroidDevice d) =>
        d.Info?.AndroidVersion is { } v
            ? d.Info.SdkLevel is { } s ? $"Android {v} (API {s})" : $"Android {v}"
            : d.FastbootInfo?.BootloaderVersion is { } bl ? $"Bootloader {bl}" : "Unavailable";

    private static string FormatSecurity(AndroidDevice d)
    {
        if (d.FastbootInfo is { } fb)
        {
            return $"lock={fb.LockState}, secure={fb.SecureBoot?.ToString() ?? "?"}";
        }

        return d.Info?.VerifiedBootState is { } vb
            ? $"AVB={vb}, Lock={d.Info.LockState}"
            : d.Info is { LockState: not BootloaderLockState.Unknown } info ? $"Lock={info.LockState}" : "Unavailable";
    }

    private static string FormatSlot(AndroidDevice d)
    {
        if (!string.IsNullOrWhiteSpace(d.Info?.ActiveSlot))
        {
            return d.Info.ActiveSlot;
        }

        if (!string.IsNullOrWhiteSpace(d.FastbootInfo?.CurrentSlot))
        {
            return d.FastbootInfo.CurrentSlot;
        }

        var propSlot = d.Info?.Properties.FirstOrDefault(p => string.Equals(p.Key, "ro.boot.slot_suffix", StringComparison.Ordinal))?.Value;
        return !string.IsNullOrWhiteSpace(propSlot) ? propSlot : "A-only";
    }

    private static string FormatBattery(AndroidDevice d) =>
        d.Info?.Battery?.Percent is { } pct
            ? d.Info.Battery.TemperatureCelsius is { } temp
                ? $"{pct}% ({d.Info.Battery.Status}, {temp:0.0} °C)"
                : $"{pct}% ({d.Info.Battery.Status})"
            : "Unavailable";

    private static string FormatStorage(StorageInfo? st) =>
        st is { TotalBytes: > 0 }
            ? $"{st.AvailableBytes / (1024.0 * 1024.0 * 1024.0):0.1} GiB free / {st.TotalBytes / (1024.0 * 1024.0 * 1024.0):0.1} GiB"
            : "Unavailable";
}
