using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using Xunit;

namespace DroidForge.Application.Tests;

public sealed class PayloadZstdAndAvbTests : IDisposable
{
    private readonly string _tempDir;

    public PayloadZstdAndAvbTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "df-v82-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public void PureZstdDecoder_DecodesRealReferenceZstdFramesAndValidatesChecksum()
    {
        var v1Orig = Encoding.UTF8.GetBytes("DroidForge AOSP ZSTD vector: " + string.Concat(Enumerable.Repeat("ABCD1234", 40)));
        var v1Zst = Convert.FromBase64String(
            "KLUv/WRdAG0BAFQCRHJvaWRGb3JnZSBBT1NQIFpTVEQgdmVjdG9yOiBBQkNEMTIzNAEArZlannuo1uk=");

        Assert.Equal(v1Orig, PureZstdDecoder.Decompress(v1Zst));

        var v2Zst = Convert.FromBase64String(
            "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");

        var v2Decoded = PureZstdDecoder.Decompress(v2Zst);
        Assert.Equal(15987, v2Decoded.Length);
        Assert.Equal("1b51c42ff6de42d0a05fd8da2af39b314b9ac5d483837ec2e8567a4900afca19", Convert.ToHexStringLower(SHA256.HashData(v2Decoded)));

        // Corrupt Content_Checksum (last byte) -> throws InvalidDataException
        var corrupted = (byte[])v1Zst.Clone();
        corrupted[^1] ^= 0xFF;
        Assert.Throws<InvalidDataException>(() => PureZstdDecoder.Decompress(corrupted));
    }

    [Fact]
    public async Task PayloadZstdBzip2AndExtractor_RejectBoundsOverflowCorruptHuffmanAndCleanPartialOutputs()
    {
        // 1. Out-of-bounds dst_extents must fail cleanly and delete partial .img output (seekable and ZIP)
        var raw = new byte[4096];
        var badExtentPayload = BuildCrAuPayload(
            "init_boot",
            4096,
            [(PayloadInstallOpType.Zero, DstStartBlock: 10, Blob: [], SrcExtent: null, SrcSha: null)],
            SHA256.HashData(raw));
        var badFile = Path.Combine(_tempDir, "bad-extent.bin");
        await File.WriteAllBytesAsync(badFile, badExtentPayload);

        var badOutDir = Path.Combine(_tempDir, "out-bad-extent");
        var resExtent = await PayloadBinExtractor.ExtractPartitionsAsync(badFile, ["init_boot"], badOutDir);
        Assert.False(resExtent.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, resExtent.Error.Code);
        Assert.False(File.Exists(Path.Combine(badOutDir, "init_boot.img")));

        var badZip = Path.Combine(_tempDir, "bad-extent.zip");
        using (var zip = ZipFile.Open(badZip, ZipArchiveMode.Create))
        {
            var e = zip.CreateEntry("payload.bin", CompressionLevel.NoCompression);
            using var s = e.Open();
            await s.WriteAsync(badExtentPayload);
        }
        var badZipOutDir = Path.Combine(_tempDir, "out-bad-extent-zip");
        var resZipExtent = await PayloadBinExtractor.ExtractPartitionsAsync(badZip, ["init_boot"], badZipOutDir);
        Assert.False(resZipExtent.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, resZipExtent.Error.Code);
        Assert.False(File.Exists(Path.Combine(badZipOutDir, "init_boot.img")));

        // 2. Zstd ofSym == 31 (>int.MaxValue offset) throws InvalidDataException instead of OverflowException
        // Frame: magic 0xFD2FB528, FHD=0x20 (FCS 1B), FCS=16, BlockHdr (last=1, type=2 Compressed, size=14 -> 0x73)
        byte[] compressedBlock =
        [
            0x18, (byte)'a', (byte)'b', (byte)'c', // Raw literals length=3 ("abc")
            0x01,                                  // nbSeq = 1
            0x54,                                  // LL=RLE(1), OF=RLE(1), ML=RLE(1)
            0x00, 31, 0x00,                        // llSym=0, ofSym=31, mlSym=0
            0xFF, 0xFF, 0xFF, 0xFF, 0x80,          // Backward bitstream with 31+ high offset bits + sentinel bit
        ];
        using var zstMs = new MemoryStream();
        zstMs.Write([0x28, 0xB5, 0x2F, 0xFD, 0x20, 0x10]);
        uint blkHdr = 1u | (2u << 1) | ((uint)compressedBlock.Length << 3);
        zstMs.Write([(byte)(blkHdr & 0xFF), (byte)((blkHdr >> 8) & 0xFF), (byte)((blkHdr >> 16) & 0xFF)]);
        zstMs.Write(compressedBlock);
        Assert.Throws<InvalidDataException>(() => PureZstdDecoder.Decompress(zstMs.ToArray()));

        // 3. BZip2 initial Huffman code length > 20 throws InvalidDataException instead of IndexOutOfRangeException
        var bzBits = new List<byte>();
        void PushBits(ulong val, int count)
        {
            for (var b = count - 1; b >= 0; b--)
            {
                bzBits.Add((byte)((val >> b) & 1));
            }
        }
        PushBits(0x314159UL, 24);
        PushBits(0x265359UL, 24);
        PushBits(0, 32); // block CRC
        PushBits(0, 1);  // randomized = 0
        PushBits(0, 24); // origPtr = 0
        PushBits(0x8000, 16); // inUse16: only group 0 present
        PushBits(0x8000, 16); // group 0 bitmap: 1 symbol in use (alphaSize = 3)
        PushBits(2, 3);  // nGroups = 2
        PushBits(1, 15); // nSelectors = 1
        PushBits(0, 1);  // selector 0 unary 0
        PushBits(25, 5); // invalid initial curr = 25 (> MaxCodeLen 20)
        while (bzBits.Count % 8 != 0) bzBits.Add(0);
        using var bzMs = new MemoryStream();
        bzMs.Write("BZh1"u8);
        for (var i = 0; i < bzBits.Count; i += 8)
        {
            byte packed = 0;
            for (var k = 0; k < 8; k++) packed = (byte)((packed << 1) | bzBits[i + k]);
            bzMs.WriteByte(packed);
        }
        Assert.Throws<InvalidDataException>(() => PureBzip2Decoder.Decompress(bzMs.ToArray()));
    }

