using System.IO.Compression;
using System.Text;

namespace DroidForge.Application.Services;

/// <summary>
/// Pure-.NET binary AndroidManifest.xml (AXML) and resources.arsc (ARSC) parser.
/// Resolves exact launcher icon paths (including R8-obfuscated <c>res/xx.webp</c> paths and
/// <c>&lt;adaptive-icon&gt;</c> foreground drawables) and human-readable application labels
/// directly from an APK <see cref="ZipArchive"/> without external tools.
/// </summary>
public static class ApkResourceResolver
{
    private const ushort ChunkStringPool = 0x0001;
    private const ushort ChunkTable = 0x0002;
    private const ushort ChunkXml = 0x0003;
    private const ushort ChunkXmlResourceMap = 0x0180;
    private const ushort ChunkXmlStartElement = 0x0102;
    private const ushort ChunkTablePackage = 0x0200;
    private const ushort ChunkTableType = 0x0201;
    private const ushort ChunkTableTypeSpec = 0x0202;

    private const uint AttrLabel = 0x01010001;
    private const uint AttrIcon = 0x01010002;
    private const uint AttrDrawable = 0x01010199;
    private const uint AttrRoundIcon = 0x0101052c;

    private const byte TypeReference = 0x01;
    private const byte TypeString = 0x03;

    public sealed record ApkMetadata(byte[]? IconBytes, string? AppLabel, IReadOnlyList<string> CandidateIconPaths);

    public static ApkMetadata ExtractIconAndLabel(Stream apkStream)
    {
        try
        {
            using var zip = new ZipArchive(apkStream, ZipArchiveMode.Read, leaveOpen: true);
            return ExtractIconAndLabel(zip);
        }
        catch
        {
            return new ApkMetadata(null, null, []);
        }
    }

    public static ApkMetadata ExtractIconAndLabel(ZipArchive zip)
    {
        var manifestEntry = zip.GetEntry("AndroidManifest.xml");
        var arscEntry = zip.GetEntry("resources.arsc");

        var manifestInfo = manifestEntry is not null ? ParseManifestApplication(manifestEntry) : default;
        var table = arscEntry is not null ? ParseResourceTable(arscEntry) : null;

        // 1. Resolve human-readable application label
        string? label = manifestInfo.LiteralLabel;
        if (string.IsNullOrWhiteSpace(label) && manifestInfo.LabelResId != 0 && table is not null)
        {
            label = table.ResolveBestString(manifestInfo.LabelResId);
        }

        // 2. Resolve exact icon path(s) via AndroidManifest -> resources.arsc -> adaptive-icon XML
        var candidatePaths = new List<string>();
        byte[]? iconBytes = null;

        if (table is not null)
        {
            var iconIds = new List<uint>(2);
            if (manifestInfo.RoundIconResId != 0) iconIds.Add(manifestInfo.RoundIconResId);
            if (manifestInfo.IconResId != 0 && manifestInfo.IconResId != manifestInfo.RoundIconResId) iconIds.Add(manifestInfo.IconResId);

            foreach (var resId in iconIds)
            {
                var paths = ResolveDrawablePathsRecursive(zip, table, resId, depth: 0);
                foreach (var p in paths)
                {
                    if (!candidatePaths.Contains(p, StringComparer.OrdinalIgnoreCase))
                    {
                        candidatePaths.Add(p);
                    }
                }

                iconBytes ??= ReadFirstRasterFromZip(zip, paths);
                if (iconBytes is not null)
                {
                    break;
                }
            }
        }

        // 3. Fallback heuristic scan if manifest/ARSC didn't yield a raster directly inside this APK
        iconBytes ??= HeuristicScanRasterIcon(zip);

        return new ApkMetadata(iconBytes, string.IsNullOrWhiteSpace(label) ? null : label.Trim(), candidatePaths);
    }

    public static byte[]? ReadFirstRasterFromZip(ZipArchive zip, IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            if (!IsRasterImagePath(path))
            {
                continue;
            }

            var entry = zip.GetEntry(path);
            if (entry is not null && entry.Length > 0 && entry.Length <= 4 * 1024 * 1024)
            {
                return ReadEntryBytes(entry);
            }
        }

