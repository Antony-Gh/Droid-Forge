using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using DroidForge.Core.Models;

namespace DroidForge.Application.Services;

public sealed record DynamicPartitionEntry(
    string PartitionName,
    bool IsLogical,
    long? SizeBytes,
    string? FilesystemType,
    string? GroupName = null);

public sealed record DynamicPartitionLayoutReport(
    string DeviceSerial,
    string SuperPartitionName,
    bool IsUserspaceFastbootd,
    string? CurrentSlot,
    int? SlotCount,
    bool HasDynamicPartitions,
    IReadOnlyList<DynamicPartitionEntry> Partitions,
    IReadOnlyDictionary<string, string> SlotHealth,
    string Summary);

public sealed record FirmwareHashVerificationResult(
    string FilePath,
    string Algorithm,
    string ExpectedHex,
    string ActualHex,
    bool IsMatch,
    string Summary);

/// <summary>
/// Pure-.NET analyzer for Fastboot/Fastbootd dynamic <c>super</c> logical partitions, A/B slot health,
/// and external SHA-256/SHA-512 sidecar checksum verification.
/// </summary>
public static partial class DynamicPartitionAndHashAdvisor
{
    public static DynamicPartitionLayoutReport ParseFromFastbootVariables(
        string deviceSerial,
        IReadOnlyList<DeviceProperty> variables)
    {
        ArgumentNullException.ThrowIfNull(variables);

        var lookup = new Dictionary<string, string>(variables.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in variables)
        {
            lookup[kv.Key] = kv.Value;
        }

        var superName = lookup.TryGetValue("super-partition-name", out var spn) && !string.IsNullOrWhiteSpace(spn)
            ? spn.Trim()
            : "super";
        var isUserspace = lookup.TryGetValue("is-userspace", out var us)
            && (string.Equals(us, "yes", StringComparison.OrdinalIgnoreCase) || string.Equals(us, "true", StringComparison.OrdinalIgnoreCase));
        var currentSlot = lookup.TryGetValue("current-slot", out var cs) ? cs.Trim().TrimStart('_') : null;

        int? slotCount = null;
        if (lookup.TryGetValue("slot-count", out var sc) && int.TryParse(sc, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedCount))
        {
            slotCount = parsedCount;
        }

        var partNames = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var logicalFlags = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var types = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var slotHealth = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (key, value) in lookup)
        {
            if (key.StartsWith("is-logical:", StringComparison.OrdinalIgnoreCase))
            {
                var p = key["is-logical:".Length..].Trim();
                if (p.Length > 0)
                {
                    partNames.Add(p);
                    logicalFlags[p] = string.Equals(value.Trim(), "yes", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(value.Trim(), "true", StringComparison.OrdinalIgnoreCase);
                }
            }
            else if (key.StartsWith("partition-size:", StringComparison.OrdinalIgnoreCase))
            {
                var p = key["partition-size:".Length..].Trim();
                if (p.Length > 0)
                {
                    partNames.Add(p);
                    if (TryParseByteSize(value, out var bytes))
                    {
                        sizes[p] = bytes;
                    }
                }
            }
            else if (key.StartsWith("partition-type:", StringComparison.OrdinalIgnoreCase))
            {
                var p = key["partition-type:".Length..].Trim();
                if (p.Length > 0)
                {
                    partNames.Add(p);
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        types[p] = value.Trim();
                    }
                }
            }
            else if (key.StartsWith("slot-successful:", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("slot-unbootable:", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("slot-retry-count:", StringComparison.OrdinalIgnoreCase))
            {
                slotHealth[key] = value.Trim();
            }
        }

        var entries = partNames
            .Select(p => new DynamicPartitionEntry(
                p,
                logicalFlags.TryGetValue(p, out var isLog) && isLog,
                sizes.TryGetValue(p, out var sz) ? sz : null,
                types.TryGetValue(p, out var tp) ? tp : null))
            .OrderByDescending(e => e.IsLogical)
            .ThenBy(e => e.PartitionName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var logicalCount = entries.Count(e => e.IsLogical);
        var hasDynamic = logicalCount > 0 || lookup.ContainsKey("super-partition-name");
        var slotLabel = string.IsNullOrWhiteSpace(currentSlot) ? "A-only/unknown" : $"_{currentSlot}";
        var summary = $"Super='{superName}' • Userspace Fastbootd={isUserspace} • Slot={slotLabel} • {entries.Count} partition(s) ({logicalCount} logical).";

        return new DynamicPartitionLayoutReport(
            deviceSerial,
            superName,
            isUserspace,
            currentSlot,
            slotCount,
            hasDynamic,
            entries,
            slotHealth,
            summary);
    }

    public static bool TryExtractChecksumFromManifestText(
        string manifestOrHexText,
        string? targetFileName,
        out string algorithm,
        out string expectedHex)
    {
        algorithm = string.Empty;
        expectedHex = string.Empty;
        if (string.IsNullOrWhiteSpace(manifestOrHexText))
        {
            return false;
        }

        var candidates = new List<(string Digest, string? FileName)>();
        foreach (var rawLine in manifestOrHexText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (rawLine.StartsWith('#'))
            {
                continue;
            }

            var hexMatch = HexDigestPattern().Match(rawLine);
            if (!hexMatch.Success)
            {
                continue;
            }

            var digest = hexMatch.Groups[1].Value.ToLowerInvariant();
            string? fileHint = null;
            var remainder = (rawLine[..hexMatch.Index] + " " + rawLine[(hexMatch.Index + hexMatch.Length)..]).Trim();
            if (!string.IsNullOrWhiteSpace(remainder))
            {
                fileHint = remainder.Trim('*', '=', '(', ')', ' ', '\t');
                var leaf = Path.GetFileName(fileHint);
                if (!string.IsNullOrWhiteSpace(leaf))
                {
                    fileHint = leaf;
                }
            }

            candidates.Add((digest, fileHint));
        }

        if (candidates.Count == 0)
        {
            return false;
        }

        var matched = (!string.IsNullOrWhiteSpace(targetFileName)
            ? candidates.FirstOrDefault(c => string.Equals(c.FileName, Path.GetFileName(targetFileName), StringComparison.OrdinalIgnoreCase))
            : default);

        var chosen = !string.IsNullOrEmpty(matched.Digest) ? matched : candidates[0];
        expectedHex = chosen.Digest;
        algorithm = chosen.Digest.Length == 128 ? "SHA-512" : "SHA-256";
        return true;
    }

    public static async Task<FirmwareHashVerificationResult> VerifyFileAgainstChecksumTextAsync(
        string archiveFilePath,
        string checksumOrManifestText,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(archiveFilePath) || !File.Exists(archiveFilePath))
        {
            throw new FileNotFoundException("Firmware file not found on disk.", archiveFilePath);
        }

        var fileName = Path.GetFileName(archiveFilePath);
        if (!TryExtractChecksumFromManifestText(checksumOrManifestText, fileName, out var algorithm, out var expectedHex))
        {
            throw new InvalidDataException("No valid 64-hex (SHA-256) or 128-hex (SHA-512) digest found in checksum text.");
        }

        byte[] digestBytes;
        await using (var fs = new FileStream(archiveFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024, useAsync: true))
        {
            digestBytes = string.Equals(algorithm, "SHA-512", StringComparison.Ordinal)
                ? await SHA512.HashDataAsync(fs, cancellationToken).ConfigureAwait(false)
                : await SHA256.HashDataAsync(fs, cancellationToken).ConfigureAwait(false);
        }

        var actualHex = Convert.ToHexStringLower(digestBytes);
        var isMatch = string.Equals(actualHex, expectedHex, StringComparison.OrdinalIgnoreCase);
        var summary = isMatch
            ? $"{algorithm} VERIFIED for '{fileName}' ({actualHex[..16]}...)."
            : $"{algorithm} MISMATCH for '{fileName}': expected {expectedHex[..16]}..., got {actualHex[..16]}...";

        return new FirmwareHashVerificationResult(
            archiveFilePath,
            algorithm,
            expectedHex,
            actualHex,
            isMatch,
            summary);
    }

    private static bool TryParseByteSize(string raw, out long bytes)
    {
        bytes = 0;
        var s = raw.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return long.TryParse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out bytes);
        }

        return long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out bytes);
    }

    [GeneratedRegex(@"\b([A-Fa-f0-9]{128}|[A-Fa-f0-9]{64})\b", RegexOptions.CultureInvariant)]
    private static partial Regex HexDigestPattern();
}