    [Fact]
    public async Task PayloadBinExtractor_ExtractsZstdOperationFromPayloadBinAndZipArchive()
    {
        var orig4096 = new byte[4096];
        var seed = Convert.FromBase64String(
            "RHJvaWRGb3JnZSBBT1NQIFpTVEQgdmVjdG9yOiBBQkNEMTIzNEFCQ0QxMjM0QUJDRDEyMzRBQkNEMTIzNEFCQ0QxMjM0QUJDRDEyMzRBQkNEMTIzNEFCQ0QxMjM0QUJDRDEyMzRBQkNEMTIzNEFCQ0QxMjM0QUJDRDEyMzRBQkNEMTIzNEFCQ0QxMjM0QUJDRDEyMzRBQkNEMTIzNEFCQ0QxMjM0QUJDRDEyMzRBQkNEMTIzNEFCQ0QxMjM0QUJDRDEyMzRBQkNEMTIzNEFCQ0QxMjM0QUJDRDEyMzRBQkNEMTIzNEFCQ0QxMjM0QUJDRDEyMzRBQkNEMTIzNEFCQ0QxMjM0QUJDRDEyMzRBQkNEMTIzNEFCQ0QxMjM0QUJDRDEyMzRBQkNEMTIzNEFCQ0QxMjM0QUJDRDEyMzRBQkNEMTIzNEFCQ0QxMjM0QUJDRDEyMzRBQkNEMTIzNEFCQ0QxMjM0");
        var zstBlob = Convert.FromBase64String(
            "KLUv/WRdAG0BAFQCRHJvaWRGb3JnZSBBT1NQIFpTVEQgdmVjdG9yOiBBQkNEMTIzNAEArZlannuo1uk=");
        // Build a Raw ZSTD frame for 4096 zero-padded block with exact 4096 uncompressed size
        // Note: build single Raw_Block Zstd frame for 4096 bytes of deterministic pattern cleanly!
        for (var i = 0; i < orig4096.Length; i++) orig4096[i] = seed[i % seed.Length];
        var rawZst4096 = BuildSingleRawZstdFrame(orig4096);
        Assert.Equal(orig4096, PureZstdDecoder.Decompress(rawZst4096));

        // Build CrAU v2 payload with ZSTD operation (type = 14) on block 0 and compressed V1 RLE ZSTD on block 1
        var payloadBytes = BuildCrAuPayload("init_boot", (ulong)orig4096.Length, [(PayloadInstallOpType.Zstd, 0, rawZst4096, null, null)], SHA256.HashData(orig4096));
        var payloadFile = Path.Combine(_tempDir, "payload.bin");
        await File.WriteAllBytesAsync(payloadFile, payloadBytes);

        var outDir = Path.Combine(_tempDir, "out-bin");
        var resBin = await PayloadBinExtractor.ExtractPartitionsAsync(payloadFile, ["init_boot"], outDir);
        Assert.True(resBin.IsSuccess);
        Assert.Equal(orig4096, await File.ReadAllBytesAsync(resBin.Value.ExtractedImagePaths["init_boot"]));

        var zipPath = Path.Combine(_tempDir, "ota.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var e = zip.CreateEntry("payload.bin", CompressionLevel.NoCompression);
            using var s = e.Open();
            await s.WriteAsync(payloadBytes);
        }

        var outZipDir = Path.Combine(_tempDir, "out-zip");
        var resZip = await PayloadBinExtractor.ExtractPartitionsAsync(zipPath, ["init_boot"], outZipDir);
        Assert.True(resZip.IsSuccess);
        Assert.Contains("init_boot", resZip.Value.VerifiedPartitions);
    }

