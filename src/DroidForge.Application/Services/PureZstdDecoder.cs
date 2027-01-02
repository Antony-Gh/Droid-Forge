using System.Buffers.Binary;
using System.Numerics;

namespace DroidForge.Application.Services;

/// <summary>
/// Zero-dependency pure-.NET RFC 8878 Zstandard (<c>.zst</c> / AOSP <c>REPLACE_ZSTD</c>) frame decompressor
/// supporting raw, RLE, and compressed blocks, 1-stream and 4-stream Huffman literals, predefined/custom/RLE
/// FSE sequence tables, repeat offsets, and XXH64 frame content checksum verification.
/// </summary>
public static class PureZstdDecoder
{
    public const uint FrameMagic = 0xFD2FB528u;
    private const uint SkippableMagicMin = 0x184D2A50u;
    private const uint SkippableMagicMax = 0x184D2A5Fu;
    public const int DefaultMaxOutputBytes = 128 * 1024 * 1024;

    private static readonly int[] DefaultLlDist =
    [
        4, 3, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 1, 1, 1,
        2, 2, 2, 2, 2, 2, 2, 2, 2, 3, 2, 1, 1, 1, 1, 1,
        -1, -1, -1, -1,
    ];

    private static readonly int[] DefaultMlDist =
    [
        1, 4, 3, 2, 2, 2, 2, 2, 2, 1, 1, 1, 1, 1, 1, 1,
        1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1,
        1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, -1, -1,
        -1, -1, -1, -1, -1,
    ];

    private static readonly int[] DefaultOfDist =
    [
        1, 1, 1, 1, 1, 1, 2, 2, 2, 1, 1, 1, 1, 1, 1, 1,
        1, 1, 1, 1, 1, 1, 1, 1, -1, -1, -1, -1, -1,
    ];

    private static readonly (int BaseValue, int Bits)[] LlDecodeTable =
    [
        (0, 0), (1, 0), (2, 0), (3, 0), (4, 0), (5, 0), (6, 0), (7, 0),
        (8, 0), (9, 0), (10, 0), (11, 0), (12, 0), (13, 0), (14, 0), (15, 0),
        (16, 1), (18, 1), (20, 1), (22, 1), (24, 2), (28, 2), (32, 3), (40, 3),
        (48, 4), (64, 6), (128, 7), (256, 8), (512, 9), (1024, 10), (2048, 11), (4096, 12),
        (8192, 13), (16384, 14), (32768, 15), (65536, 16),
    ];

    private static readonly (int BaseValue, int Bits)[] MlDecodeTable =
    [
        (3, 0), (4, 0), (5, 0), (6, 0), (7, 0), (8, 0), (9, 0), (10, 0),
        (11, 0), (12, 0), (13, 0), (14, 0), (15, 0), (16, 0), (17, 0), (18, 0),
        (19, 0), (20, 0), (21, 0), (22, 0), (23, 0), (24, 0), (25, 0), (26, 0),
        (27, 0), (28, 0), (29, 0), (30, 0), (31, 0), (32, 0), (33, 0), (34, 0),
        (35, 1), (37, 1), (39, 1), (41, 1), (43, 2), (47, 2), (51, 3), (59, 3),
        (67, 4), (83, 4), (99, 5), (131, 7), (259, 8), (515, 9), (1027, 10), (2051, 11),
        (4099, 12), (8195, 13), (16387, 14), (32771, 15), (65539, 16),
    ];

    private static readonly FseTable DefaultLlTable = BuildFseTable(DefaultLlDist, 6);
    private static readonly FseTable DefaultMlTable = BuildFseTable(DefaultMlDist, 6);
    private static readonly FseTable DefaultOfTable = BuildFseTable(DefaultOfDist, 5);

    public static byte[] Decompress(ReadOnlySpan<byte> compressed, int maxOutputBytes = DefaultMaxOutputBytes)
    {
        if (compressed.Length < 4)
        {
            throw new InvalidDataException("Truncated Zstandard stream.");
        }

        using var output = new MemoryStream();
        var pos = 0;
        var decodedAnyFrame = false;

        while (pos < compressed.Length)
        {
            if (pos + 4 > compressed.Length)
            {
                throw new InvalidDataException("Trailing truncated bytes after Zstandard frame.");
            }

            var magic = BinaryPrimitives.ReadUInt32LittleEndian(compressed.Slice(pos, 4));
            if (magic is >= SkippableMagicMin and <= SkippableMagicMax)
            {
                if (pos + 8 > compressed.Length)
                {
                    throw new InvalidDataException("Truncated Zstandard skippable frame header.");
                }

                var skipLen = BinaryPrimitives.ReadUInt32LittleEndian(compressed.Slice(pos + 4, 4));
                pos += 8;
                if (skipLen > (uint)(compressed.Length - pos))
                {
                    throw new InvalidDataException("Truncated Zstandard skippable frame payload.");
                }

                pos += (int)skipLen;
                decodedAnyFrame = true;
                continue;
            }

            if (magic != FrameMagic)
            {
                throw new InvalidDataException($"Invalid Zstandard magic number: 0x{magic:X8}.");
            }

            pos = DecodeFrame(compressed, pos + 4, output, maxOutputBytes);
            decodedAnyFrame = true;
        }

        if (!decodedAnyFrame)
        {
            throw new InvalidDataException("Empty Zstandard payload.");
        }

        return output.ToArray();
    }

