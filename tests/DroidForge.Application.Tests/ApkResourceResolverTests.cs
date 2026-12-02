using System.IO.Compression;
using System.Text;
using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DroidForge.Application.Tests;

public sealed class ApkResourceResolverTests : IDisposable
{
    private readonly string _cacheDir = Path.Combine(Path.GetTempPath(), "droidforge-apkres-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_cacheDir))
            {
                Directory.Delete(_cacheDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public void ExtractIconAndLabel_ResolvesObfuscatedAdaptiveIconAndLabel_FromManifestAndArsc()
    {
        var expectedIcon = "OBFUSCATED-ADAPTIVE-FOREGROUND-PNG"u8.ToArray();

        var manifest = BuildBinaryXml(
            elementName: "application",
            attributes:
            [
                ("label", 0x01010001u, (byte)0x01, 0x7f020000u),
                ("icon", 0x01010002u, (byte)0x01, 0x7f010000u)
            ]);

        var adaptiveXml = BuildBinaryXml(
            elementName: "foreground",
            attributes:
            [
                ("drawable", 0x01010199u, (byte)0x01, 0x7f010001u)
            ]);

        var arsc = BuildResourcesArsc(
            type1Strings: ["res/aB.xml", "res/cD.png"],
            type2Strings: ["Perplexity"]);

        using var apkStream = new MemoryStream();
        using (var zip = new ZipArchive(apkStream, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteZipEntry(zip, "AndroidManifest.xml", manifest);
            WriteZipEntry(zip, "resources.arsc", arsc);
            WriteZipEntry(zip, "res/aB.xml", adaptiveXml);
            WriteZipEntry(zip, "res/cD.png", expectedIcon);
        }

        apkStream.Position = 0;
        var result = ApkResourceResolver.ExtractIconAndLabel(apkStream);

        Assert.Equal("Perplexity", result.AppLabel);
        Assert.Equal(expectedIcon, result.IconBytes);
    }

    [Fact]
    public async Task GetPackageIconAndLabelAsync_FallsBackToSiblingSplitApk_WhenRasterIsInSplit()
    {
        var splitIconBytes = "SPLIT-XXHDPI-ICON-PNG"u8.ToArray();
        var manifest = BuildBinaryXml(
            elementName: "application",
            attributes:
            [
                ("label", 0x01010001u, (byte)0x01, 0x7f020000u),
                ("icon", 0x01010002u, (byte)0x01, 0x7f010000u)
            ]);
        var arsc = BuildResourcesArsc(
            type1Strings: ["res/xY.png"],
            type2Strings: ["Authenticator"]);

        byte[] baseApkBytes;
        using (var ms = new MemoryStream())
        {
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                WriteZipEntry(zip, "AndroidManifest.xml", manifest);
                WriteZipEntry(zip, "resources.arsc", arsc);
            }
            baseApkBytes = ms.ToArray();
        }

        byte[] splitApkBytes;
        using (var ms = new MemoryStream())
        {
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                WriteZipEntry(zip, "res/xY.png", splitIconBytes);
            }
            splitApkBytes = ms.ToArray();
        }

        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["/data/app/com.azure.authenticator/base.apk"] = baseApkBytes,
            ["/data/app/com.azure.authenticator/split_config.xxhdpi.apk"] = splitApkBytes
        };

        var sync = new MultiFileSyncClient(files);
        var registry = new OnlineAdbRegistry("DEV001");
        var service = new AppIconService(sync, registry, NullLogger<AppIconService>.Instance, _cacheDir);

        var pkg = AndroidPackageName.Create("com.azure.authenticator");
        var res = await service.GetPackageIconAndLabelAsync("DEV001", pkg, "/data/app/com.azure.authenticator/base.apk");

        Assert.True(res.IsSuccess);
        Assert.Equal("Authenticator", res.Value.AppLabel);
        Assert.Equal(splitIconBytes, res.Value.IconBytes);
    }

    [Fact]
    public async Task GetPackageIconAndLabelAsync_ReturnsLabel_WhenApkHasLabelWithoutRasterIcon()
    {
        var manifest = BuildBinaryXml(
            elementName: "application",
            attributes:
            [
                ("label", 0x01010001u, (byte)0x01, 0x7f020000u)
            ]);
        var arsc = BuildResourcesArsc(
            type1Strings: ["res/ic_vector.xml"],
            type2Strings: ["CamScanner"]);

        byte[] apkBytes;
        using (var ms = new MemoryStream())
        {
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                WriteZipEntry(zip, "AndroidManifest.xml", manifest);
                WriteZipEntry(zip, "resources.arsc", arsc);
            }
            apkBytes = ms.ToArray();
        }

        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["/data/app/com.intsig.camscanner/base.apk"] = apkBytes
        };