    [Fact]
    public async Task PayloadBinExtractor_IncrementalSourceCopyRequiresBaseDirectoryAndVerifiesBaseSha256()
    {
        var baseBlock0 = Enumerable.Repeat((byte)0x5A, 4096).ToArray();
        var baseImg = new byte[8192];
        Buffer.BlockCopy(baseBlock0, 0, baseImg, 4096, 4096); // block 1 in base image

        var deltaBlock1 = Enumerable.Repeat((byte)0x7E, 4096).ToArray();
        var zstDelta = BuildSingleRawZstdFrame(deltaBlock1);

        var expectedNewImg = new byte[8192];
        Buffer.BlockCopy(baseBlock0, 0, expectedNewImg, 0, 4096); // SOURCE_COPY block 1 -> dst block 0
        Buffer.BlockCopy(deltaBlock1, 0, expectedNewImg, 4096, 4096); // ZSTD block -> dst block 1

        var payloadBytes = BuildCrAuPayload(
            "vendor_boot",
            8192,
            [
                (PayloadInstallOpType.SourceCopy, 0, [], new PayloadExtent(1, 1), SHA256.HashData(baseBlock0)),
                (PayloadInstallOpType.Zstd, 1, zstDelta, null, null),
            ],
            SHA256.HashData(expectedNewImg),
            minorVersion: 7);

        var payloadFile = Path.Combine(_tempDir, "inc_payload.bin");
        await File.WriteAllBytesAsync(payloadFile, payloadBytes);

        // 1. Fails cleanly without baseImagesDirectory
        var resNoBase = await PayloadBinExtractor.ExtractPartitionsAsync(payloadFile, ["vendor_boot"], Path.Combine(_tempDir, "out1"));
        Assert.False(resNoBase.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, resNoBase.Error.Code);

        // 2. Fails when base image src_sha256_hash mismatches
        var badBaseDir = Path.Combine(_tempDir, "bad-base");
        Directory.CreateDirectory(badBaseDir);
        await File.WriteAllBytesAsync(Path.Combine(badBaseDir, "vendor_boot.img"), new byte[8192]);
        var resBadBase = await PayloadBinExtractor.ExtractPartitionsAsync(payloadFile, ["vendor_boot"], Path.Combine(_tempDir, "out2"), badBaseDir);
        Assert.False(resBadBase.IsSuccess);
        Assert.Equal(ErrorCode.VerificationFailed, resBadBase.Error.Code);

        // 3. Succeeds cleanly with valid base image
        var goodBaseDir = Path.Combine(_tempDir, "good-base");
        Directory.CreateDirectory(goodBaseDir);
        await File.WriteAllBytesAsync(Path.Combine(goodBaseDir, "vendor_boot.img"), baseImg);
        var resOk = await PayloadBinExtractor.ExtractPartitionsAsync(payloadFile, ["vendor_boot"], Path.Combine(_tempDir, "out3"), goodBaseDir);
        Assert.True(resOk.IsSuccess);
        Assert.Contains("vendor_boot", resOk.Value.VerifiedPartitions);
        Assert.Equal(expectedNewImg, await File.ReadAllBytesAsync(resOk.Value.ExtractedImagePaths["vendor_boot"]));
    }

