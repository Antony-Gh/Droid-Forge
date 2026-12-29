using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using DroidForge.Core.Models;

namespace DroidForge.Application.Services;

/// <summary>
/// Pure-.NET parser for binary Samsung Partition Information Tables (<c>.pit</c>, magic <c>0x12349876</c>).
/// </summary>
public static class SamsungBinaryPitParser
{
    public const uint PitMagic = 0x12349876u;
    public const int PitHeaderBytes = 28;
    public const int PitEntryBytes = 132;
    public const int MaxPitEntries = 256;

    /// <summary>Returns true if <paramref name="data"/> begins with the Samsung binary PIT magic <c>0x12349876</c>.</summary>
    public static bool HasValidMagic(ReadOnlySpan<byte> data) =>
        data.Length >= PitHeaderBytes && BinaryPrimitives.ReadUInt32LittleEndian(data) == PitMagic;

    /// <summary>Parses a binary Samsung PIT buffer into typed <see cref="SamsungPitPartitionEntry"/> items.</summary>
    public static IReadOnlyList<SamsungPitPartitionEntry> Parse(ReadOnlySpan<byte> data)
    {
        if (!HasValidMagic(data))
        {
            throw new InvalidDataException("Buffer does not begin with Samsung binary PIT magic 0x12349876.");
        }

        var entryCount = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(4, 4));
        if (entryCount <= 0 || entryCount > MaxPitEntries)
        {
            throw new InvalidDataException($"Invalid PIT entry count ({entryCount}); expected 1..{MaxPitEntries}.");
        }

        var requiredBytes = PitHeaderBytes + (entryCount * PitEntryBytes);
        if (data.Length < requiredBytes)
        {
            throw new InvalidDataException($"Truncated PIT binary: expected at least {requiredBytes} bytes for {entryCount} entries, got {data.Length}.");
        }

        var entries = new List<SamsungPitPartitionEntry>(entryCount);
        for (var i = 0; i < entryCount; i++)
        {
            var entry = data.Slice(PitHeaderBytes + (i * PitEntryBytes), PitEntryBytes);
            var identifier = BinaryPrimitives.ReadInt32LittleEndian(entry.Slice(8, 4));
            var blockCount = BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(24, 4));
            var partName = ReadNullTerminatedAscii(entry.Slice(36, 32));
            var flashFileName = ReadNullTerminatedAscii(entry.Slice(68, 32));

            if (!string.IsNullOrWhiteSpace(partName))
            {
                entries.Add(new SamsungPitPartitionEntry(
                    PartitionName: partName,
                    Identifier: identifier,
                    FlashFileName: string.IsNullOrWhiteSpace(flashFileName) ? null : flashFileName,
                    BlockSizeOrCount: blockCount));
            }
        }

        return entries;
    }

    /// <summary>Formats parsed PIT entries into structured <c>heimdall print-pit</c>-compatible lines.</summary>
    public static string FormatAsText(IReadOnlyList<SamsungPitPartitionEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var sb = new StringBuilder();
        for (var i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            sb.AppendLine($"--- Entry #{i} ---");
            if (e.Identifier.HasValue)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Identifier: {e.Identifier.Value}"));
            }

            if (e.BlockSizeOrCount.HasValue)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Partition Block Count: {e.BlockSizeOrCount.Value}"));
            }

            sb.AppendLine($"Partition Name: {e.PartitionName}");
            sb.AppendLine($"Flash Filename: {e.FlashFileName ?? string.Empty}");
            sb.AppendLine();
        }

        return sb.ToString().TrimEnd();
    }

    private static string ReadNullTerminatedAscii(ReadOnlySpan<byte> span)
    {
        var nul = span.IndexOf((byte)0);
        if (nul >= 0)
        {
            span = span[..nul];
        }

        return Encoding.ASCII.GetString(span).Trim();
    }
}