        var sync = new MultiFileSyncClient(files);
        var registry = new OnlineAdbRegistry("DEV001");
        var service = new AppIconService(sync, registry, NullLogger<AppIconService>.Instance, _cacheDir);

        var pkg = AndroidPackageName.Create("com.intsig.camscanner");
        var res = await service.GetPackageIconAndLabelAsync("DEV001", pkg, "/data/app/com.intsig.camscanner/base.apk", highPriority: true);

        Assert.True(res.IsSuccess);
        Assert.Equal("CamScanner", res.Value.AppLabel);
        Assert.Empty(res.Value.IconBytes);
    }

    [Fact]
    public void ExtractIconAndLabel_ResolvesExtensionlessPngByMagicBytes_AndArscReferenceAliases()
    {
        // Real PNG 8-byte signature + minimal body stored at extensionless path (DexGuard/AAPT2 obfuscation pattern)
        var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52 };
        var manifest = BuildBinaryXml(
            elementName: "application",
            attributes:
            [
                ("label", 0x01010001u, (byte)0x01, 0x7f020000u),
                ("icon", 0x01010002u, (byte)0x01, 0x7f010000u)
            ]);

        // 0x7f010000 is a TypeReference alias pointing to 0x7f010001 ("res/raw/aeu" without .png extension)
        var arsc = BuildTypedResourcesArsc(
            globalStrings: ["res/raw/aeu", "NBE Mobile"],
            type1Entries:
            [
                (DataType: 0x01, Data: 0x7f010001u), // alias -> 0x7f010001
                (DataType: 0x03, Data: 0u)           // string index 0 ("res/raw/aeu")
            ],
            type2Entries:
            [
                (DataType: 0x03, Data: 1u)           // string index 1 ("NBE Mobile")
            ]);

        using var apkStream = new MemoryStream();
        using (var zip = new ZipArchive(apkStream, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteZipEntry(zip, "AndroidManifest.xml", manifest);
            WriteZipEntry(zip, "resources.arsc", arsc);
            WriteZipEntry(zip, "res/raw/aeu", pngBytes);
        }

        apkStream.Position = 0;
        var result = ApkResourceResolver.ExtractIconAndLabel(apkStream);

        Assert.Equal("NBE Mobile", result.AppLabel);
        Assert.Equal(pngBytes, result.IconBytes);
    }

    [Fact]
    public void ExtractIconAndLabel_ExtractsAdaptiveVectorIconWithColorBackground_IntoDfv1Payload()
    {
        var manifest = BuildBinaryXml(
            elementName: "application",
            attributes:
            [
                ("label", 0x01010001u, (byte)0x01, 0x7f020000u),
                ("icon", 0x01010002u, (byte)0x01, 0x7f010000u)
            ]);

        var adaptiveXml = BuildNestedBinaryXml(
            [
                ("adaptive-icon", true, []),
                ("background", true, [("drawable", 0x01010199u, (byte)0x01, 0x7f010001u)]),
                ("background", false, []),
                ("foreground", true, [("drawable", 0x01010199u, (byte)0x01, 0x7f010002u)]),
                ("foreground", false, []),
                ("adaptive-icon", false, []),
            ]);

        var vectorXml = BuildNestedBinaryXml(
            [
                ("vector", true,
                [
                    ("viewportWidth", 0x01010402u, (byte)0x04, (uint)BitConverter.SingleToInt32Bits(108f)),
                    ("viewportHeight", 0x01010403u, (byte)0x04, (uint)BitConverter.SingleToInt32Bits(108f)),
                ]),
                ("path", true,
                [
                    ("fillColor", 0x01010404u, (byte)0x1du, 0xFFFFFFFFu),
                    ("pathData", 0x01010405u, (byte)0x03, 0u), // replaced by string index helper below
                ]),
                ("path", false, []),
                ("vector", false, []),
            ],
            stringOverrides: new Dictionary<string, string> { ["pathData"] = "M24,24h60v60h-60z" });

        var arsc = BuildTypedResourcesArsc(
            globalStrings: ["res/mipmap/ic_launcher.xml", "res/drawable/ic_fg.xml", "Shazam"],
            type1Entries:
            [
                (DataType: 0x03, Data: 0u),           // 0x7f010000 -> adaptive icon XML
                (DataType: 0x1d, Data: 0xFF0077FFu),  // 0x7f010001 -> #FF0077FF color
                (DataType: 0x03, Data: 1u)            // 0x7f010002 -> vector foreground XML
            ],
            type2Entries:
            [
                (DataType: 0x03, Data: 2u)            // 0x7f020000 -> "Shazam"
            ]);

        using var apkStream = new MemoryStream();
        using (var zip = new ZipArchive(apkStream, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteZipEntry(zip, "AndroidManifest.xml", manifest);
            WriteZipEntry(zip, "resources.arsc", arsc);
            WriteZipEntry(zip, "res/mipmap/ic_launcher.xml", adaptiveXml);
            WriteZipEntry(zip, "res/drawable/ic_fg.xml", vectorXml);
        }

        apkStream.Position = 0;
        var result = ApkResourceResolver.ExtractIconAndLabel(apkStream);

        Assert.Equal("Shazam", result.AppLabel);
        Assert.NotNull(result.IconBytes);
        Assert.True(ApkVectorIconCodec.IsVectorPayload(result.IconBytes));

        var decoded = ApkVectorIconCodec.Decode(result.IconBytes);
        Assert.NotNull(decoded);
        Assert.True(decoded.IsAdaptiveIcon);
        Assert.Equal(0xFF0077FFu, decoded.BackgroundColorArgb);
        Assert.Single(decoded.Layers);
        Assert.Single(decoded.Layers[0].Root.Paths);
        Assert.Equal("M24,24h60v60h-60z", decoded.Layers[0].Root.Paths[0].PathData);
        Assert.Equal(0xFFFFFFFFu, decoded.Layers[0].Root.Paths[0].FillColorArgb);
    }

    private static byte[] BuildNestedBinaryXml(
        (string Tag, bool IsStart, (string Name, uint ResId, byte ValueType, uint ValueData)[] Attrs)[] events,
        Dictionary<string, string>? stringOverrides = null)
    {
        var strings = new List<string>();
        var resMapIds = new List<uint>();

        int EnsureString(string s, uint resId = 0)
        {
            for (var i = 0; i < strings.Count; i++)
            {
                if (string.Equals(strings[i], s, StringComparison.Ordinal) && resMapIds[i] == resId)
                {
                    return i;
                }
            }

            strings.Add(s);
            resMapIds.Add(resId);
            return strings.Count - 1;
        }

        // Put attributes with resource IDs first so resMap indices align cleanly
        foreach (var ev in events)
        {
            foreach (var attr in ev.Attrs)
            {
                EnsureString(attr.Name, attr.ResId);
            }
        }

        foreach (var ev in events)
        {
            EnsureString(ev.Tag);
        }

        var overrideIndices = new Dictionary<string, uint>(StringComparer.Ordinal);
        if (stringOverrides is not null)
        {
            foreach (var kv in stringOverrides)
            {
                overrideIndices[kv.Key] = (uint)EnsureString(kv.Value);
            }
        }

        var pool = BuildStringPool(strings);

        using var resMapMs = new MemoryStream();
        using (var bw = new BinaryWriter(resMapMs))
        {
            var mapSize = 8 + resMapIds.Count * 4;
            bw.Write((ushort)0x0180);
            bw.Write((ushort)8);
            bw.Write((uint)mapSize);
            foreach (var rid in resMapIds)
            {
                bw.Write(rid);
            }
        }
        var resMap = resMapMs.ToArray();

        using var bodyMs = new MemoryStream();
        using (var bw = new BinaryWriter(bodyMs))
        {
            foreach (var ev in events)
            {
                var tagIdx = (uint)EnsureString(ev.Tag);
                if (ev.IsStart)
                {
                    var chunkSize = 36 + ev.Attrs.Length * 20;
                    bw.Write((ushort)0x0102);
                    bw.Write((ushort)16);
                    bw.Write((uint)chunkSize);
                    bw.Write(1u);
                    bw.Write(0xFFFFFFFFu);
                    bw.Write(0xFFFFFFFFu);
                    bw.Write(tagIdx);
                    bw.Write((ushort)0x0014);
                    bw.Write((ushort)0x0014);
                    bw.Write((ushort)ev.Attrs.Length);
                    bw.Write((ushort)0);
                    bw.Write((ushort)0);
                    bw.Write((ushort)0);
                    foreach (var attr in ev.Attrs)
                    {
                        var attrNameIdx = (uint)EnsureString(attr.Name, attr.ResId);
                        var valData = attr.ValueType == 0x03 && overrideIndices.TryGetValue(attr.Name, out var ov) ? ov : attr.ValueData;
                        bw.Write(0xFFFFFFFFu);
                        bw.Write(attrNameIdx);
                        bw.Write(attr.ValueType == 0x03 ? valData : 0xFFFFFFFFu);
                        bw.Write((ushort)8);
                        bw.Write((byte)0);
                        bw.Write(attr.ValueType);
                        bw.Write(valData);
                    }
                }
                else
                {
                    bw.Write((ushort)0x0103);
                    bw.Write((ushort)16);
                    bw.Write(24u);
                    bw.Write(1u);
                    bw.Write(0xFFFFFFFFu);
                    bw.Write(0xFFFFFFFFu);
                    bw.Write(tagIdx);
                }
            }
        }

        var body = bodyMs.ToArray();
        var totalSize = 8 + pool.Length + resMap.Length + body.Length;
        using var outMs = new MemoryStream(totalSize);
        using var outBw = new BinaryWriter(outMs);
        outBw.Write((ushort)0x0003);
        outBw.Write((ushort)8);
        outBw.Write((uint)totalSize);
        outBw.Write(pool);
        outBw.Write(resMap);
        outBw.Write(body);
        return outMs.ToArray();
    }

    private static byte[] BuildTypedResourcesArsc(
        string[] globalStrings,
        (byte DataType, uint Data)[] type1Entries,
        (byte DataType, uint Data)[] type2Entries)
    {
        var globalPool = BuildStringPool(globalStrings);
        var type1Chunk = BuildTypedTypeChunk(typeId: 1, type1Entries);
        var type2Chunk = BuildTypedTypeChunk(typeId: 2, type2Entries);

        var pkgHeaderSize = 288;
        var pkgTotalSize = pkgHeaderSize + type1Chunk.Length + type2Chunk.Length;
        using var pkgMs = new MemoryStream(pkgTotalSize);
        using (var bw = new BinaryWriter(pkgMs))
        {
            bw.Write((ushort)0x0200);
            bw.Write((ushort)pkgHeaderSize);
            bw.Write((uint)pkgTotalSize);
            bw.Write(0x7Fu);
            bw.Write(new byte[256]);
            bw.Write(0u);
            bw.Write(0u);
            bw.Write(0u);
            bw.Write(0u);
            bw.Write(0u);
            bw.Write(type1Chunk);
            bw.Write(type2Chunk);
        }
        var pkgBytes = pkgMs.ToArray();

        var tableTotalSize = 12 + globalPool.Length + pkgBytes.Length;
        using var tableMs = new MemoryStream(tableTotalSize);
        using var tbw = new BinaryWriter(tableMs);
        tbw.Write((ushort)0x0002);
        tbw.Write((ushort)12);
        tbw.Write((uint)tableTotalSize);
        tbw.Write(1u);
        tbw.Write(globalPool);
        tbw.Write(pkgBytes);
        return tableMs.ToArray();
    }

    private static byte[] BuildTypedTypeChunk(byte typeId, (byte DataType, uint Data)[] entries)
    {
        var headerSize = 84;
        var entriesStart = headerSize + entries.Length * 4;
        var totalSize = entriesStart + entries.Length * 16;

        using var ms = new MemoryStream(totalSize);
        using var bw = new BinaryWriter(ms);
        bw.Write((ushort)0x0201);
        bw.Write((ushort)headerSize);
        bw.Write((uint)totalSize);
        bw.Write(typeId);
        bw.Write((byte)0);
        bw.Write((ushort)0);
        bw.Write((uint)entries.Length);
        bw.Write((uint)entriesStart);
        bw.Write(64u);
        bw.Write(new byte[60]);

        for (var i = 0; i < entries.Length; i++)
        {
            bw.Write((uint)(i * 16));
        }

        foreach (var (dataType, data) in entries)
        {
            bw.Write((ushort)8);
            bw.Write((ushort)0);
            bw.Write(0u);
            bw.Write((ushort)8);
            bw.Write((byte)0);
            bw.Write(dataType);
            bw.Write(data);
        }

        return ms.ToArray();
    }

    private static void WriteZipEntry(ZipArchive zip, string name, byte[] data)
    {
        var entry = zip.CreateEntry(name);
        using var s = entry.Open();
        s.Write(data);
    }

    private static byte[] BuildStringPool(IReadOnlyList<string> strings)
    {
        // UTF-8 ResStringPool chunk (type 0x0001, headerSize 28)
        using var dataMs = new MemoryStream();
        var offsets = new uint[strings.Count];
        for (var i = 0; i < strings.Count; i++)
        {
            offsets[i] = (uint)dataMs.Position;
            var utf8 = Encoding.UTF8.GetBytes(strings[i]);
            dataMs.WriteByte((byte)strings[i].Length); // char len (<128)
            dataMs.WriteByte((byte)utf8.Length);       // byte len (<128)
            dataMs.Write(utf8);
            dataMs.WriteByte(0); // null terminator
        }
        while (dataMs.Position % 4 != 0)
        {
            dataMs.WriteByte(0);
        }

        var headerSize = 28;
        var offsetsBytes = strings.Count * 4;
        var stringsStart = headerSize + offsetsBytes;
        var totalSize = stringsStart + (int)dataMs.Position;

        using var ms = new MemoryStream(totalSize);
        using var bw = new BinaryWriter(ms);
        bw.Write((ushort)0x0001); // RES_STRING_POOL_TYPE
        bw.Write((ushort)headerSize);
        bw.Write((uint)totalSize);
        bw.Write((uint)strings.Count);
        bw.Write(0u);             // styleCount
        bw.Write(1u << 8);        // UTF8_FLAG
        bw.Write((uint)stringsStart);
        bw.Write(0u);             // stylesStart
        foreach (var off in offsets)
        {
            bw.Write(off);
        }
        bw.Write(dataMs.ToArray());
        return ms.ToArray();
    }

    private static byte[] BuildBinaryXml(string elementName, (string Name, uint ResId, byte ValueType, uint ValueData)[] attributes)
    {
        var strings = new List<string> { elementName };
        foreach (var attr in attributes)
        {
            strings.Add(attr.Name);
        }

        var pool = BuildStringPool(strings);

        // ResourceMap chunk (type 0x0180): maps string indices 1..N to Android attr resource IDs
        using var resMapMs = new MemoryStream();
        using (var bw = new BinaryWriter(resMapMs))
        {
            var mapSize = 8 + strings.Count * 4;
            bw.Write((ushort)0x0180);
            bw.Write((ushort)8);
            bw.Write((uint)mapSize);
            bw.Write(0u); // index 0 (elementName) has no resource id
            foreach (var attr in attributes)
            {
                bw.Write(attr.ResId);
            }
        }
        var resMap = resMapMs.ToArray();

        // StartElement chunk (type 0x0102): header 16 + ext 20 + attrs (20 * count)
        using var elemMs = new MemoryStream();
        using (var bw = new BinaryWriter(elemMs))
        {
            var chunkSize = 36 + attributes.Length * 20;
            bw.Write((ushort)0x0102);
            bw.Write((ushort)16);
            bw.Write((uint)chunkSize);
            bw.Write(1u); // lineNumber
            bw.Write(0xFFFFFFFFu); // comment
            bw.Write(0xFFFFFFFFu); // ns
            bw.Write(0u); // name index (elementName)
            bw.Write((ushort)0x0014); // attributeStart
            bw.Write((ushort)0x0014); // attributeSize
            bw.Write((ushort)attributes.Length);
            bw.Write((ushort)0); // idIndex
            bw.Write((ushort)0); // classIndex
            bw.Write((ushort)0); // styleIndex

            for (var i = 0; i < attributes.Length; i++)
            {
                bw.Write(0xFFFFFFFFu); // ns
                bw.Write((uint)(i + 1)); // attr name index
                bw.Write(0xFFFFFFFFu); // rawValue
                bw.Write((ushort)8);   // Res_value.size
                bw.Write((byte)0);     // res0
                bw.Write(attributes[i].ValueType);
                bw.Write(attributes[i].ValueData);
            }
        }
        var elem = elemMs.ToArray();

        var totalSize = 8 + pool.Length + resMap.Length + elem.Length;
        using var outMs = new MemoryStream(totalSize);
        using var outBw = new BinaryWriter(outMs);
        outBw.Write((ushort)0x0003); // RES_XML_TYPE
        outBw.Write((ushort)8);
        outBw.Write((uint)totalSize);
        outBw.Write(pool);
        outBw.Write(resMap);
        outBw.Write(elem);
        return outMs.ToArray();
    }

    private static byte[] BuildResourcesArsc(string[] type1Strings, string[] type2Strings)
    {
        var globalStrings = new List<string>();
        globalStrings.AddRange(type1Strings);
        globalStrings.AddRange(type2Strings);
        var globalPool = BuildStringPool(globalStrings);

        var type1Chunk = BuildTypeChunk(typeId: 1, globalStartIndex: 0, count: type1Strings.Length);
        var type2Chunk = BuildTypeChunk(typeId: 2, globalStartIndex: type1Strings.Length, count: type2Strings.Length);

        var pkgHeaderSize = 288;
        var pkgTotalSize = pkgHeaderSize + type1Chunk.Length + type2Chunk.Length;

        using var pkgMs = new MemoryStream(pkgTotalSize);
        using (var bw = new BinaryWriter(pkgMs))
        {
            bw.Write((ushort)0x0200); // RES_TABLE_PACKAGE_TYPE
            bw.Write((ushort)pkgHeaderSize);
            bw.Write((uint)pkgTotalSize);
            bw.Write(0x7Fu); // package id
            bw.Write(new byte[256]); // package name (128 UTF-16 chars)
            bw.Write(0u); // typeStrings offset
            bw.Write(0u); // lastPublicType
            bw.Write(0u); // keyStrings offset
            bw.Write(0u); // lastPublicKey
            bw.Write(0u); // typeIdOffset
            bw.Write(type1Chunk);
            bw.Write(type2Chunk);
        }
        var pkgBytes = pkgMs.ToArray();

        var tableTotalSize = 12 + globalPool.Length + pkgBytes.Length;
        using var tableMs = new MemoryStream(tableTotalSize);
        using var tbw = new BinaryWriter(tableMs);
        tbw.Write((ushort)0x0002); // RES_TABLE_TYPE
        tbw.Write((ushort)12);
        tbw.Write((uint)tableTotalSize);
        tbw.Write(1u); // packageCount
        tbw.Write(globalPool);
        tbw.Write(pkgBytes);
        return tableMs.ToArray();
    }

    private static byte[] BuildTypeChunk(byte typeId, int globalStartIndex, int count)
    {
        // RES_TABLE_TYPE_TYPE: headerSize 84 (minimal config), entryOffsets (4 * count), entries (16 bytes each: 8-byte ResTable_entry + 8-byte Res_value)
        var headerSize = 84;
        var entriesStart = headerSize + count * 4;
        var totalSize = entriesStart + count * 16;

        using var ms = new MemoryStream(totalSize);
        using var bw = new BinaryWriter(ms);
        bw.Write((ushort)0x0201); // RES_TABLE_TYPE_TYPE
        bw.Write((ushort)headerSize);
        bw.Write((uint)totalSize);
        bw.Write(typeId);
        bw.Write((byte)0);        // flags (dense 32-bit offsets)
        bw.Write((ushort)0);      // res1
        bw.Write((uint)count);    // entryCount
        bw.Write((uint)entriesStart);
        // ResTable_config (64 bytes minimum: size=64 followed by zeros)
        bw.Write(64u);
        bw.Write(new byte[60]);

        for (var i = 0; i < count; i++)
        {
            bw.Write((uint)(i * 16));
        }

        for (var i = 0; i < count; i++)
        {
            bw.Write((ushort)8); // ResTable_entry.size
            bw.Write((ushort)0); // flags
            bw.Write(0u);        // key string index
            bw.Write((ushort)8); // Res_value.size
            bw.Write((byte)0);   // res0
            bw.Write((byte)0x03);// TYPE_STRING
            bw.Write((uint)(globalStartIndex + i));
        }

        return ms.ToArray();
    }

    private sealed class MultiFileSyncClient(Dictionary<string, byte[]> files) : IAdbSyncClient
    {
        public Task<Result<AdbSyncCapabilities>> GetCapabilitiesAsync(DeviceSerial serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AdbSyncCapabilities>.Success(new AdbSyncCapabilities(true, true, false, new HashSet<string>())));

        public Task<Result<AdbSyncEntry>> StatAsync(DeviceSerial serial, RemotePath path, bool followSymlinks = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(files.TryGetValue(path.Value, out var data)
                ? Result<AdbSyncEntry>.Success(new AdbSyncEntry { Name = path.FileName, FullPath = path.Value, Mode = AdbSyncEntry.RegularFileMode | 0x1A4u, Size = data.Length, IsProtocolV2 = true })
                : Result<AdbSyncEntry>.Success(new AdbSyncEntry { Name = path.FileName, FullPath = path.Value, Mode = 0, Errno = 2 }));

        public Task<Result<IReadOnlyList<AdbSyncEntry>>> ListDirectoryAsync(DeviceSerial serial, RemotePath path, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AdbSyncEntry>>.Success([]));

        public Task<Result<long>> SendFileAsync(DeviceSerial serial, Stream localSource, long? totalBytes, RemotePath remoteDestination, uint unixMode = 0x81A4, DateTimeOffset? modifiedAt = null, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<long>.Failure(ErrorCode.ValidationFailed, "Unused"));

        public async Task<Result<long>> ReceiveFileAsync(DeviceSerial serial, RemotePath remoteSource, Stream localDestination, long? expectedTotalBytes = null, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            if (!files.TryGetValue(remoteSource.Value, out var data))
            {
                return Result<long>.Failure(ErrorCode.CommandFailed, "Not found");
            }

            await localDestination.WriteAsync(data, cancellationToken).ConfigureAwait(false);
            return Result<long>.Success(data.Length);
        }
    }

    private sealed class OnlineAdbRegistry(string serial) : IDeviceRegistry
    {
        private readonly AndroidDevice _device = new()
        {
            Serial = serial,
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
        };
        public IReadOnlyList<AndroidDevice> Devices => [_device];
        public AndroidDevice? SelectedDevice => _device;
        public ConnectionState ConnectionState { get; } = new() { AdbTool = ToolInfo.NotChecked(ToolKind.Adb), FastbootTool = ToolInfo.NotChecked(ToolKind.Fastboot) };
        public IReadOnlyList<DeviceSession> Sessions => [];
        public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices => [];
        public event EventHandler? StateChanged { add { } remove { } }
        public void SelectDevice(string? serial1) { }
        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<AndroidDevice>>.Success(Devices));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
    }
}