    [Fact]
    public async Task AvbVBMetaInspector_ParsesStandaloneAndFooterEmbeddedVbmetaWithSecurityWarnings()
    {
        var vbHeader = new byte[256];
        Encoding.ASCII.GetBytes("AVB0").CopyTo(vbHeader, 0);
        BinaryPrimitives.WriteUInt32BigEndian(vbHeader.AsSpan(4, 4), 1); // major
        BinaryPrimitives.WriteUInt32BigEndian(vbHeader.AsSpan(8, 4), 3); // minor
        BinaryPrimitives.WriteUInt32BigEndian(vbHeader.AsSpan(28, 4), (uint)AvbAlgorithmType.Sha256Rsa4096);
        BinaryPrimitives.WriteUInt64BigEndian(vbHeader.AsSpan(112, 8), 42); // rollback_index
        BinaryPrimitives.WriteUInt32BigEndian(vbHeader.AsSpan(120, 4), 0x3); // HASHTREE_DISABLED | VERIFICATION_DISABLED
        BinaryPrimitives.WriteUInt32BigEndian(vbHeader.AsSpan(124, 4), 1); // rollback_index_location
        Encoding.ASCII.GetBytes("avbtool 1.3.0").CopyTo(vbHeader, 128);

        var vbFile = Path.Combine(_tempDir, "vbmeta.img");
        await File.WriteAllBytesAsync(vbFile, vbHeader);
        var rep = await AvbVBMetaInspector.InspectFileAsync(vbFile);
        Assert.Equal("StandaloneAVB0", rep.HeaderLocationKind);
        Assert.Equal("1.3", rep.RequiredLibavbVersion);
        Assert.Equal("SHA256RSA4096", rep.AlgorithmName);
        Assert.True(rep.IsSigned);
        Assert.Equal(42UL, rep.RollbackIndex);
        Assert.True(rep.IsHashtreeDisabled);
        Assert.True(rep.IsVerificationDisabled);
        Assert.Equal(2, rep.SecurityWarnings.Count);

        // Now wrap inside a fake boot/init_boot.img with trailing 64-byte AVBf footer!
        var footer = new byte[64];
        Encoding.ASCII.GetBytes("AVBf").CopyTo(footer, 0);
        BinaryPrimitives.WriteUInt32BigEndian(footer.AsSpan(4, 4), 1);
        BinaryPrimitives.WriteUInt64BigEndian(footer.AsSpan(12, 8), 4096); // original_image_size
        BinaryPrimitives.WriteUInt64BigEndian(footer.AsSpan(20, 8), 4096); // vbmeta_offset
        BinaryPrimitives.WriteUInt64BigEndian(footer.AsSpan(28, 8), 256);

        var bootImg = new byte[4096 + 256 + 64];
        Buffer.BlockCopy(vbHeader, 0, bootImg, 4096, 256);
        Buffer.BlockCopy(footer, 0, bootImg, 4096 + 256, 64);
        var bootPath = Path.Combine(_tempDir, "init_boot.img");
        await File.WriteAllBytesAsync(bootPath, bootImg);

        var repBoot = await AvbVBMetaInspector.InspectFileAsync(bootPath);
        Assert.Equal("EmbeddedAVBfFooter", repBoot.HeaderLocationKind);
        Assert.Equal(4096L, repBoot.VbmetaOffset);
        Assert.Equal(4096L, repBoot.OriginalImageSize);
    }

