using System.Buffers.Binary;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using DroidForge.Core.Models;

namespace DroidForge.Application.Services;

/// <summary>
/// Pure-.NET read-only parser for Android private application artifacts under <c>/data/user/0/&lt;pkg&gt;</c>:
/// <c>shared_prefs/*.xml</c> key/value maps (XXE-safe) and <c>databases/*.db</c> SQLite3 headers &amp; <c>sqlite_schema</c> B-tree tables.
/// </summary>
public static class RootAppPrivateDataParser
{
    private const int MaxPreviewValueLength = 512;
    private static ReadOnlySpan<byte> SqliteMagic => "SQLite format 3\0"u8;

    /// <summary>Parses an Android SharedPreferences <c>&lt;map&gt;</c> XML file into typed key/value entries.</summary>
    public static RootSharedPrefFilePreview ParseSharedPrefsXml(string remotePath, byte[] rawBytes, int maxEntries = 200)
    {
        ArgumentNullException.ThrowIfNull(rawBytes);
        var fileName = Path.GetFileName(remotePath);

        if (rawBytes.Length == 0)
        {
            return new RootSharedPrefFilePreview(remotePath, fileName, 0, [], "File is empty (0 bytes).");
        }

        // Binary Android XML magic header (0x00080003 LE -> 03 00 08 00)
        if (rawBytes.Length >= 4 && rawBytes[0] == 0x03 && rawBytes[1] == 0x00 && rawBytes[2] == 0x08 && rawBytes[3] == 0x00)
        {
            return new RootSharedPrefFilePreview(remotePath, fileName, 0, [], "Binary XML (ABX/AXML) preferences file detected; plain XML text parser skipped.");
        }

        try
        {
            using var ms = new MemoryStream(rawBytes, writable: false);
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = true,
                IgnoreWhitespace = true,
            };
            using var reader = XmlReader.Create(ms, settings);
            var doc = XDocument.Load(reader);
            var root = doc.Root;
            if (root is null || !string.Equals(root.Name.LocalName, "map", StringComparison.OrdinalIgnoreCase))
            {
                return new RootSharedPrefFilePreview(remotePath, fileName, 0, [], $"Root XML element '<{root?.Name.LocalName ?? "none"}>' is not an Android SharedPreferences <map>.");
            }

            var entries = new List<RootSharedPrefEntry>();
            var totalCount = 0;
            foreach (var elem in root.Elements())
            {
                totalCount++;
                if (entries.Count >= maxEntries)
                {
                    continue;
                }

                var tag = elem.Name.LocalName;
                var key = elem.Attribute("name")?.Value ?? "(unnamed)";
                string value = tag.Equals("set", StringComparison.OrdinalIgnoreCase)
                    ? "[" + string.Join(", ", elem.Elements().Select(e => e.Value)) + "]"
                    : elem.Attribute("value")?.Value ?? elem.Value;

                if (value.Length > MaxPreviewValueLength)
                {
                    value = value[..MaxPreviewValueLength] + "...";
                }

                entries.Add(new RootSharedPrefEntry(tag, key, value));
            }

            var note = totalCount > maxEntries
                ? $"Showing first {maxEntries} of {totalCount} preference entries."
                : null;
            return new RootSharedPrefFilePreview(remotePath, fileName, totalCount, entries, note);
        }
        catch (Exception ex) when (ex is XmlException or InvalidOperationException)
        {
            return new RootSharedPrefFilePreview(remotePath, fileName, 0, [], $"Unable to parse XML ({ex.Message}).");
        }
    }

    /// <summary>Inspects a SQLite 3 database header and walks its <c>sqlite_schema</c> B-tree purely in memory.</summary>
    public static RootSqliteDbPreview InspectSqliteHeaderAndSchema(string remotePath, byte[] rawBytes, int maxObjects = 200)
    {
        ArgumentNullException.ThrowIfNull(rawBytes);
        var fileName = Path.GetFileName(remotePath);

        if (rawBytes.Length < 100 || !rawBytes.AsSpan(0, 16).SequenceEqual(SqliteMagic))
        {
            return new RootSqliteDbPreview(remotePath, fileName, rawBytes.Length, 0, "Unknown", false, 0, [], "File does not begin with a valid 'SQLite format 3' 100-byte header.");
        }

        var rawPageSize = BinaryPrimitives.ReadUInt16BigEndian(rawBytes.AsSpan(16, 2));
        var pageSize = rawPageSize == 1 ? 65536 : rawPageSize;
        if (pageSize < 512 || (pageSize & (pageSize - 1)) != 0)
        {
            return new RootSqliteDbPreview(remotePath, fileName, rawBytes.Length, rawPageSize, "Invalid", false, 0, [], $"Invalid SQLite page size ({rawPageSize}).");
        }

        var writeVer = rawBytes[18];
        var readVer = rawBytes[19];
        var isWal = writeVer == 2 || readVer == 2;
        var encodingCode = BinaryPrimitives.ReadUInt32BigEndian(rawBytes.AsSpan(56, 4));
        var encodingName = encodingCode switch
        {
            1 => "UTF-8",
            2 => "UTF-16le",
            3 => "UTF-16be",
            _ => $"Unknown ({encodingCode})",
        };
        var userVersion = BinaryPrimitives.ReadInt32BigEndian(rawBytes.AsSpan(60, 4));

        var objects = new List<RootSqliteTableInfo>();
        var visitedPages = new HashSet<int>();
        var truncatedPages = false;

        void ReadSchemaPage(int pageNumber, int depth)
        {
            if (depth > 8 || pageNumber < 1 || !visitedPages.Add(pageNumber) || objects.Count >= maxObjects)
            {
                return;
            }

            var pageStart = (long)(pageNumber - 1) * pageSize;
            var headerStart = pageNumber == 1 ? 100 : (int)pageStart;
            if (pageStart < 0 || pageStart + pageSize > rawBytes.Length || headerStart + 8 > rawBytes.Length)
            {
                truncatedPages = true;
                return;
            }

            var span = rawBytes.AsSpan();
            var pageType = span[headerStart];
            var cellCount = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(headerStart + 3, 2));

            if (pageType == 0x05) // Interior table B-tree page
            {
                if (headerStart + 12 > rawBytes.Length)
                {
                    truncatedPages = true;
                    return;
                }

                var rightChild = (int)BinaryPrimitives.ReadUInt32BigEndian(span.Slice(headerStart + 8, 4));
                var ptrBase = headerStart + 12;
                for (var i = 0; i < cellCount && objects.Count < maxObjects; i++)
                {
                    if (ptrBase + (i * 2) + 2 > rawBytes.Length)
                    {
                        break;
                    }

                    var cellRel = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(ptrBase + (i * 2), 2));
                    var cellAbs = (int)pageStart + cellRel;
                    if (cellAbs + 4 <= rawBytes.Length)
                    {
                        var leftChild = (int)BinaryPrimitives.ReadUInt32BigEndian(span.Slice(cellAbs, 4));
                        ReadSchemaPage(leftChild, depth + 1);
                    }
                }

                ReadSchemaPage(rightChild, depth + 1);
                return;
            }

            if (pageType != 0x0D) // Leaf table B-tree page
            {
                return;
            }

            var ptrArrayOffset = headerStart + 8;
            for (var i = 0; i < cellCount && objects.Count < maxObjects; i++)
            {
                if (ptrArrayOffset + (i * 2) + 2 > rawBytes.Length)
                {
                    break;
                }

                var cellRel = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(ptrArrayOffset + (i * 2), 2));
                var pos = (int)pageStart + cellRel;
                if (pos < headerStart || pos >= pageStart + pageSize)
                {
                    continue;
                }

                if (!TryReadVarint(span, ref pos, out var payloadLen) ||
                    !TryReadVarint(span, ref pos, out _)) // rowid
                {
                    continue;
                }

                var recordStart = pos;
                var recordEnd = Math.Min(rawBytes.Length, recordStart + (int)Math.Min(payloadLen, int.MaxValue));
                if (recordStart >= recordEnd || !TryReadVarint(span, ref pos, out var headerSize))
                {
                    continue;
                }

                var headerEnd = Math.Min(recordEnd, recordStart + (int)Math.Min(headerSize, int.MaxValue));
                var serialTypes = new List<ulong>(5);
                while (pos < headerEnd && serialTypes.Count < 8)
                {
                    if (!TryReadVarint(span, ref pos, out var st))
                    {
                        break;
                    }
                    serialTypes.Add(st);
                }

                if (serialTypes.Count < 3)
                {
                    continue;
                }

                var dataPos = headerEnd;
                string? objType = null;
                string? objName = null;
                string? tblName = null;
                string? sql = null;

                for (var col = 0; col < serialTypes.Count && col < 5; col++)
                {
                    var st = serialTypes[col];
                    var byteLen = GetSerialTypeByteLength(st);
                    if (dataPos + byteLen > recordEnd)
                    {
                        break;
                    }

                    if (st >= 13 && (st & 1UL) == 1UL)
                    {
                        var text = DecodeText(span.Slice(dataPos, byteLen), encodingCode);
                        switch (col)
                        {
                            case 0: objType = text; break;
                            case 1: objName = text; break;
                            case 2: tblName = text; break;
                            case 4: sql = text.Length > MaxPreviewValueLength ? text[..MaxPreviewValueLength] + "..." : text; break;
                        }
                    }

                    dataPos += byteLen;
                }

                if (!string.IsNullOrWhiteSpace(objType) && !string.IsNullOrWhiteSpace(objName))
                {
                    objects.Add(new RootSqliteTableInfo(
                        objType,
                        objName,
                        tblName ?? objName,
                        sql));
                }
            }
        }

        ReadSchemaPage(1, 0);

        var note = truncatedPages
            ? $"Database exceeds {rawBytes.Length / 1024} KiB preview cap; schema listing may be partial."
            : objects.Count == 0
                ? "Valid SQLite 3 database header; no user tables found in inspected schema pages."
                : null;

        return new RootSqliteDbPreview(
            remotePath,
            fileName,
            rawBytes.Length,
            pageSize,
            encodingName,
            isWal,
            userVersion,
            objects,
            note);
    }

    private static string DecodeText(ReadOnlySpan<byte> bytes, uint encodingCode) => encodingCode switch
    {
        2 => Encoding.Unicode.GetString(bytes),
        3 => Encoding.BigEndianUnicode.GetString(bytes),
        _ => Encoding.UTF8.GetString(bytes),
    };

    private static bool TryReadVarint(ReadOnlySpan<byte> data, ref int offset, out ulong value)
    {
        value = 0;
        for (var i = 0; i < 9; i++)
        {
            if (offset >= data.Length)
            {
                return false;
            }

            var b = data[offset++];
            if (i == 8)
            {
                value = (value << 8) | b;
                return true;
            }

            value = (value << 7) | (uint)(b & 0x7F);
            if ((b & 0x80) == 0)
            {
                return true;
            }
        }

        return true;
    }

    private static int GetSerialTypeByteLength(ulong serialType) => serialType switch
    {
        0 => 0,
        1 => 1,
        2 => 2,
        3 => 3,
        4 => 4,
        5 => 6,
        6 => 8,
        7 => 8,
        8 => 0,
        9 => 0,
        >= 12 => (int)((serialType - 12) / 2),
        _ => 0,
    };
}
