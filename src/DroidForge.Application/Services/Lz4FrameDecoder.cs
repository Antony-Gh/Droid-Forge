using System.Buffers.Binary;

namespace DroidForge.Application.Services;

/// <summary>
/// Pure-.NET streaming decoder for standard LZ4 Frame Format (<c>0x184D2204</c>) payloads
/// commonly used inside Samsung Odin <c>.tar</c> / <c>.tar.md5</c> archives (<c>*.img.lz4</c>, <c>*.bin.lz4</c>),
/// with strict maximum-output ceilings to prevent decompression bombs.
/// </summary>
public static class Lz4FrameDecoder
{
    private const uint Lz4FrameMagic = 0x184D2204u;
    private const uint SkippableFrameMagicMin = 0x184D2A50u;
    private const uint SkippableFrameMagicMax = 0x184D2A5Fu;

    public static void DecompressStream(
        Stream source,
        Stream destination,
        long maxOutputBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        if (maxOutputBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxOutputBytes));
        }

        Span<byte> headerBuf = stackalloc byte[4];
        Span<byte> desc = stackalloc byte[2];
        Span<byte> sizeBuf = stackalloc byte[8];
        Span<byte> dictBuf = stackalloc byte[4];
        Span<byte> hcBuf = stackalloc byte[1];
        Span<byte> csum = stackalloc byte[4];
        Span<byte> frameDescriptorBytes = stackalloc byte[14];
        long totalWritten = 0;

        while (TryReadExact(source, headerBuf, allowZeroAtStart: true))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var magic = BinaryPrimitives.ReadUInt32LittleEndian(headerBuf);

            if (magic >= SkippableFrameMagicMin && magic <= SkippableFrameMagicMax)
            {
                ReadExactOrThrow(source, headerBuf, "Unexpected EOF reading LZ4 skippable frame size.");
                var skipLen = BinaryPrimitives.ReadUInt32LittleEndian(headerBuf);
                SkipExact(source, skipLen, cancellationToken);
                continue;
            }

            if (magic != Lz4FrameMagic)
            {
                throw new InvalidDataException($"Invalid LZ4 frame magic: 0x{magic:X8}.");
            }

            ReadExactOrThrow(source, desc, "Unexpected EOF reading LZ4 frame descriptor.");
            var flg = desc[0];
            var bd = desc[1];
            var descLen = 2;
            desc.CopyTo(frameDescriptorBytes);

            var version = (flg >> 6) & 0x03;
            if (version != 1)
            {
                throw new InvalidDataException($"Unsupported LZ4 frame version {version}.");
            }

            var blockIndep = (flg & 0x20) != 0;
            var blockChecksum = (flg & 0x10) != 0;
            var hasContentSize = (flg & 0x08) != 0;
            var hasContentChecksum = (flg & 0x04) != 0;
            var hasDictId = (flg & 0x01) != 0;

            if (hasContentSize)
            {
                ReadExactOrThrow(source, sizeBuf, "Unexpected EOF reading LZ4 content size.");
                sizeBuf.CopyTo(frameDescriptorBytes.Slice(descLen, 8));
                descLen += 8;
                var declaredSize = BinaryPrimitives.ReadUInt64LittleEndian(sizeBuf);
                if (declaredSize > (ulong)maxOutputBytes)
                {
                    throw new InvalidDataException($"LZ4 declared content size ({declaredSize:N0} B) exceeds safety limit ({maxOutputBytes:N0} B).");
                }
            }

            if (hasDictId)
            {
                ReadExactOrThrow(source, dictBuf, "Unexpected EOF reading LZ4 dictionary ID.");
                throw new NotSupportedException("LZ4 preset dictionaries are not supported.");
            }

            ReadExactOrThrow(source, hcBuf, "Unexpected EOF reading LZ4 header checksum.");
            var expectedHc = (byte)((ComputeXxHash32(frameDescriptorBytes[..descLen]) >> 8) & 0xFF);
            if (hcBuf[0] != expectedHc)
            {
                throw new InvalidDataException($"LZ4 frame header checksum mismatch (expected 0x{expectedHc:X2}, got 0x{hcBuf[0]:X2}).");
            }

            var maxBlockSizeId = (bd >> 4) & 0x07;
            var maxBlockBytes = maxBlockSizeId switch
            {
                4 => 64 * 1024,
                5 => 256 * 1024,
                6 => 1024 * 1024,
                7 => 4 * 1024 * 1024,
                _ => throw new InvalidDataException($"Unsupported LZ4 block max size id {maxBlockSizeId}."),
            };

            var compressedBuf = new byte[maxBlockBytes + 64];
            var outBlockBuf = new byte[maxBlockBytes];
            var dictWindow = new byte[64 * 1024];
            var dictWindowLen = 0;
            var contentHasher = hasContentChecksum ? new XxHash32State(0) : default;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ReadExactOrThrow(source, headerBuf, "Unexpected EOF reading LZ4 block header.");
                var blockHeader = BinaryPrimitives.ReadUInt32LittleEndian(headerBuf);
                if (blockHeader == 0)
                {
                    if (hasContentChecksum)
                    {
                        ReadExactOrThrow(source, csum, "Unexpected EOF reading LZ4 content checksum.");
                        var expectedContentHash = BinaryPrimitives.ReadUInt32LittleEndian(csum);
                        var actualContentHash = contentHasher.Digest();
                        if (actualContentHash != expectedContentHash)
                        {
                            throw new InvalidDataException(
                                $"LZ4 content XXH32 checksum mismatch (expected 0x{expectedContentHash:X8}, actual 0x{actualContentHash:X8}).");
                        }
                    }
                    break;
                }

                var isUncompressed = (blockHeader & 0x8000_0000u) != 0;
                var blockSize = (int)(blockHeader & 0x7FFF_FFFFu);
                if (blockSize < 0 || blockSize > maxBlockBytes)
                {
                    throw new InvalidDataException($"LZ4 block size {blockSize} exceeds frame max {maxBlockBytes}.");
                }

                ReadExactOrThrow(source, compressedBuf.AsSpan(0, blockSize), "Unexpected EOF reading LZ4 block payload.");
                if (blockChecksum)
                {
                    ReadExactOrThrow(source, csum, "Unexpected EOF reading LZ4 block checksum.");
                    var expectedBlkHash = BinaryPrimitives.ReadUInt32LittleEndian(csum);
                    var actualBlkHash = ComputeXxHash32(compressedBuf.AsSpan(0, blockSize));
                    if (actualBlkHash != expectedBlkHash)
                    {
                        throw new InvalidDataException(
                            $"LZ4 block XXH32 checksum mismatch (expected 0x{expectedBlkHash:X8}, actual 0x{actualBlkHash:X8}).");
                    }
                }

                int decodedLen;
                if (isUncompressed)
                {
                    Buffer.BlockCopy(compressedBuf, 0, outBlockBuf, 0, blockSize);
                    decodedLen = blockSize;
                }
                else
                {
                    decodedLen = DecodeRawBlock(
                        compressedBuf.AsSpan(0, blockSize),
                        outBlockBuf,
                        blockIndep ? ReadOnlySpan<byte>.Empty : dictWindow.AsSpan(0, dictWindowLen));
                }

                if (totalWritten + decodedLen > maxOutputBytes)
                {
                    throw new InvalidDataException($"Decompressed LZ4 stream exceeded safety limit ({maxOutputBytes:N0} B).");
                }

                destination.Write(outBlockBuf, 0, decodedLen);
                if (hasContentChecksum)
                {
                    contentHasher.Update(outBlockBuf.AsSpan(0, decodedLen));
                }
                totalWritten += decodedLen;

                if (!blockIndep)
                {
                    if (decodedLen >= dictWindow.Length)
                    {
                        Buffer.BlockCopy(outBlockBuf, decodedLen - dictWindow.Length, dictWindow, 0, dictWindow.Length);
                        dictWindowLen = dictWindow.Length;
                    }
                    else
                    {
                        var keep = Math.Min(dictWindowLen, dictWindow.Length - decodedLen);
                        if (keep > 0 && dictWindowLen > keep)
                        {
                            Buffer.BlockCopy(dictWindow, dictWindowLen - keep, dictWindow, 0, keep);
                        }
                        Buffer.BlockCopy(outBlockBuf, 0, dictWindow, keep, decodedLen);
                        dictWindowLen = keep + decodedLen;
                    }
                }
            }
        }
    }

    private static int DecodeRawBlock(ReadOnlySpan<byte> src, byte[] dst, ReadOnlySpan<byte> prefixWindow)
    {
        var ip = 0;
        var op = 0;

        while (ip < src.Length)
        {
            var token = src[ip++];
            var literalLen = token >> 4;
            if (literalLen == 15)
            {
                byte add;
                do
                {
                    if (ip >= src.Length) throw new InvalidDataException("Truncated LZ4 literal length.");
                    add = src[ip++];
                    literalLen += add;
                } while (add == 255);
            }

            if (ip + literalLen > src.Length || op + literalLen > dst.Length)
            {
                throw new InvalidDataException("Corrupt LZ4 literal length exceeds block bounds.");
            }

            src.Slice(ip, literalLen).CopyTo(dst.AsSpan(op, literalLen));
            ip += literalLen;
            op += literalLen;

            if (ip >= src.Length)
            {
                break; // End of block always terminates after last literals sequence
            }

            if (ip + 2 > src.Length)
            {
                throw new InvalidDataException("Truncated LZ4 match offset.");
            }

            var offset = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(ip, 2));
            ip += 2;
            if (offset == 0)
            {
                throw new InvalidDataException("Invalid zero match offset in LZ4 block.");
            }

            var matchLen = (token & 0x0F) + 4;
            if ((token & 0x0F) == 15)
            {
                byte add;
                do
                {
                    if (ip >= src.Length) throw new InvalidDataException("Truncated LZ4 match length.");
                    add = src[ip++];
                    matchLen += add;
                } while (add == 255);
            }

            if (op + matchLen > dst.Length)
            {
                throw new InvalidDataException("LZ4 match overflows block output buffer.");
            }

            for (var i = 0; i < matchLen; i++)
            {
                var distFromOp = op - offset;
                if (distFromOp >= 0)
                {
                    dst[op] = dst[distFromOp];
                }
                else
                {
                    var winIdx = prefixWindow.Length + distFromOp;
                    if (winIdx < 0 || winIdx >= prefixWindow.Length)
                    {
                        throw new InvalidDataException("LZ4 match offset references outside available dictionary window.");
                    }
                    dst[op] = prefixWindow[winIdx];
                }
                op++;
            }
        }

        return op;
    }

    private static bool TryReadExact(Stream stream, Span<byte> buffer, bool allowZeroAtStart)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = stream.Read(buffer[offset..]);
            if (read == 0)
            {
                if (offset == 0 && allowZeroAtStart)
                {
                    return false;
                }
                throw new EndOfStreamException("Unexpected end of LZ4 stream.");
            }
            offset += read;
        }
        return true;
    }

    private static void ReadExactOrThrow(Stream stream, Span<byte> buffer, string message)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = stream.Read(buffer[offset..]);
            if (read == 0)
            {
                throw new EndOfStreamException(message);
            }
            offset += read;
        }
    }

    private static void SkipExact(Stream stream, long count, CancellationToken ct)
    {
        if (stream.CanSeek)
        {
            stream.Seek(count, SeekOrigin.Current);
            return;
        }

        var buf = new byte[Math.Min(count, 8192)];
        var remaining = count;
        while (remaining > 0)
        {
            ct.ThrowIfCancellationRequested();
            var read = stream.Read(buf, 0, (int)Math.Min(buf.Length, remaining));
            if (read <= 0) throw new EndOfStreamException("Unexpected end of LZ4 stream while skipping.");
            remaining -= read;
        }
    }

    internal static uint ComputeXxHash32(ReadOnlySpan<byte> input, uint seed = 0)
    {
        var state = new XxHash32State(seed);
        state.Update(input);
        return state.Digest();
    }

    private struct XxHash32State
    {
        private const uint Prime1 = 0x9E3779B1u;
        private const uint Prime2 = 0x85EBCA77u;
        private const uint Prime3 = 0xC2B2AE3Du;
        private const uint Prime4 = 0x27D4EB2Fu;
        private const uint Prime5 = 0x165667B1u;

        private readonly uint _seed;
        private uint _v1;
        private uint _v2;
        private uint _v3;
        private uint _v4;
        private uint _totalLen;
        private uint _mem0;
        private uint _mem1;
        private uint _mem2;
        private uint _mem3;
        private int _memSize;

        public XxHash32State(uint seed = 0)
        {
            _seed = seed;
            _v1 = unchecked(seed + Prime1 + Prime2);
            _v2 = unchecked(seed + Prime2);
            _v3 = seed;
            _v4 = unchecked(seed - Prime1);
        }

        public void Update(ReadOnlySpan<byte> input)
        {
            var offset = 0;
            _totalLen += (uint)input.Length;

            if (_memSize > 0)
            {
                Span<byte> tail = stackalloc byte[16];
                WriteMemTo(tail);
                var copy = Math.Min(16 - _memSize, input.Length);
                input[..copy].CopyTo(tail[_memSize..]);
                _memSize += copy;
                offset += copy;
                if (_memSize < 16)
                {
                    ReadMemFrom(tail);
                    return;
                }

                _v1 = Round(_v1, BinaryPrimitives.ReadUInt32LittleEndian(tail[..4]));
                _v2 = Round(_v2, BinaryPrimitives.ReadUInt32LittleEndian(tail.Slice(4, 4)));
                _v3 = Round(_v3, BinaryPrimitives.ReadUInt32LittleEndian(tail.Slice(8, 4)));
                _v4 = Round(_v4, BinaryPrimitives.ReadUInt32LittleEndian(tail.Slice(12, 4)));
                _memSize = 0;
            }

            while (offset + 16 <= input.Length)
            {
                _v1 = Round(_v1, BinaryPrimitives.ReadUInt32LittleEndian(input.Slice(offset, 4)));
                _v2 = Round(_v2, BinaryPrimitives.ReadUInt32LittleEndian(input.Slice(offset + 4, 4)));
                _v3 = Round(_v3, BinaryPrimitives.ReadUInt32LittleEndian(input.Slice(offset + 8, 4)));
                _v4 = Round(_v4, BinaryPrimitives.ReadUInt32LittleEndian(input.Slice(offset + 12, 4)));
                offset += 16;
            }

            var rem = input.Length - offset;
            if (rem > 0)
            {
                Span<byte> buf = stackalloc byte[16];
                input[offset..].CopyTo(buf);
                _memSize = rem;
                ReadMemFrom(buf);
            }
        }

        public readonly uint Digest()
        {
            var h = _totalLen >= 16
                ? unchecked(System.Numerics.BitOperations.RotateLeft(_v1, 1)
                    + System.Numerics.BitOperations.RotateLeft(_v2, 7)
                    + System.Numerics.BitOperations.RotateLeft(_v3, 12)
                    + System.Numerics.BitOperations.RotateLeft(_v4, 18))
                : unchecked(_seed + Prime5);

            h = unchecked(h + _totalLen);

            Span<byte> tail = stackalloc byte[16];
            WriteMemTo(tail);
            var i = 0;
            while (i + 4 <= _memSize)
            {
                h = unchecked(h + (BinaryPrimitives.ReadUInt32LittleEndian(tail.Slice(i, 4)) * Prime3));
                h = unchecked(System.Numerics.BitOperations.RotateLeft(h, 17) * Prime4);
                i += 4;
            }

            while (i < _memSize)
            {
                h = unchecked(h + (tail[i] * Prime5));
                h = unchecked(System.Numerics.BitOperations.RotateLeft(h, 11) * Prime1);
                i++;
            }

            h ^= h >> 15;
            h = unchecked(h * Prime2);
            h ^= h >> 13;
            h = unchecked(h * Prime3);
            h ^= h >> 16;
            return h;
        }

        private static uint Round(uint acc, uint input)
        {
            acc = unchecked(acc + (input * Prime2));
            acc = System.Numerics.BitOperations.RotateLeft(acc, 13);
            return unchecked(acc * Prime1);
        }

        private void ReadMemFrom(ReadOnlySpan<byte> buf)
        {
            _mem0 = BinaryPrimitives.ReadUInt32LittleEndian(buf[..4]);
            _mem1 = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(4, 4));
            _mem2 = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(8, 4));
            _mem3 = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(12, 4));
        }

        private readonly void WriteMemTo(Span<byte> buf)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buf[..4], _mem0);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(4, 4), _mem1);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(8, 4), _mem2);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(12, 4), _mem3);
        }
    }
}