    [Fact]
    public void PureXzDecoder_AndPureBzip2Decoder_VerifyCrc64Sha256AndBzip2BlockCombinedCrcs()
    {
        var raw = Encoding.UTF8.GetBytes("XZ integrity check payload for DroidForge v8.6!");
        foreach (byte checkType in new byte[] { 0x04, 0x0A })
        {
            var xzStream = BuildUncompressedXzStream(raw, checkType);
            Assert.Equal(raw, PureXzDecoder.Decompress(xzStream));

            // Flip last byte of checksum -> throws InvalidDataException
            var corrupted = (byte[])xzStream.Clone();
            corrupted[^1] ^= 0xFF;
            Assert.Throws<InvalidDataException>(() => PureXzDecoder.Decompress(corrupted));
        }

        // Canonical libbz2 stream for "DroidForge BZip2 CRC32 verification vector!"
        var bz2Valid = Convert.FromBase64String(
            "QlpoMTFBWSZTWWDPyMsAAAWfgGAAGAAdABAQL6HVACAAIiYUyeo2gmxQoAMRppo0Y9i72W1xXSe64w8kCZ4KYM+kgkBYm+w/F3JFOFCQYM/Iyw==");
        Assert.Equal(
            Encoding.ASCII.GetBytes("DroidForge BZip2 CRC32 verification vector!"),
            PureBzip2Decoder.Decompress(bz2Valid));

        // Corrupt end-of-stream Combined CRC32 (last byte) -> throws InvalidDataException
        var bz2BadCombined = (byte[])bz2Valid.Clone();
        bz2BadCombined[^1] ^= 0xFF;
        Assert.Throws<InvalidDataException>(() => PureBzip2Decoder.Decompress(bz2BadCombined));

        // Corrupt per-block CRC32 (byte 12 inside 32-bit block CRC field at bit offset 80..112) -> throws InvalidDataException
        var bz2BadBlock = (byte[])bz2Valid.Clone();
        bz2BadBlock[12] ^= 0x01;
        Assert.Throws<InvalidDataException>(() => PureBzip2Decoder.Decompress(bz2BadBlock));
    }

    private static byte[] BuildUncompressedXzStream(byte[] payload, byte checkType)
    {
        using var ms = new MemoryStream();
        ms.Write([0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00]); // XZ magic
        byte[] flags = [0x00, checkType];
        ms.Write(flags);
        var hdrCrc = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(hdrCrc, PureXzDecoder.Crc32Compute(flags));
        ms.Write(hdrCrc);

        // Block header: sizeByte=2 -> 12 bytes total (sizeByte + flags(0) + filterId(0x21) + propsLen(1) + dictProp(0x00) + pad(3) + crc32(4))
        byte[] blkHdrBody = [0x02, 0x00, 0x21, 0x01, 0x00, 0x00, 0x00, 0x00];
        ms.Write(blkHdrBody);
        var blkHdrCrc = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(blkHdrCrc, PureXzDecoder.Crc32Compute(blkHdrBody));
        ms.Write(blkHdrCrc);

        // LZMA2 uncompressed chunk (0x01) + end marker (0x00)
        using var lzma2 = new MemoryStream();
        lzma2.WriteByte(0x01);
        var u16 = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(u16, (ushort)(payload.Length - 1));
        lzma2.Write(u16);
        lzma2.Write(payload);
        lzma2.WriteByte(0x00);
        var lzma2Bytes = lzma2.ToArray();
        ms.Write(lzma2Bytes);

        var pad = (4 - (lzma2Bytes.Length & 3)) & 3;
        if (pad > 0) ms.Write(new byte[pad]);

        if (checkType == 0x04)
        {
            var c64 = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(c64, PureXzDecoder.Crc64EcmaCompute(payload));
            ms.Write(c64);
        }
        else
        {
            ms.Write(SHA256.HashData(payload));
        }

        ms.WriteByte(0x00); // Index indicator
        ms.Write([0x59, 0x5A]); // Footer magic
        return ms.ToArray();
    }

