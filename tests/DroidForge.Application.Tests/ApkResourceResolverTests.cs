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