        return null;
    }

    private static List<string> ResolveDrawablePathsRecursive(ZipArchive zip, ResourceTable table, uint resId, int depth)
    {
        var result = new List<string>();
        if (depth > 3 || resId == 0)
        {
            return result;
        }

        var candidates = table.ResolveAllStringsByDensity(resId);
        foreach (var path in candidates)
        {
            if (IsRasterImagePath(path))
            {
                result.Add(path);
            }
            else if (path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            {
                var xmlEntry = zip.GetEntry(path);
                if (xmlEntry is not null && xmlEntry.Length > 0 && xmlEntry.Length <= 256 * 1024)
                {
                    var nestedIds = ParseDrawableReferencesFromXml(xmlEntry);
                    foreach (var nestedId in nestedIds)
                    {
                        result.AddRange(ResolveDrawablePathsRecursive(zip, table, nestedId, depth + 1));
                    }
                }
            }
        }

        return result;
    }

    private static bool IsRasterImagePath(string path) =>
        path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase);

    private readonly record struct ManifestAppInfo(uint IconResId, uint RoundIconResId, uint LabelResId, string? LiteralLabel);

    private static ManifestAppInfo ParseManifestApplication(ZipArchiveEntry entry)
    {
        try
        {
            var data = ReadEntryBytes(entry);
            if (data.Length < 8)
            {
                return default;
            }

            using var ms = new MemoryStream(data, writable: false);
            using var br = new BinaryReader(ms, Encoding.UTF8);

            var rootType = br.ReadUInt16();
            var rootHeaderSize = br.ReadUInt16();
            var rootSize = br.ReadUInt32();
            if (rootType != ChunkXml || rootSize > data.Length)
            {
                return default;
            }

            ms.Position = rootHeaderSize;
            string[]? strings = null;
            uint[]? resMap = null;

            uint bestIcon = 0;
            uint bestRoundIcon = 0;
            uint bestLabelId = 0;
            string? bestLiteralLabel = null;

            while (ms.Position + 8 <= rootSize)
            {
                var chunkStart = ms.Position;
                var type = br.ReadUInt16();
                var headerSize = br.ReadUInt16();
                var chunkSize = br.ReadUInt32();
                if (chunkSize < 8 || chunkStart + chunkSize > rootSize)
                {
                    break;
                }

                if (type == ChunkStringPool)
                {
                    strings = ReadStringPool(data, (int)chunkStart, (int)chunkSize);
                }
                else if (type == ChunkXmlResourceMap)
                {
                    var count = (int)((chunkSize - headerSize) / 4);
                    resMap = new uint[count];
                    ms.Position = chunkStart + headerSize;
                    for (var i = 0; i < count; i++)
                    {
                        resMap[i] = br.ReadUInt32();
                    }
                }
                else if (type == ChunkXmlStartElement && strings is not null)
                {
                    // ResXMLTree_node header is 16 bytes; ResXMLTree_attrExt starts at chunkStart + headerSize
                    if (chunkStart + headerSize + 20 <= chunkStart + chunkSize)
                    {
                        ms.Position = chunkStart + headerSize;
                        _ = br.ReadInt32(); // ns
                        var nameIdx = br.ReadInt32();
                        var attrStart = br.ReadUInt16();
                        var attrSize = br.ReadUInt16();
                        var attrCount = br.ReadUInt16();

                        var tagName = (uint)nameIdx < (uint)strings.Length ? strings[nameIdx] : string.Empty;
                        var isApplication = string.Equals(tagName, "application", StringComparison.Ordinal);
                        var isActivity = string.Equals(tagName, "activity", StringComparison.Ordinal)
                            || string.Equals(tagName, "activity-alias", StringComparison.Ordinal);

                        if (isApplication || (isActivity && bestIcon == 0))
                        {
                            var attrBase = chunkStart + headerSize + attrStart;
                            for (var i = 0; i < attrCount; i++)
                            {
                                var pos = attrBase + (i * attrSize);
                                if (pos + 20 > chunkStart + chunkSize)
                                {
                                    break;
                                }

                                ms.Position = pos;
                                _ = br.ReadInt32(); // attr ns
                                var attrNameIdx = br.ReadInt32();
                                var rawValueIdx = br.ReadInt32();
                                _ = br.ReadUInt16(); // value size
                                _ = br.ReadByte(); // res0
                                var dataType = br.ReadByte();
                                var attrData = br.ReadUInt32();

                                var attrResId = (resMap is not null && (uint)attrNameIdx < (uint)resMap.Length)
                                    ? resMap[attrNameIdx]
                                    : 0u;
                                var attrName = (uint)attrNameIdx < (uint)strings.Length ? strings[attrNameIdx] : string.Empty;

                                if ((attrResId == AttrRoundIcon || string.Equals(attrName, "roundIcon", StringComparison.Ordinal))
                                    && dataType == TypeReference && attrData != 0)
                                {
                                    if (isApplication || bestRoundIcon == 0) bestRoundIcon = attrData;
                                }
                                else if ((attrResId == AttrIcon || string.Equals(attrName, "icon", StringComparison.Ordinal))
                                         && dataType == TypeReference && attrData != 0)
                                {
                                    if (isApplication || bestIcon == 0) bestIcon = attrData;
                                }
                                else if (attrResId == AttrLabel || string.Equals(attrName, "label", StringComparison.Ordinal))
                                {
                                    if (dataType == TypeReference && attrData != 0 && (isApplication || bestLabelId == 0))
                                    {
                                        bestLabelId = attrData;
                                    }
                                    else if (dataType == TypeString && (uint)rawValueIdx < (uint)strings.Length && (isApplication || bestLiteralLabel is null))
                                    {
                                        bestLiteralLabel = strings[rawValueIdx];
                                    }
                                }
                            }

                            if (isApplication && (bestIcon != 0 || bestRoundIcon != 0))
                            {
                                break;
                            }
                        }
                    }
                }

                ms.Position = chunkStart + chunkSize;
            }

            return new ManifestAppInfo(bestIcon, bestRoundIcon, bestLabelId, bestLiteralLabel);
        }
        catch
        {
            return default;
        }
    }

    private static List<uint> ParseDrawableReferencesFromXml(ZipArchiveEntry entry)
    {
        var ids = new List<uint>();
        try
        {
            var data = ReadEntryBytes(entry);
            if (data.Length < 8)
            {
                return ids;
            }

            using var ms = new MemoryStream(data, writable: false);
            using var br = new BinaryReader(ms, Encoding.UTF8);

            if (br.ReadUInt16() != ChunkXml)
            {
                return ids;
            }

            var headerSize = br.ReadUInt16();
            var rootSize = br.ReadUInt32();
            ms.Position = headerSize;

            string[]? strings = null;
            uint[]? resMap = null;
            var foregroundIds = new List<uint>();
            var otherIds = new List<uint>();

            while (ms.Position + 8 <= Math.Min(rootSize, (uint)data.Length))
            {
                var chunkStart = ms.Position;
                var type = br.ReadUInt16();
                var chHeader = br.ReadUInt16();
                var chSize = br.ReadUInt32();
                if (chSize < 8 || chunkStart + chSize > data.Length)
                {
                    break;
                }

                if (type == ChunkStringPool)
                {
                    strings = ReadStringPool(data, (int)chunkStart, (int)chSize);
                }
                else if (type == ChunkXmlResourceMap)
                {
                    var count = (int)((chSize - chHeader) / 4);
                    resMap = new uint[count];
                    ms.Position = chunkStart + chHeader;
                    for (var i = 0; i < count; i++)
                    {
                        resMap[i] = br.ReadUInt32();
                    }
                }
                else if (type == ChunkXmlStartElement && strings is not null)
                {
                    if (chunkStart + chHeader + 20 <= chunkStart + chSize)
                    {
                        ms.Position = chunkStart + chHeader;
                        _ = br.ReadInt32();
                        var nameIdx = br.ReadInt32();
                        var attrStart = br.ReadUInt16();
                        var attrSize = br.ReadUInt16();
                        var attrCount = br.ReadUInt16();
                        var tagName = (uint)nameIdx < (uint)strings.Length ? strings[nameIdx] : string.Empty;
                        var isForeground = string.Equals(tagName, "foreground", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(tagName, "bitmap", StringComparison.OrdinalIgnoreCase);
                        var isBackground = string.Equals(tagName, "background", StringComparison.OrdinalIgnoreCase);

                        var attrBase = chunkStart + chHeader + attrStart;
                        for (var i = 0; i < attrCount; i++)
                        {
                            var pos = attrBase + (i * attrSize);
                            if (pos + 20 > chunkStart + chSize) break;

                            ms.Position = pos;
                            _ = br.ReadInt32();
                            var attrNameIdx = br.ReadInt32();
                            _ = br.ReadInt32();
                            _ = br.ReadUInt16();
                            _ = br.ReadByte();
                            var dataType = br.ReadByte();
                            var attrData = br.ReadUInt32();

                            var attrResId = (resMap is not null && (uint)attrNameIdx < (uint)resMap.Length)
                                ? resMap[attrNameIdx]
                                : 0u;
                            var attrName = (uint)attrNameIdx < (uint)strings.Length ? strings[attrNameIdx] : string.Empty;

                            if (dataType == TypeReference && attrData != 0
                                && (attrResId == AttrDrawable || string.Equals(attrName, "drawable", StringComparison.Ordinal) || string.Equals(attrName, "src", StringComparison.Ordinal)))
                            {
                                if (isForeground) foregroundIds.Add(attrData);
                                else if (!isBackground) otherIds.Add(attrData);
                            }
                        }
                    }
                }

                ms.Position = chunkStart + chSize;
            }

            ids.AddRange(foregroundIds);
            ids.AddRange(otherIds);
        }
        catch
        {
        }

        return ids;
    }

    private sealed class ResourceTable(string[] globalStrings)
    {
        private readonly Dictionary<uint, List<(int Density, string Value)>> _entries = new();

        public string[] GlobalStrings { get; } = globalStrings;

        public void AddEntry(uint resId, int density, string value)
        {
            if (!_entries.TryGetValue(resId, out var list))
            {
                list = [];
                _entries[resId] = list;
            }

            list.Add((density, value));
        }

        public string? ResolveBestString(uint resId)
        {
            if (!_entries.TryGetValue(resId, out var list) || list.Count == 0)
            {
                return null;
            }

            // Prefer default/neutral config (density == 0) for text strings
            return list.OrderBy(x => x.Density == 0 ? 0 : 1).First().Value;
        }

        public IReadOnlyList<string> ResolveAllStringsByDensity(uint resId)
        {
            if (!_entries.TryGetValue(resId, out var list) || list.Count == 0)
            {
                return [];
            }

            // Rank densities: 640 (xxxhdpi) > 480 (xxhdpi) > 320 (xhdpi) > 240 (hdpi) > 160 (mdpi) > default (0) > anydpi (65534)
            return list
                .OrderByDescending(x => ScoreDensity(x.Density, x.Value))
                .Select(x => x.Value)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        }

        private static int ScoreDensity(int density, string value)
        {
            var rasterBonus = IsRasterImagePath(value) ? 10_000 : 0;
            var dScore = density switch
            {
                640 => 900,
                480 => 850,
                320 => 750,
                240 => 650,
                213 => 600,
                160 => 500,
                120 => 400,
                0 => 300,
                65534 => 200, // anydpi
                _ => 250,
            };
            return rasterBonus + dScore;
        }
    }

    private static ResourceTable? ParseResourceTable(ZipArchiveEntry entry)
    {
        try
        {
            // Cap ARSC read at 32 MiB to keep memory bounded
            if (entry.Length <= 0 || entry.Length > 32 * 1024 * 1024)
            {
                return null;
            }

            var data = ReadEntryBytes(entry);
            if (data.Length < 12)
            {
                return null;
            }

            using var ms = new MemoryStream(data, writable: false);
            using var br = new BinaryReader(ms, Encoding.UTF8);

            var rootType = br.ReadUInt16();
            var rootHeaderSize = br.ReadUInt16();
            var rootSize = br.ReadUInt32();
            if (rootType != ChunkTable || rootSize > data.Length)
            {
                return null;
            }

            ms.Position = rootHeaderSize;
            string[]? globalStrings = null;
            ResourceTable? table = null;

            while (ms.Position + 8 <= rootSize)
            {
                var chunkStart = ms.Position;
                var type = br.ReadUInt16();
                var headerSize = br.ReadUInt16();
                var chunkSize = br.ReadUInt32();
                if (chunkSize < 8 || chunkStart + chunkSize > rootSize)
                {
                    break;
                }

                if (type == ChunkStringPool && globalStrings is null)
                {
                    globalStrings = ReadStringPool(data, (int)chunkStart, (int)chunkSize);
                    table = new ResourceTable(globalStrings);
                }
                else if (type == ChunkTablePackage && table is not null)
                {
                    ParsePackageChunk(data, (int)chunkStart, headerSize, (int)chunkSize, table);
                }

                ms.Position = chunkStart + chunkSize;
            }

            return table;
        }
        catch
        {
            return null;
        }
    }

    private static void ParsePackageChunk(byte[] data, int pkgStart, ushort pkgHeaderSize, int pkgSize, ResourceTable table)
    {
        using var ms = new MemoryStream(data, pkgStart, pkgSize, writable: false);
        using var br = new BinaryReader(ms, Encoding.UTF8);

        ms.Position = 8;
        var packageId = br.ReadUInt32(); // usually 0x7f
        if (packageId == 0)
        {
            return;
        }

        ms.Position = pkgHeaderSize;
        while (ms.Position + 8 <= pkgSize)
        {
            var chunkStart = ms.Position;
            var type = br.ReadUInt16();
            var headerSize = br.ReadUInt16();
            var chunkSize = br.ReadUInt32();
            if (chunkSize < 8 || chunkStart + chunkSize > pkgSize)
            {
                break;
            }

            if (type == ChunkTableTypeSpec)
            {
                // Skip type spec
            }
            else if (type == ChunkTableType)
            {
                ParseTypeChunk(data, pkgStart + (int)chunkStart, headerSize, (int)chunkSize, packageId, table);
            }

            ms.Position = chunkStart + chunkSize;
        }
    }

    private static void ParseTypeChunk(byte[] data, int typeStart, ushort headerSize, int chunkSize, uint packageId, ResourceTable table)
    {
        if (headerSize < 36 || typeStart + chunkSize > data.Length)
        {
            return;
        }

        using var ms = new MemoryStream(data, typeStart, chunkSize, writable: false);
        using var br = new BinaryReader(ms, Encoding.UTF8);

        ms.Position = 8;
        var typeId = br.ReadByte();
        var flags = br.ReadByte();
        _ = br.ReadUInt16(); // res1
        var entryCount = br.ReadUInt32();
        var entriesStart = br.ReadUInt32();

        // ResTable_config begins at offset 20; density (uint16) is at config + 16 = offset 36
        var density = 0;
        if (headerSize >= 38)
        {
            ms.Position = 36;
            density = br.ReadUInt16();
        }

        var isSparse = (flags & 0x01) != 0;
        var isOffset16 = (flags & 0x02) != 0;

        ms.Position = headerSize;
        var offsetsBase = headerSize;

        for (uint i = 0; i < entryCount; i++)
        {
            uint entryIndex = i;
            uint offset;

            if (isSparse)
            {
                if (offsetsBase + ((i + 1) * 4) > entriesStart) break;
                ms.Position = offsetsBase + (i * 4);
                entryIndex = br.ReadUInt16();
                offset = (uint)br.ReadUInt16() * 4u;
            }
            else if (isOffset16)
            {
                if (offsetsBase + ((i + 1) * 2) > entriesStart) break;
                ms.Position = offsetsBase + (i * 2);
                var raw16 = br.ReadUInt16();
                if (raw16 == 0xFFFF) continue;
                offset = (uint)raw16 * 4u;
            }
            else
            {
                if (offsetsBase + ((i + 1) * 4) > entriesStart) break;
                ms.Position = offsetsBase + (i * 4);
                offset = br.ReadUInt32();
                if (offset == 0xFFFFFFFF) continue;
            }

            var entryPos = entriesStart + offset;
            if (entryPos + 8 > chunkSize)
            {
                continue;
            }

            ms.Position = entryPos;
            var entrySize = br.ReadUInt16();
            var entryFlags = br.ReadUInt16();
            _ = br.ReadUInt32(); // key string index

            // Only simple (non-complex) entries hold a direct Res_value immediately after ResTable_entry
            if ((entryFlags & 0x0001) != 0)
            {
                continue;
            }

            var valPos = entryPos + entrySize;
            if (valPos + 8 > chunkSize)
            {
                continue;
            }

            ms.Position = valPos;
            _ = br.ReadUInt16(); // val size
            _ = br.ReadByte(); // res0
            var dataType = br.ReadByte();
            var strIdx = br.ReadUInt32();

            if (dataType == TypeString && strIdx < (uint)table.GlobalStrings.Length)
            {
                var resId = (packageId << 24) | ((uint)typeId << 16) | entryIndex;
                var valStr = table.GlobalStrings[strIdx];
                if (!string.IsNullOrEmpty(valStr))
                {
                    table.AddEntry(resId, density, valStr);
                }
            }
        }
    }

    private static string[] ReadStringPool(byte[] data, int chunkStart, int chunkSize)
    {
        if (chunkSize < 28 || chunkStart + chunkSize > data.Length)
        {
            return [];
        }

        using var ms = new MemoryStream(data, chunkStart, chunkSize, writable: false);
        using var br = new BinaryReader(ms, Encoding.UTF8);

        ms.Position = 8;
        var stringCount = br.ReadUInt32();
        _ = br.ReadUInt32(); // styleCount
        var flags = br.ReadUInt32();
        var stringsStart = br.ReadUInt32();
        _ = br.ReadUInt32(); // stylesStart

        var isUtf8 = (flags & (1u << 8)) != 0;
        var count = (int)Math.Min(stringCount, 200_000u);
        var offsets = new uint[count];
        for (var i = 0; i < count; i++)
        {
            offsets[i] = br.ReadUInt32();
        }

        var result = new string[count];
        for (var i = 0; i < count; i++)
        {
            var pos = (int)(stringsStart + offsets[i]);
            if (pos < 0 || pos >= chunkSize)
            {
                result[i] = string.Empty;
                continue;
            }

            ms.Position = pos;
            try
            {
                if (isUtf8)
                {
                    _ = ReadLength8(br); // utf16 char len
                    var byteLen = ReadLength8(br);
                    if (ms.Position + byteLen > chunkSize)
                    {
                        result[i] = string.Empty;
                        continue;
                    }

                    result[i] = Encoding.UTF8.GetString(br.ReadBytes(byteLen));
                }
                else
                {
                    var charLen = ReadLength16(br);
                    var byteLen = charLen * 2;
                    if (ms.Position + byteLen > chunkSize)
                    {
                        result[i] = string.Empty;
                        continue;
                    }

                    result[i] = Encoding.Unicode.GetString(br.ReadBytes(byteLen));
                }
            }
            catch
            {
                result[i] = string.Empty;
            }
        }

        return result;
    }

    private static int ReadLength8(BinaryReader br)
    {
        var first = br.ReadByte();
        if ((first & 0x80) != 0)
        {
            return ((first & 0x7F) << 8) | br.ReadByte();
        }

        return first;
    }

    private static int ReadLength16(BinaryReader br)
    {
        var first = br.ReadUInt16();
        if ((first & 0x8000) != 0)
        {
            return ((first & 0x7FFF) << 16) | br.ReadUInt16();
        }

        return first;
    }

    private static byte[]? HeuristicScanRasterIcon(ZipArchive zip)
    {
        ZipArchiveEntry? bestEntry = null;
        var bestScore = int.MinValue;

        foreach (var entry in zip.Entries)
        {
            if (entry.Length <= 0 || entry.Length > 2 * 1024 * 1024)
            {
                continue;
            }

            var name = entry.FullName;
            if (!name.StartsWith("res/", StringComparison.OrdinalIgnoreCase) || !IsRasterImagePath(name))
            {
                continue;
            }

            var lower = name.ToLowerInvariant();
            if (lower.EndsWith(".9.png", StringComparison.Ordinal))
            {
                continue;
            }

            var score = 0;
            if (lower.Contains("ic_launcher_round")) score += 500;
            else if (lower.Contains("ic_launcher.")) score += 480;
            else if (lower.Contains("ic_launcher_foreground")) score += 340;
            else if (lower.Contains("ic_launcher")) score += 420;
            else if (lower.Contains("launcher")) score += 360;
            else if (lower.Contains("app_icon") || lower.Contains("ic_app")) score += 340;
            else if (lower.Contains("icon")) score += 220;
            else continue;

            if (lower.Contains("xxxhdpi")) score += 90;
            else if (lower.Contains("xxhdpi")) score += 80;
            else if (lower.Contains("xhdpi")) score += 65;
            else if (lower.Contains("hdpi")) score += 50;
            else if (lower.Contains("mdpi")) score += 30;

            if (lower.Contains("mipmap")) score += 40;
            if (lower.Contains("background") || lower.Contains("monochrome") || lower.Contains("notification")) score -= 250;

            if (score > bestScore)
            {
                bestScore = score;
                bestEntry = entry;
            }
        }

        return bestEntry is not null ? ReadEntryBytes(bestEntry) : null;
    }

    private static byte[] ReadEntryBytes(ZipArchiveEntry entry)
    {
        using var s = entry.Open();
        using var ms = new MemoryStream(entry.Length > 0 && entry.Length < int.MaxValue ? (int)entry.Length : 4096);
        s.CopyTo(ms);
        return ms.ToArray();
    }
}