    private static byte[] BuildSingleRawZstdFrame(byte[] payload)
    {
        using var ms = new MemoryStream();
        ms.Write([0x28, 0xB5, 0x2F, 0xFD]); // Zstd magic LE
        ms.WriteByte(0x20); // Frame_Header_Descriptor: Single_Segment=1, FCS=0 (1-byte), Checksum=0 -> wait 1 byte FCS max 255, so use 4-byte FCS (fcsFlag=2 -> 0xA0)
        ms.Position -= 1;
        ms.WriteByte(0xA0); // Single_Segment=1 | FCS=2 (4 bytes LE)
        var u32 = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(u32, (uint)payload.Length);
        ms.Write(u32);
        // Raw_Block header: last=1, type=0 (Raw), size=payload.Length
        uint bh = 1u | (0u << 1) | ((uint)payload.Length << 3);
        ms.WriteByte((byte)(bh & 0xFF));
        ms.WriteByte((byte)((bh >> 8) & 0xFF));
        ms.WriteByte((byte)((bh >> 16) & 0xFF));
        ms.Write(payload);
        return ms.ToArray();
    }

    private static byte[] BuildCrAuPayload(
        string partitionName,
        ulong newSize,
        (PayloadInstallOpType Type, ulong DstStartBlock, byte[] Blob, PayloadExtent? SrcExtent, byte[]? SrcSha)[] ops,
        byte[] newPartHash,
        uint minorVersion = 0)
    {
        using var blobStream = new MemoryStream();
        var opBytesList = new List<byte[]>();

        foreach (var (type, dstBlock, blob, srcExt, srcSha) in ops)
        {
            var dataOffset = (ulong)blobStream.Position;
            if (blob.Length > 0) blobStream.Write(blob);

            using var dstExtMs = new MemoryStream();
            WriteTag(dstExtMs, 1, 0); WriteVarint(dstExtMs, dstBlock);
            WriteTag(dstExtMs, 2, 0); WriteVarint(dstExtMs, 1);

            using var opMs = new MemoryStream();
            WriteTag(opMs, 1, 0); WriteVarint(opMs, (ulong)type);
            if (blob.Length > 0)
            {
                WriteTag(opMs, 2, 0); WriteVarint(opMs, dataOffset);
                WriteTag(opMs, 3, 0); WriteVarint(opMs, (ulong)blob.Length);
                WriteBytes(opMs, 6, SHA256.HashData(blob));
            }
            if (srcExt is not null)
            {
                using var seMs = new MemoryStream();
                WriteTag(seMs, 1, 0); WriteVarint(seMs, srcExt.StartBlock);
                WriteTag(seMs, 2, 0); WriteVarint(seMs, srcExt.NumBlocks);
                WriteBytes(opMs, 4, seMs.ToArray());
            }
            WriteBytes(opMs, 5, dstExtMs.ToArray());
            if (srcSha is not null)
            {
                WriteBytes(opMs, 9, srcSha);
            }

            opBytesList.Add(opMs.ToArray());
        }

        using var infoMs = new MemoryStream();
        WriteTag(infoMs, 1, 0); WriteVarint(infoMs, newSize);
        WriteBytes(infoMs, 2, newPartHash);

        using var partMs = new MemoryStream();
        WriteBytes(partMs, 1, Encoding.UTF8.GetBytes(partitionName));
        WriteBytes(partMs, 6, infoMs.ToArray());
        foreach (var opBytes in opBytesList) WriteBytes(partMs, 8, opBytes);

        using var manMs = new MemoryStream();
        WriteTag(manMs, 3, 0); WriteVarint(manMs, 4096);
        WriteTag(manMs, 12, 0); WriteVarint(manMs, minorVersion);
        WriteBytes(manMs, 13, partMs.ToArray());
        var manifest = manMs.ToArray();

        using var finalMs = new MemoryStream();
        finalMs.Write("CrAU"u8);
        var u64 = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(u64, 2); finalMs.Write(u64);
        BinaryPrimitives.WriteUInt64BigEndian(u64, (ulong)manifest.Length); finalMs.Write(u64);
        finalMs.Write(new byte[4]); // metadata sig size = 0
        finalMs.Write(manifest);
        finalMs.Write(blobStream.ToArray());
        return finalMs.ToArray();
    }

    private static void WriteTag(Stream s, int field, int wire) => WriteVarint(s, (ulong)((field << 3) | wire));
    private static void WriteBytes(Stream s, int field, byte[] b) { WriteTag(s, field, 2); WriteVarint(s, (ulong)b.Length); s.Write(b); }
    private static void WriteVarint(Stream s, ulong v) { while (v >= 0x80) { s.WriteByte((byte)((v & 0x7F) | 0x80)); v >>= 7; } s.WriteByte((byte)v); }
}