    private static int DecodeFrame(ReadOnlySpan<byte> data, int pos, MemoryStream totalOutput, int maxOutputBytes)
    {
        if (pos >= data.Length)
        {
            throw new InvalidDataException("Truncated Zstandard frame header descriptor.");
        }

        var fhd = data[pos++];
        var fcsFlag = (fhd >> 6) & 0x3;
        var singleSegment = ((fhd >> 5) & 0x1) != 0;
        var unusedBit = (fhd >> 4) & 0x1;
        var reservedBit = (fhd >> 3) & 0x1;
        var contentChecksumFlag = ((fhd >> 2) & 0x1) != 0;
        var dictIdFlag = fhd & 0x3;

        if (unusedBit != 0 || reservedBit != 0)
        {
            throw new InvalidDataException("Unsupported reserved flag bit set in Zstandard Frame_Header_Descriptor.");
        }

        var dictIdSize = dictIdFlag switch { 0 => 0, 1 => 1, 2 => 2, _ => 4 };
        var fcsSize = fcsFlag switch
        {
            0 => singleSegment ? 1 : 0,
            1 => 2,
            2 => 4,
            _ => 8,
        };

        var windowSize = 0L;
        if (!singleSegment)
        {
            if (pos >= data.Length)
            {
                throw new InvalidDataException("Truncated Zstandard Window_Descriptor.");
            }

            var wd = data[pos++];
            var exp = wd >> 3;
            var mantissa = wd & 0x7;
            var winBase = 1L << (10 + exp);
            windowSize = winBase + (winBase >> 3) * mantissa;
        }

        if (pos + dictIdSize + fcsSize > data.Length)
        {
            throw new InvalidDataException("Truncated Zstandard frame header fields.");
        }

        var dictId = dictIdSize switch
        {
            0 => 0u,
            1 => data[pos],
            2 => BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos, 2)),
            _ => BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos, 4)),
        };
        if (dictId != 0)
        {
            throw new NotSupportedException($"External Zstandard Dictionary_ID (0x{dictId:X}) is not supported.");
        }
        pos += dictIdSize;

        ulong? frameContentSize = null;
        if (fcsSize > 0)
        {
            frameContentSize = fcsSize switch
            {
                1 => data[pos],
                2 => (ulong)BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos, 2)) + 256UL,
                4 => BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos, 4)),
                _ => BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(pos, 8)),
            };
            pos += fcsSize;
        }

        if (frameContentSize is { } fcs && fcs > (ulong)maxOutputBytes)
        {
            throw new InvalidDataException($"Declared Zstandard Frame_Content_Size ({fcs:N0} B) exceeds safety cap.");
        }

        if (singleSegment && frameContentSize is { } ssSize)
        {
            windowSize = (long)Math.Min(ssSize, 128UL * 1024 * 1024);
        }
        else if (windowSize <= 0 || windowSize > 128L * 1024 * 1024)
        {
            windowSize = Math.Clamp(windowSize, 1024, 128L * 1024 * 1024);
        }

        var frameBuf = new List<byte>(frameContentSize is > 0 and <= 16 * 1024 * 1024 ? (int)frameContentSize.Value : 4096);
        HuffmanTable? lastHuffman = null;
        FseTable? lastLl = null;
        FseTable? lastOf = null;
        FseTable? lastMl = null;
        var repeatOffsets = new[] { 1, 4, 8 };

        while (true)
        {
            if (pos + 3 > data.Length)
            {
                throw new InvalidDataException("Truncated Zstandard block header.");
            }

            uint bh = (uint)(data[pos] | (data[pos + 1] << 8) | (data[pos + 2] << 16));
            pos += 3;

            var lastBlock = (bh & 0x1) != 0;
            var blockType = (int)((bh >> 1) & 0x3);
            var blockSize = (int)(bh >> 3);

            if (blockType == 3)
            {
                throw new InvalidDataException("Reserved Zstandard block type (3) encountered.");
            }

            var blockCap = (int)Math.Min(Math.Max(windowSize, 128 * 1024), 128 * 1024);
            if (blockType == 0)
            {
                if (pos + blockSize > data.Length)
                {
                    throw new InvalidDataException("Truncated Zstandard raw block.");
                }

                EnsureCapacity(totalOutput.Length + frameBuf.Count + blockSize, maxOutputBytes);
                frameBuf.AddRange(data.Slice(pos, blockSize));
                pos += blockSize;
            }
            else if (blockType == 1)
            {
                if (pos >= data.Length)
                {
                    throw new InvalidDataException("Truncated Zstandard RLE block.");
                }

                var b = data[pos++];
                EnsureCapacity(totalOutput.Length + frameBuf.Count + blockSize, maxOutputBytes);
                for (var i = 0; i < blockSize; i++)
                {
                    frameBuf.Add(b);
                }
            }
            else
            {
                if (blockSize > blockCap || pos + blockSize > data.Length)
                {
                    throw new InvalidDataException("Invalid or truncated Zstandard compressed block.");
                }

                var blockSpan = data.Slice(pos, blockSize);
                pos += blockSize;
                DecodeCompressedBlock(
                    blockSpan,
                    frameBuf,
                    totalOutput.Length,
                    maxOutputBytes,
                    ref lastHuffman,
                    ref lastLl,
                    ref lastOf,
                    ref lastMl,
                    repeatOffsets);
            }

            if (lastBlock)
            {
                break;
            }
        }

        if (frameContentSize is { } expectedSize && (ulong)frameBuf.Count != expectedSize)
        {
            throw new InvalidDataException($"Zstandard decoded size ({frameBuf.Count}) mismatches Frame_Content_Size ({expectedSize}).");
        }

        var frameBytes = frameBuf.ToArray();
        if (contentChecksumFlag)
        {
            if (pos + 4 > data.Length)
            {
                throw new InvalidDataException("Truncated Zstandard Content_Checksum.");
            }

            var expectedChecksum = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos, 4));
            pos += 4;
            var actualChecksum = (uint)(ComputeXxHash64(frameBytes) & 0xFFFF_FFFFUL);
            if (actualChecksum != expectedChecksum)
            {
                throw new InvalidDataException($"Zstandard XXH64 checksum mismatch (expected 0x{expectedChecksum:X8}, computed 0x{actualChecksum:X8}).");
            }
        }

        totalOutput.Write(frameBytes, 0, frameBytes.Length);
        return pos;
    }

    private static void DecodeCompressedBlock(
        ReadOnlySpan<byte> block,
        List<byte> frameBuf,
        long totalSoFar,
        int maxOutputBytes,
        ref HuffmanTable? lastHuffman,
        ref FseTable? lastLl,
        ref FseTable? lastOf,
        ref FseTable? lastMl,
        int[] repeatOffsets)
    {
        var (literals, litEndPos) = DecodeLiteralsSection(block, ref lastHuffman);
        var seqSpan = block[litEndPos..];
        if (seqSpan.Length == 0)
        {
            EnsureCapacity(totalSoFar + frameBuf.Count + literals.Length, maxOutputBytes);
            frameBuf.AddRange(literals);
            return;
        }

        var sp = 0;
        var nbSeqByte = seqSpan[sp++];
        int numSequences;
        if (nbSeqByte == 0)
        {
            numSequences = 0;
        }
        else if (nbSeqByte < 128)
        {
            numSequences = nbSeqByte;
        }
        else if (nbSeqByte < 255)
        {
            if (sp >= seqSpan.Length) throw new InvalidDataException("Truncated Zstandard Number_of_Sequences.");
            numSequences = ((nbSeqByte - 0x80) << 8) + seqSpan[sp++];
        }
        else
        {
            if (sp + 2 > seqSpan.Length) throw new InvalidDataException("Truncated Zstandard 3-byte Number_of_Sequences.");
            numSequences = seqSpan[sp] + (seqSpan[sp + 1] << 8) + 0x7F00;
            sp += 2;
        }

        if (numSequences == 0)
        {
            EnsureCapacity(totalSoFar + frameBuf.Count + literals.Length, maxOutputBytes);
            frameBuf.AddRange(literals);
            return;
        }

        if (sp >= seqSpan.Length)
        {
            throw new InvalidDataException("Truncated Zstandard Symbol_Compression_Modes.");
        }

        var modes = seqSpan[sp++];
        if ((modes & 0x3) != 0)
        {
            throw new InvalidDataException("Reserved bit in Symbol_Compression_Modes must be 0.");
        }

        var llMode = (modes >> 6) & 0x3;
        var ofMode = (modes >> 4) & 0x3;
        var mlMode = (modes >> 2) & 0x3;

        var llTable = ResolveSeqFseTable(llMode, seqSpan, ref sp, DefaultLlTable, ref lastLl, maxSymbol: 35, maxAccuracyLog: 9);
        var ofTable = ResolveSeqFseTable(ofMode, seqSpan, ref sp, DefaultOfTable, ref lastOf, maxSymbol: 31, maxAccuracyLog: 8);
        var mlTable = ResolveSeqFseTable(mlMode, seqSpan, ref sp, DefaultMlTable, ref lastMl, maxSymbol: 52, maxAccuracyLog: 9);

        var bits = new ReverseBitReader(seqSpan[sp..]);
        var llState = (int)bits.ReadBits(llTable.AccuracyLog);
        var ofState = (int)bits.ReadBits(ofTable.AccuracyLog);
        var mlState = (int)bits.ReadBits(mlTable.AccuracyLog);

        var litCursor = 0;
        for (var i = 0; i < numSequences; i++)
        {
            var llSym = llTable.Symbols[llState];
            var ofSym = ofTable.Symbols[ofState];
            var mlSym = mlTable.Symbols[mlState];

            if (llSym >= LlDecodeTable.Length || mlSym >= MlDecodeTable.Length || ofSym > 31)
            {
                throw new InvalidDataException("Out-of-range Zstandard sequence symbol.");
            }

            // RFC 8878 §3.1.1.3.2: extra bits are read Offset -> Match_Length -> Literals_Length.
            var offsetRaw = ofSym == 0 ? 1UL : (1UL << ofSym) + bits.ReadBits(ofSym);
            var (mlBase, mlExtraBits) = MlDecodeTable[mlSym];
            var matchLen = mlBase + (int)bits.ReadBits(mlExtraBits);
            var (llBase, llExtraBits) = LlDecodeTable[llSym];
            var litLen = llBase + (int)bits.ReadBits(llExtraBits);

            if (i < numSequences - 1)
            {
                var llBits = llTable.NumBits[llState];
                var mlBits = mlTable.NumBits[mlState];
                var ofBits = ofTable.NumBits[ofState];

                llState = llTable.NextStateBase[llState] + (int)bits.ReadBits(llBits);
                mlState = mlTable.NextStateBase[mlState] + (int)bits.ReadBits(mlBits);
                ofState = ofTable.NextStateBase[ofState] + (int)bits.ReadBits(ofBits);
            }

            if (litCursor + litLen > literals.Length)
            {
                throw new InvalidDataException("Zstandard sequence literalsLength exceeds literals buffer.");
            }

            EnsureCapacity(totalSoFar + frameBuf.Count + litLen + matchLen, maxOutputBytes);
            if (litLen > 0)
            {
                frameBuf.AddRange(literals.AsSpan(litCursor, litLen));
                litCursor += litLen;
            }

            int actualOffset;
            if (offsetRaw > 3)
            {
                var rawDistance = offsetRaw - 3;
                if (rawDistance > int.MaxValue || rawDistance > (ulong)frameBuf.Count)
                {
                    throw new InvalidDataException($"Zstandard match offset ({rawDistance}) precedes start of frame or exceeds limit.");
                }

                actualOffset = (int)rawDistance;
                repeatOffsets[2] = repeatOffsets[1];
                repeatOffsets[1] = repeatOffsets[0];
                repeatOffsets[0] = actualOffset;
            }
            else
            {
                var repIdx = (int)offsetRaw - 1;
                if (litLen == 0)
                {
                    repIdx++;
                }

                if (repIdx == 0)
                {
                    actualOffset = repeatOffsets[0];
                }
                else
                {
                    if (repIdx == 3)
                    {
                        actualOffset = repeatOffsets[0] - 1;
                        if (actualOffset <= 0) throw new InvalidDataException("Invalid Zstandard repeat offset <= 0.");
                    }
                    else
                    {
                        actualOffset = repeatOffsets[repIdx];
                    }

                    if (repIdx >= 2)
                    {
                        repeatOffsets[2] = repeatOffsets[1];
                    }
                    repeatOffsets[1] = repeatOffsets[0];
                    repeatOffsets[0] = actualOffset;
                }
            }

            if (actualOffset <= 0 || actualOffset > frameBuf.Count)
            {
                throw new InvalidDataException($"Zstandard match offset ({actualOffset}) precedes start of frame.");
            }

            for (var m = 0; m < matchLen; m++)
            {
                frameBuf.Add(frameBuf[frameBuf.Count - actualOffset]);
            }
        }

        var remLit = literals.Length - litCursor;
        if (remLit > 0)
        {
            EnsureCapacity(totalSoFar + frameBuf.Count + remLit, maxOutputBytes);
            frameBuf.AddRange(literals.AsSpan(litCursor, remLit));
        }
    }

    private static FseTable ResolveSeqFseTable(
        int mode,
        ReadOnlySpan<byte> seqSpan,
        ref int sp,
        FseTable defaultTable,
        ref FseTable? lastTable,
        int maxSymbol,
        int maxAccuracyLog)
    {
        FseTable resolved = mode switch
        {
            0 => defaultTable,
            1 => sp < seqSpan.Length ? BuildRleFseTable(seqSpan[sp++]) : throw new InvalidDataException("Truncated RLE FSE table symbol."),
            2 => ReadFseTable(seqSpan, ref sp, maxSymbol, maxAccuracyLog),
            _ => lastTable ?? throw new InvalidDataException("Zstandard Repeat_Mode referenced before any sequence FSE table was defined."),
        };

        lastTable = resolved;
        return resolved;
    }

    private static (byte[] Literals, int Consumed) DecodeLiteralsSection(
        ReadOnlySpan<byte> block,
        ref HuffmanTable? lastHuffman)
    {
        if (block.Length == 0)
        {
            throw new InvalidDataException("Empty Zstandard compressed block.");
        }

        var hdr0 = block[0];
        var litBlockType = hdr0 & 0x3;
        var sizeFormat = (hdr0 >> 2) & 0x3;

        if (litBlockType is 0 or 1) // Raw or RLE literals
        {
            int regSize;
            int hdrLen;
            if ((sizeFormat & 0x1) == 0)
            {
                regSize = hdr0 >> 3;
                hdrLen = 1;
            }
            else if (sizeFormat == 1)
            {
                if (block.Length < 2) throw new InvalidDataException("Truncated 2-byte literals header.");
                regSize = (hdr0 >> 4) + (block[1] << 4);
                hdrLen = 2;
            }
            else
            {
                if (block.Length < 3) throw new InvalidDataException("Truncated 3-byte literals header.");
                regSize = (hdr0 >> 4) + (block[1] << 4) + (block[2] << 12);
                hdrLen = 3;
            }

            if (litBlockType == 0)
            {
                if (hdrLen + regSize > block.Length) throw new InvalidDataException("Truncated raw literals.");
                return (block.Slice(hdrLen, regSize).ToArray(), hdrLen + regSize);
            }
            else
            {
                if (hdrLen >= block.Length) throw new InvalidDataException("Truncated RLE literal byte.");
                var outArr = new byte[regSize];
                Array.Fill(outArr, block[hdrLen]);
                return (outArr, hdrLen + 1);
            }
        }

        // Compressed or Treeless Huffman literals
        int regeneratedSize;
        int compressedSize;
        bool singleStream;
        int p;

        if (sizeFormat == 0 || sizeFormat == 1)
        {
            singleStream = sizeFormat == 0;
            if (block.Length < 3) throw new InvalidDataException("Truncated compressed literals header (3B).");
            uint v = (uint)(block[0] | (block[1] << 8) | (block[2] << 16));
            regeneratedSize = (int)((v >> 4) & 0x3FF);
            compressedSize = (int)((v >> 14) & 0x3FF);
            p = 3;
        }
        else if (sizeFormat == 2)
        {
            singleStream = false;
            if (block.Length < 4) throw new InvalidDataException("Truncated compressed literals header (4B).");
            uint v = (uint)(block[0] | (block[1] << 8) | (block[2] << 16) | (block[3] << 24));
            regeneratedSize = (int)((v >> 4) & 0x3FFF);
            compressedSize = (int)((v >> 18) & 0x3FFF);
            p = 4;
        }
        else
        {
            singleStream = false;
            if (block.Length < 5) throw new InvalidDataException("Truncated compressed literals header (5B).");
            uint v = (uint)(block[0] | (block[1] << 8) | (block[2] << 16) | (block[3] << 24));
            regeneratedSize = (int)((v >> 4) & 0x3FFFF);
            compressedSize = (int)(((v >> 22) & 0x3FF) | ((uint)block[4] << 10));
            p = 5;
        }

        if (p + compressedSize > block.Length)
        {
            throw new InvalidDataException("Compressed literals size exceeds block size.");
        }

        var payloadEnd = p + compressedSize;
        HuffmanTable huff;
        if (litBlockType == 2)
        {
            var treeEnd = ReadHuffmanWeights(block[p..payloadEnd], out var weights);
            huff = BuildHuffmanTable(weights);
            lastHuffman = huff;
            p += treeEnd;
        }
        else
        {
            huff = lastHuffman ?? throw new InvalidDataException("Treeless literals block encountered before any Huffman table was defined.");
        }

        var literals = new byte[regeneratedSize];
        var streamData = block[p..payloadEnd];
        if (singleStream)
        {
            DecodeHuffmanStream(streamData, huff, literals);
        }
        else
        {
            if (streamData.Length < 6) throw new InvalidDataException("Truncated 4-stream Huffman jump table.");
            var s1 = BinaryPrimitives.ReadUInt16LittleEndian(streamData[0..2]);
            var s2 = BinaryPrimitives.ReadUInt16LittleEndian(streamData[2..4]);
            var s3 = BinaryPrimitives.ReadUInt16LittleEndian(streamData[4..6]);
            var offset = 6;
            if (offset + s1 + s2 + s3 > streamData.Length) throw new InvalidDataException("Invalid 4-stream Huffman jump sizes.");

            var q = (regeneratedSize + 3) / 4;
            DecodeHuffmanStream(streamData.Slice(offset, s1), huff, literals.AsSpan(0, Math.Min(q, regeneratedSize)));
            offset += s1;
            var q2Start = Math.Min(q, regeneratedSize);
            var q2Len = Math.Min(q, regeneratedSize - q2Start);
            DecodeHuffmanStream(streamData.Slice(offset, s2), huff, literals.AsSpan(q2Start, q2Len));
            offset += s2;
            var q3Start = Math.Min(2 * q, regeneratedSize);
            var q3Len = Math.Min(q, regeneratedSize - q3Start);
            DecodeHuffmanStream(streamData.Slice(offset, s3), huff, literals.AsSpan(q3Start, q3Len));
            offset += s3;
            var q4Start = Math.Min(3 * q, regeneratedSize);
            var q4Len = regeneratedSize - q4Start;
            DecodeHuffmanStream(streamData[offset..], huff, literals.AsSpan(q4Start, q4Len));
        }

        return (literals, payloadEnd);
    }

    private static void DecodeHuffmanStream(ReadOnlySpan<byte> stream, HuffmanTable huff, Span<byte> dst)
    {
        if (dst.Length == 0)
        {
            return;
        }

        var br = new ReverseBitReader(stream);
        var maxBits = huff.MaxBits;
        var symbols = huff.Symbols;
        var bitLengths = huff.BitLengths;

        for (var i = 0; i < dst.Length; i++)
        {
            var peek = (int)br.PeekBits(maxBits);
            dst[i] = symbols[peek];
            br.SkipBits(bitLengths[peek]);
        }
    }

    private static int ReadHuffmanWeights(ReadOnlySpan<byte> src, out byte[] weights)
    {
        if (src.Length == 0) throw new InvalidDataException("Missing Huffman tree header.");
        var headerByte = src[0];
        if (headerByte >= 128)
        {
            var numWeights = headerByte - 127;
            var byteLen = (numWeights + 1) / 2;
            if (1 + byteLen > src.Length) throw new InvalidDataException("Truncated direct Huffman weights.");
            weights = new byte[numWeights];
            for (var i = 0; i < numWeights; i++)
            {
                var b = src[1 + (i >> 1)];
                weights[i] = (byte)((i & 1) == 0 ? (b >> 4) : (b & 0xF));
            }

            return 1 + byteLen;
        }

        var compressedLen = (int)headerByte;
        if (1 + compressedLen > src.Length) throw new InvalidDataException("Truncated FSE-compressed Huffman weights.");
        var compSpan = src.Slice(1, compressedLen);
        var p = 0;
        var fse = ReadFseTable(compSpan, ref p, maxSymbol: 12, maxAccuracyLog: 6);
        var br = new ReverseBitReader(compSpan[p..]);

        var list = new List<byte>(128);
        var st1 = (int)br.ReadBits(fse.AccuracyLog);
        var st2 = (int)br.ReadBits(fse.AccuracyLog);

        while (true)
        {
            list.Add(fse.Symbols[st1]);
            var nb1 = fse.NumBits[st1];
            if (br.RemainingBits < nb1)
            {
                list.Add(fse.Symbols[st2]);
                break;
            }
            st1 = fse.NextStateBase[st1] + (int)br.ReadBits(nb1);

            list.Add(fse.Symbols[st2]);
            var nb2 = fse.NumBits[st2];
            if (br.RemainingBits < nb2)
            {
                list.Add(fse.Symbols[st1]);
                break;
            }
            st2 = fse.NextStateBase[st2] + (int)br.ReadBits(nb2);
        }

        weights = list.ToArray();
        return 1 + compressedLen;
    }

    private static HuffmanTable BuildHuffmanTable(byte[] weights)
    {
        if (weights.Length == 0 || weights.Length > 255)
        {
            throw new InvalidDataException("Invalid Huffman weight count.");
        }

        var sum = 0;
        for (var i = 0; i < weights.Length; i++)
        {
            if (weights[i] > 11) throw new InvalidDataException($"Huffman weight {weights[i]} > 11.");
            if (weights[i] > 0) sum += 1 << (weights[i] - 1);
        }

        if (sum == 0) throw new InvalidDataException("Empty Huffman tree.");
        var maxBits = 0;
        while ((1 << maxBits) <= sum) maxBits++;
        var rem = (1 << maxBits) - sum;
        if (rem <= 0 || (rem & (rem - 1)) != 0)
        {
            throw new InvalidDataException("Huffman weights do not sum to a power-of-2 tree.");
        }

        var lastWeight = 1;
        while ((1 << (lastWeight - 1)) != rem) lastWeight++;

        var allWeights = new byte[weights.Length + 1];
        Array.Copy(weights, allWeights, weights.Length);
        allWeights[weights.Length] = (byte)lastWeight;

        var bitLenPerSym = new int[allWeights.Length];
        var rankCount = new int[maxBits + 1];
        for (var i = 0; i < allWeights.Length; i++)
        {
            var bl = allWeights[i] == 0 ? 0 : (maxBits + 1 - allWeights[i]);
            bitLenPerSym[i] = bl;
            if (bl > 0) rankCount[bl]++;
        }

        var tableSize = 1 << maxBits;
        var symbols = new byte[tableSize];
        var bitLengths = new byte[tableSize];

        var nextIdx = new int[maxBits + 1];
        var val = 0;
        for (var bl = maxBits; bl >= 1; bl--)
        {
            nextIdx[bl] = val;
            val += rankCount[bl] << (maxBits - bl);
        }

        // RFC 8878 §4.2.1.3 writes codes for shorter bitlengths from lowest numeric prefix upward:
        // Wait: Zstd Huffman assigns codes starting with shortest weight (largest bitLength) from 0 upward
        // in canonical order! Note `nextIdx[maxBits] = 0`, stepping cleanly up to `tableSize`.
        for (var s = 0; s < allWeights.Length; s++)
        {
            var bl = bitLenPerSym[s];
            if (bl == 0) continue;
            var spanLen = 1 << (maxBits - bl);
            var start = nextIdx[bl];
            nextIdx[bl] = start + spanLen;
            for (var k = 0; k < spanLen; k++)
            {
                symbols[start + k] = (byte)s;
                bitLengths[start + k] = (byte)bl;
            }
        }

        return new HuffmanTable(maxBits, symbols, bitLengths);
    }

    private static FseTable ReadFseTable(ReadOnlySpan<byte> src, ref int pos, int maxSymbol, int maxAccuracyLog)
    {
        var fr = new ForwardBitReader(src[pos..]);
        var accuracyLog = (int)fr.ReadBits(4) + 5;
        if (accuracyLog > maxAccuracyLog)
        {
            throw new InvalidDataException($"FSE accuracyLog {accuracyLog} exceeds max {maxAccuracyLog}.");
        }

        var tableSize = 1 << accuracyLog;
        var remaining = tableSize + 1;
        var threshold = tableSize;
        var bitsToRead = accuracyLog + 1;

        var norm = new List<int>(maxSymbol + 1);
        var prevZero = false;

        while (remaining > 1 && norm.Count <= maxSymbol)
        {
            if (prevZero)
            {
                var rep = (int)fr.ReadBits(2);
                while (rep == 3)
                {
                    for (var z = 0; z < 3 && norm.Count <= maxSymbol; z++) norm.Add(0);
                    rep = (int)fr.ReadBits(2);
                }
                for (var z = 0; z < rep && norm.Count <= maxSymbol; z++) norm.Add(0);
                prevZero = false;
                if (norm.Count > maxSymbol) break;
            }

            var max = (2 * threshold) - 1 - remaining;
            var rawVal = (int)fr.ReadBits(bitsToRead - 1);
            if (rawVal >= max)
            {
                var extra = (int)fr.ReadBits(1);
                rawVal += extra << (bitsToRead - 1);
                if (rawVal >= threshold)
                {
                    rawVal -= max;
                }
            }

            var prob = rawVal - 1;
            norm.Add(prob);
            remaining -= prob == -1 ? 1 : prob;
            prevZero = prob == 0;

            while (remaining < threshold)
            {
                bitsToRead--;
                threshold >>= 1;
            }
        }

        if (remaining != 1)
        {
            throw new InvalidDataException("Invalid FSE normalized probability table.");
        }

        pos += fr.BytesConsumed;
        return BuildFseTable(norm.ToArray(), accuracyLog);
    }

    private static FseTable BuildRleFseTable(byte symbol) =>
        new(AccuracyLog: 0, Symbols: [symbol], NumBits: [0], NextStateBase: [0]);

    private static FseTable BuildFseTable(int[] norm, int accuracyLog)
    {
        var tableSize = 1 << accuracyLog;
        var symbols = new byte[tableSize];
        var numBits = new byte[tableSize];
        var nextStateBase = new ushort[tableSize];

        var highThreshold = tableSize - 1;
        var symNext = new int[norm.Length];
        for (var s = 0; s < norm.Length; s++)
        {
            if (norm[s] == -1)
            {
                symbols[highThreshold--] = (byte)s;
                symNext[s] = 1;
            }
            else
            {
                symNext[s] = norm[s];
            }
        }

        var step = (tableSize >> 1) + (tableSize >> 3) + 3;
        var mask = tableSize - 1;
        var position = 0;

        for (var s = 0; s < norm.Length; s++)
        {
            for (var c = 0; c < norm[s]; c++)
            {
                symbols[position] = (byte)s;
                do
                {
                    position = (position + step) & mask;
                }
                while (position > highThreshold);
            }
        }

        for (var u = 0; u < tableSize; u++)
        {
            var s = symbols[u];
            var next = symNext[s]++;
            var highBit = 31 - BitOperations.LeadingZeroCount((uint)next);
            var nb = accuracyLog - highBit;
            numBits[u] = (byte)nb;
            nextStateBase[u] = (ushort)((next << nb) - tableSize);
        }

        return new FseTable(accuracyLog, symbols, numBits, nextStateBase);
    }

    public static ulong ComputeXxHash64(ReadOnlySpan<byte> input, ulong seed = 0)
    {
        const ulong P1 = 0x9E3779B185EBCA87UL;
        const ulong P2 = 0xC2B2AE3D27D4EB4FUL;
        const ulong P3 = 0x165667B19E3779F9UL;
        const ulong P4 = 0x85EBCA77C2B2AE63UL;
        const ulong P5 = 0x27D4EB2F165667C5UL;

        var len = input.Length;
        var p = 0;
        ulong h;

        if (len >= 32)
        {
            var v1 = seed + P1 + P2;
            var v2 = seed + P2;
            var v3 = seed;
            var v4 = seed - P1;

            var limit = len - 32;
            while (p <= limit)
            {
                v1 = ulong.RotateLeft(v1 + BinaryPrimitives.ReadUInt64LittleEndian(input.Slice(p, 8)) * P2, 31) * P1;
                v2 = ulong.RotateLeft(v2 + BinaryPrimitives.ReadUInt64LittleEndian(input.Slice(p + 8, 8)) * P2, 31) * P1;
                v3 = ulong.RotateLeft(v3 + BinaryPrimitives.ReadUInt64LittleEndian(input.Slice(p + 16, 8)) * P2, 31) * P1;
                v4 = ulong.RotateLeft(v4 + BinaryPrimitives.ReadUInt64LittleEndian(input.Slice(p + 24, 8)) * P2, 31) * P1;
                p += 32;
            }

            h = ulong.RotateLeft(v1, 1) + ulong.RotateLeft(v2, 7) + ulong.RotateLeft(v3, 12) + ulong.RotateLeft(v4, 18);
            h = MergeRound(h, v1);
            h = MergeRound(h, v2);
            h = MergeRound(h, v3);
            h = MergeRound(h, v4);
        }
        else
        {
            h = seed + P5;
        }

        h += (ulong)len;

        while (p + 8 <= len)
        {
            var k1 = ulong.RotateLeft(BinaryPrimitives.ReadUInt64LittleEndian(input.Slice(p, 8)) * P2, 31) * P1;
            h ^= k1;
            h = ulong.RotateLeft(h, 27) * P1 + P4;
            p += 8;
        }

        if (p + 4 <= len)
        {
            h ^= BinaryPrimitives.ReadUInt32LittleEndian(input.Slice(p, 4)) * P1;
            h = ulong.RotateLeft(h, 23) * P2 + P3;
            p += 4;
        }

        while (p < len)
        {
            h ^= input[p] * P5;
            h = ulong.RotateLeft(h, 11) * P1;
            p++;
        }

        h ^= h >> 33;
        h *= P2;
        h ^= h >> 29;
        h *= P3;
        h ^= h >> 32;
        return h;

        static ulong MergeRound(ulong acc, ulong val)
        {
            val = ulong.RotateLeft(val * P2, 31) * P1;
            acc ^= val;
            return acc * P1 + P4;
        }
    }

    private static void EnsureCapacity(long needed, int maxOutputBytes)
    {
        if (needed > maxOutputBytes)
        {
            throw new InvalidDataException($"Decompressed Zstandard block exceeds safety cap ({maxOutputBytes:N0} B).");
        }
    }

    private sealed record FseTable(int AccuracyLog, byte[] Symbols, byte[] NumBits, ushort[] NextStateBase);
    private sealed record HuffmanTable(int MaxBits, byte[] Symbols, byte[] BitLengths);

    private ref struct ForwardBitReader
    {
        private readonly ReadOnlySpan<byte> _src;
        private int _bitPos;

        public ForwardBitReader(ReadOnlySpan<byte> src)
        {
            _src = src;
            _bitPos = 0;
        }

        public readonly int BytesConsumed => (_bitPos + 7) >> 3;

        public uint ReadBits(int count)
        {
            if (count == 0) return 0;
            uint val = 0;
            for (var i = 0; i < count; i++)
            {
                var byteIdx = _bitPos >> 3;
                if (byteIdx >= _src.Length) throw new InvalidDataException("Unexpected end of FSE header bitstream.");
                var bit = (_src[byteIdx] >> (_bitPos & 7)) & 1;
                val |= (uint)bit << i;
                _bitPos++;
            }
            return val;
        }
    }

    private ref struct ReverseBitReader
    {
        private readonly ReadOnlySpan<byte> _src;
        private int _bitPos;

        public ReverseBitReader(ReadOnlySpan<byte> src)
        {
            _src = src;
            if (src.Length == 0 || src[^1] == 0)
            {
                throw new InvalidDataException("Invalid Zstandard reverse bitstream sentinel byte.");
            }

            var topBit = 31 - BitOperations.LeadingZeroCount((uint)src[^1]);
            _bitPos = (src.Length - 1) * 8 + topBit;
        }

        public readonly int RemainingBits => _bitPos;

        public uint PeekBits(int count)
        {
            if (count == 0) return 0;
            uint val = 0;
            var cur = _bitPos;
            for (var i = 0; i < count; i++)
            {
                val <<= 1;
                if (cur > 0)
                {
                    cur--;
                    val |= (uint)((_src[cur >> 3] >> (cur & 7)) & 1);
                }
            }
            return val;
        }

        public void SkipBits(int count)
        {
            _bitPos = Math.Max(0, _bitPos - count);
        }

        public ulong ReadBits(int count)
        {
            if (count == 0) return 0;
            if (count > _bitPos) throw new InvalidDataException("Zstandard reverse bitstream underflow.");
            ulong val = 0;
            for (var i = 0; i < count; i++)
            {
                _bitPos--;
                val = (val << 1) | (uint)((_src[_bitPos >> 3] >> (_bitPos & 7)) & 1);
            }
            return val;
        }
    }
}
