using System.Buffers.Binary;
using System.Security.Cryptography;

namespace DroidForge.Application.Services;

/// <summary>
/// Minimal, allocation-light Protocol Buffers binary wire reader for parsing AOSP
/// <c>DeltaArchiveManifest</c> headers without external dependencies.
/// </summary>
internal ref struct ProtobufWireReader(ReadOnlySpan<byte> data)
{
    private readonly ReadOnlySpan<byte> _data = data;
    private int _pos = 0;

    public readonly bool IsAtEnd => _pos >= _data.Length;

    public bool TryReadTag(out int fieldNumber, out int wireType)
    {
        if (_pos >= _data.Length)
        {
            fieldNumber = 0;
            wireType = 0;
            return false;
        }

        var tag = ReadVarint();
        fieldNumber = (int)(tag >> 3);
        wireType = (int)(tag & 0x07);
        if (fieldNumber <= 0)
        {
            throw new InvalidDataException("Invalid protobuf field number 0.");
        }

        return true;
    }

    public ulong ReadVarint()
    {
        ulong result = 0;
        var shift = 0;
        while (true)
        {
            if (_pos >= _data.Length)
            {
                throw new InvalidDataException("Unexpected end of protobuf stream inside varint.");
            }

            var b = _data[_pos++];
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return result;
            }

            shift += 7;
            if (shift >= 70)
            {
                throw new InvalidDataException("Malformed protobuf varint exceeds 64 bits.");
            }
        }
    }

    public ReadOnlySpan<byte> ReadLengthDelimited()
    {
        var lenUlong = ReadVarint();
        if (lenUlong > int.MaxValue || _pos + (int)lenUlong > _data.Length)
        {
            throw new InvalidDataException("Protobuf length-delimited field exceeds remaining buffer.");
        }

        var len = (int)lenUlong;
        var slice = _data.Slice(_pos, len);
        _pos += len;
        return slice;
    }

    public void SkipField(int wireType)
    {
        switch (wireType)
        {
            case 0:
                _ = ReadVarint();
                break;
            case 1:
                AdvanceExact(8);
                break;
            case 2:
                _ = ReadLengthDelimited();
                break;
            case 5:
                AdvanceExact(4);
                break;
            default:
                throw new NotSupportedException($"Unsupported protobuf wire type {wireType}.");
        }
    }

    private void AdvanceExact(int count)
    {
        if (_pos + count > _data.Length)
        {
            throw new InvalidDataException("Unexpected end of protobuf stream.");
        }

        _pos += count;
    }
}

/// <summary>
/// Clean-room pure-.NET XZ container &amp; LZMA2 decoder (uncompressed chunks + full range-coded LZMA2)
/// used for AOSP <c>InstallOperation.Type.REPLACE_XZ</c> extraction blocks.
/// </summary>
internal static class PureXzDecoder
{
    private static readonly byte[] HeaderMagic = [0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00];
    private static readonly byte[] FooterMagic = [0x59, 0x5A];

    public static byte[] Decompress(ReadOnlySpan<byte> compressed, long maxOutputBytes = 64L * 1024 * 1024)
    {
        if (compressed.Length < 24 || !compressed[..6].SequenceEqual(HeaderMagic))
        {
            throw new InvalidDataException("Invalid XZ header magic.");
        }

        var pos = 6;
        var flags = compressed.Slice(pos, 2);
        pos += 2;
        var headerCrc = BinaryPrimitives.ReadUInt32LittleEndian(compressed.Slice(pos, 4));
        pos += 4;
        if (Crc32Compute(flags) != headerCrc)
        {
            throw new InvalidDataException("XZ stream header CRC32 mismatch.");
        }

        var checkType = flags[1] & 0x0F;
        var checkSize = checkType switch
        {
            0x00 => 0,
            0x01 => 4,
            0x04 => 8,
            0x0A => 32,
            _ => throw new NotSupportedException($"Unsupported XZ integrity check type 0x{checkType:X2}."),
        };

        Span<byte> actualSha = stackalloc byte[32];
        using var output = new MemoryStream();
        while (pos < compressed.Length)
        {
            var headerSizeByte = compressed[pos];
            if (headerSizeByte == 0x00)
            {
                // Reached XZ Index; verify trailing Stream Footer magic at end of stream if present.
                if (compressed.Length >= 12 && !compressed[^2..].SequenceEqual(FooterMagic))
                {
                    throw new InvalidDataException("Invalid XZ stream footer magic.");
                }

                break;
            }

            var blockHeaderLen = (headerSizeByte + 1) * 4;
            if (pos + blockHeaderLen > compressed.Length)
            {
                throw new InvalidDataException("Truncated XZ block header.");
            }

            var blockHeader = compressed.Slice(pos, blockHeaderLen);
            var blockHeaderCrc = BinaryPrimitives.ReadUInt32LittleEndian(blockHeader[^4..]);
            if (Crc32Compute(blockHeader[..^4]) != blockHeaderCrc)
            {
                throw new InvalidDataException("XZ block header CRC32 mismatch.");
            }

            var hp = 1;
            var blockFlags = blockHeader[hp++];
            var filterCount = (blockFlags & 0x03) + 1;
            var hasCompressedSize = (blockFlags & 0x40) != 0;
            var hasUncompressedSize = (blockFlags & 0x80) != 0;

            if (hasCompressedSize) _ = ReadXzVint(blockHeader, ref hp);
            if (hasUncompressedSize) _ = ReadXzVint(blockHeader, ref hp);

            if (filterCount != 1)
            {
                throw new NotSupportedException($"XZ block uses {filterCount} chained filters; only standalone LZMA2 is supported.");
            }

            var filterId = ReadXzVint(blockHeader, ref hp);
            var propsLen = ReadXzVint(blockHeader, ref hp);
            if (filterId != 0x21 || propsLen != 1 || hp >= blockHeaderLen - 4)
            {
                throw new NotSupportedException($"Unsupported XZ filter 0x{filterId:X} (props={propsLen}); expected LZMA2 (0x21).");
            }

            var dictProp = (byte)(blockHeader[hp] & 0x3F);
            var dictSize = DecodeLzma2DictionarySize(dictProp);

            pos += blockHeaderLen;
            var dataStart = pos;
            var decodedBlock = DecodeLzma2Stream(compressed, ref pos, dictSize, maxOutputBytes - output.Length);
            output.Write(decodedBlock, 0, decodedBlock.Length);

            var consumed = pos - dataStart;
            var pad = (4 - (consumed & 3)) & 3;
            pos += pad;

            if (pos + checkSize > compressed.Length)
            {
                throw new InvalidDataException("Truncated XZ block integrity check.");
            }

            if (checkType == 0x01)
            {
                var expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(compressed.Slice(pos, 4));
                if (Crc32Compute(decodedBlock) != expectedCrc)
                {
                    throw new InvalidDataException("XZ block CRC32 verification failed.");
                }
            }
            else if (checkType == 0x04)
            {
                var expectedCrc64 = BinaryPrimitives.ReadUInt64LittleEndian(compressed.Slice(pos, 8));
                if (Crc64EcmaCompute(decodedBlock) != expectedCrc64)
                {
                    throw new InvalidDataException("XZ block CRC64 verification failed.");
                }
            }
            else if (checkType == 0x0A)
            {
                SHA256.HashData(decodedBlock, actualSha);
                if (!actualSha.SequenceEqual(compressed.Slice(pos, 32)))
                {
                    throw new InvalidDataException("XZ block SHA-256 verification failed.");
                }
            }

            pos += checkSize;
        }

        return output.ToArray();
    }

    private static ulong ReadXzVint(ReadOnlySpan<byte> buf, ref int pos)
    {
        ulong v = 0;
        for (var i = 0; i < 9; i++)
        {
            if (pos >= buf.Length)
            {
                throw new InvalidDataException("Truncated XZ multibyte integer.");
            }

            var b = buf[pos++];
            v |= (ulong)(b & 0x7F) << (i * 7);
            if ((b & 0x80) == 0)
            {
                return v;
            }
        }

        throw new InvalidDataException("Malformed XZ multibyte integer.");
    }

    private static int DecodeLzma2DictionarySize(byte prop)
    {
        if (prop > 40)
        {
            throw new InvalidDataException($"Invalid LZMA2 dictionary property {prop}.");
        }

        if (prop == 40)
        {
            return 64 * 1024 * 1024;
        }

        var size = (2L | (prop & 1)) << ((prop >> 1) + 11);
        return (int)Math.Min(size, 64L * 1024 * 1024);
    }

    private static byte[] DecodeLzma2Stream(ReadOnlySpan<byte> src, ref int pos, int maxDictSize, long maxRemainingOut)
    {
        var decoder = new Lzma2DecoderState(Math.Max(4096, maxDictSize));
        using var outMs = new MemoryStream();

        while (true)
        {
            if (pos >= src.Length)
            {
                throw new InvalidDataException("Unexpected end of LZMA2 stream.");
            }

            var control = src[pos++];
            if (control == 0x00)
            {
                break;
            }

            if (control is 0x01 or 0x02)
            {
                if (control == 0x01)
                {
                    decoder.ResetDictionary();
                }

                if (pos + 2 > src.Length)
                {
                    throw new InvalidDataException("Truncated LZMA2 uncompressed chunk header.");
                }

                var uncompSize = BinaryPrimitives.ReadUInt16BigEndian(src.Slice(pos, 2)) + 1;
                pos += 2;
                if (pos + uncompSize > src.Length || outMs.Length + uncompSize > maxRemainingOut)
                {
                    throw new InvalidDataException("LZMA2 uncompressed chunk exceeds bounds.");
                }

                var raw = src.Slice(pos, uncompSize);
                pos += uncompSize;
                decoder.EmitRawBytes(raw, outMs);
                continue;
            }

            if (control < 0x80)
            {
                throw new InvalidDataException($"Invalid LZMA2 chunk control byte 0x{control:X2}.");
            }

            if (pos + 4 > src.Length)
            {
                throw new InvalidDataException("Truncated LZMA2 compressed chunk header.");
            }

            var uncompLen = (((control & 0x1F) << 16) | BinaryPrimitives.ReadUInt16BigEndian(src.Slice(pos, 2))) + 1;
            var compLen = BinaryPrimitives.ReadUInt16BigEndian(src.Slice(pos + 2, 2)) + 1;
            pos += 4;

            var resetMode = (control >> 5) & 0x03;
            if (resetMode == 3)
            {
                decoder.ResetDictionary();
            }

            if (resetMode >= 2)
            {
                if (pos >= src.Length)
                {
                    throw new InvalidDataException("Missing LZMA properties byte in LZMA2 chunk.");
                }

                decoder.SetProperties(src[pos++]);
                decoder.ResetState();
            }
            else if (resetMode == 1)
            {
                decoder.ResetState();
            }
            else if (!decoder.HasProperties)
            {
                throw new InvalidDataException("LZMA2 chunk attempted to decode without initialized properties.");
            }

            if (pos + compLen > src.Length || outMs.Length + uncompLen > maxRemainingOut)
            {
                throw new InvalidDataException("LZMA2 compressed chunk exceeds bounds.");
            }

            var chunkSpan = src.Slice(pos, compLen);
            pos += compLen;
            decoder.DecodeCompressedChunk(chunkSpan, uncompLen, outMs);
        }

        return outMs.ToArray();
    }

    internal static uint Crc32Compute(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFF_FFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB8_8320u : (crc >> 1);
            }
        }

        return ~crc;
    }

    internal static ulong Crc64EcmaCompute(ReadOnlySpan<byte> data)
    {
        ulong crc = 0xFFFF_FFFF_FFFF_FFFFUL;
        foreach (var b in data)
        {
            crc ^= b;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xC96C_5795_D787_0F42UL : (crc >> 1);
            }
        }

        return ~crc;
    }

    private sealed class Lzma2DecoderState
    {
        private const int NumStates = 12;
        private const int NumPosStatesMax = 16;
        private const int NumLenToPosStates = 4;
        private const int NumAlignBits = 4;
        private const int StartPosModelIndex = 4;
        private const int EndPosModelIndex = 14;
        private const int NumFullDistances = 1 << (EndPosModelIndex / 2);
        private const int MatchMinLen = 2;

        private readonly byte[] _dict;
        private int _dictPos;
        private bool _dictFull;

        private int _lc;
        private int _lp;
        private int _pb;
        private uint _posMask;
        private ushort[] _litProbs = [];

        private readonly ushort[] _isMatch = new ushort[NumStates * NumPosStatesMax];
        private readonly ushort[] _isRep = new ushort[NumStates];
        private readonly ushort[] _isRepG0 = new ushort[NumStates];
        private readonly ushort[] _isRepG1 = new ushort[NumStates];
        private readonly ushort[] _isRepG2 = new ushort[NumStates];
        private readonly ushort[] _isRep0Long = new ushort[NumStates * NumPosStatesMax];

        private readonly ushort[] _posSlotProbs = new ushort[NumLenToPosStates << 6];
        private readonly ushort[] _posDecoders = new ushort[1 + NumFullDistances - EndPosModelIndex];
        private readonly ushort[] _alignProbs = new ushort[1 << NumAlignBits];

        private readonly LzmaLenDecoder _lenDecoder = new();
        private readonly LzmaLenDecoder _repLenDecoder = new();

        private int _state;
        private uint _rep0;
        private uint _rep1;
        private uint _rep2;
        private uint _rep3;
        private long _totalOut;

        public bool HasProperties { get; private set; }

        public Lzma2DecoderState(int dictSize)
        {
            _dict = new byte[dictSize];
            ResetDictionary();
        }

        public void ResetDictionary()
        {
            _dictPos = 0;
            _dictFull = false;
            _totalOut = 0;
        }

        public void SetProperties(byte propByte)
        {
            if (propByte >= 225)
            {
                throw new InvalidDataException($"Invalid LZMA properties byte {propByte}.");
            }

            _lc = propByte % 9;
            var rem = propByte / 9;
            _lp = rem % 5;
            _pb = rem / 5;
            _posMask = (1u << _pb) - 1u;

            var numLitStates = 0x300 << (_lc + _lp);
            if (_litProbs.Length != numLitStates)
            {
                _litProbs = new ushort[numLitStates];
            }

            HasProperties = true;
        }

        public void ResetState()
        {
            _state = 0;
            _rep0 = 0;
            _rep1 = 0;
            _rep2 = 0;
            _rep3 = 0;

            InitProbs(_litProbs);
            InitProbs(_isMatch);
            InitProbs(_isRep);
            InitProbs(_isRepG0);
            InitProbs(_isRepG1);
            InitProbs(_isRepG2);
            InitProbs(_isRep0Long);
            InitProbs(_posSlotProbs);
            InitProbs(_posDecoders);
            InitProbs(_alignProbs);
            _lenDecoder.Init();
            _repLenDecoder.Init();
        }

        public void EmitRawBytes(ReadOnlySpan<byte> raw, Stream output)
        {
            output.Write(raw);
            foreach (var b in raw)
            {
                PutDictByte(b);
            }
        }

        public void DecodeCompressedChunk(ReadOnlySpan<byte> chunk, int uncompLen, Stream output)
        {
            var rc = new LzmaRangeDecoder(chunk);
            var endTotal = _totalOut + uncompLen;

            while (_totalOut < endTotal)
            {
                var posState = (uint)_totalOut & _posMask;
                if (rc.DecodeBit(ref _isMatch[(_state * NumPosStatesMax) + posState]) == 0)
                {
                    var prevByte = _totalOut == 0 ? (byte)0 : GetDictByte(0);
                    var litCtx = (int)(((_totalOut & ((1L << _lp) - 1)) << _lc) | ((uint)prevByte >> (8 - _lc))) * 0x300;
                    byte decoded;
                    if (_state < 7)
                    {
                        decoded = DecodeLiteralNormal(ref rc, litCtx);
                    }
                    else
                    {
                        var matchByte = GetDictByte(_rep0);
                        decoded = DecodeLiteralMatched(ref rc, litCtx, matchByte);
                    }

                    PutDictByte(decoded);
                    output.WriteByte(decoded);
                    _state = UpdateStateLiteral(_state);
                }
                else
                {
                    int len;
                    if (rc.DecodeBit(ref _isRep[_state]) == 1)
                    {
                        if (rc.DecodeBit(ref _isRepG0[_state]) == 0)
                        {
                            if (rc.DecodeBit(ref _isRep0Long[(_state * NumPosStatesMax) + posState]) == 0)
                            {
                                _state = _state < 7 ? 9 : 11;
                                var b = GetDictByte(_rep0);
                                PutDictByte(b);
                                output.WriteByte(b);
                                continue;
                            }
                        }
                        else
                        {
                            uint dist;
                            if (rc.DecodeBit(ref _isRepG1[_state]) == 0)
                            {
                                dist = _rep1;
                            }
                            else
                            {
                                if (rc.DecodeBit(ref _isRepG2[_state]) == 0)
                                {
                                    dist = _rep2;
                                }
                                else
                                {
                                    dist = _rep3;
                                    _rep3 = _rep2;
                                }

                                _rep2 = _rep1;
                            }

                            _rep1 = _rep0;
                            _rep0 = dist;
                        }

                        len = _repLenDecoder.Decode(ref rc, posState) + MatchMinLen;
                        _state = _state < 7 ? 8 : 11;
                    }
                    else
                    {
                        _rep3 = _rep2;
                        _rep2 = _rep1;
                        _rep1 = _rep0;
                        len = _lenDecoder.Decode(ref rc, posState) + MatchMinLen;
                        _state = _state < 7 ? 7 : 10;

                        var lenToPosState = Math.Min(len - MatchMinLen, NumLenToPosStates - 1);
                        var posSlot = DecodeBitTree(ref rc, _posSlotProbs, lenToPosState << 6, 6);
                        if (posSlot < StartPosModelIndex)
                        {
                            _rep0 = (uint)posSlot;
                        }
                        else
                        {
                            var numDirectBits = (posSlot >> 1) - 1;
                            _rep0 = (uint)((2 | (posSlot & 1)) << numDirectBits);
                            if (posSlot < EndPosModelIndex)
                            {
                                _rep0 += (uint)DecodeReverseBitTree(ref rc, _posDecoders, (int)_rep0 - posSlot, numDirectBits);
                            }
                            else
                            {
                                _rep0 += rc.DecodeDirectBits(numDirectBits - NumAlignBits) << NumAlignBits;
                                _rep0 += (uint)DecodeReverseBitTree(ref rc, _alignProbs, 0, NumAlignBits);
                                if (_rep0 == 0xFFFF_FFFFu)
                                {
                                    break;
                                }
                            }
                        }
                    }

                    var availableDict = _dictFull ? (uint)_dict.Length : (uint)_dictPos;
                    if (_rep0 >= availableDict || len > endTotal - _totalOut)
                    {
                        throw new InvalidDataException("LZMA match distance or length out of bounds.");
                    }

                    for (var i = 0; i < len; i++)
                    {
                        var b = GetDictByte(_rep0);
                        PutDictByte(b);
                        output.WriteByte(b);
                    }
                }
            }
        }

        private byte DecodeLiteralNormal(ref LzmaRangeDecoder rc, int offset)
        {
            var symbol = 1;
            while (symbol < 0x100)
            {
                symbol = (symbol << 1) | rc.DecodeBit(ref _litProbs[offset + symbol]);
            }

            return (byte)symbol;
        }

        private byte DecodeLiteralMatched(ref LzmaRangeDecoder rc, int offset, byte matchByte)
        {
            var symbol = 1;
            var matchBitShift = 7;
            while (symbol < 0x100)
            {
                var matchBit = (matchByte >> matchBitShift) & 1;
                matchBitShift--;
                var probIndex = offset + ((1 + matchBit) << 8) + symbol;
                var bit = rc.DecodeBit(ref _litProbs[probIndex]);
                symbol = (symbol << 1) | bit;
                if (matchBit != bit)
                {
                    while (symbol < 0x100)
                    {
                        symbol = (symbol << 1) | rc.DecodeBit(ref _litProbs[offset + symbol]);
                    }

                    break;
                }
            }

            return (byte)symbol;
        }

        private byte GetDictByte(uint distance)
        {
            var idx = _dictPos - 1 - (int)distance;
            if (idx < 0)
            {
                idx += _dict.Length;
            }

            return _dict[idx];
        }

        private void PutDictByte(byte b)
        {
            _dict[_dictPos++] = b;
            if (_dictPos == _dict.Length)
            {
                _dictPos = 0;
                _dictFull = true;
            }

            _totalOut++;
        }

        private static int UpdateStateLiteral(int state) => state < 4 ? 0 : state < 10 ? state - 3 : state - 6;

        internal static void InitProbs(ushort[] probs) => Array.Fill(probs, (ushort)1024);

        internal static int DecodeBitTree(ref LzmaRangeDecoder rc, ushort[] probs, int offset, int numBits)
        {
            var m = 1;
            for (var i = 0; i < numBits; i++)
            {
                m = (m << 1) | rc.DecodeBit(ref probs[offset + m]);
            }

            return m - (1 << numBits);
        }

        internal static int DecodeReverseBitTree(ref LzmaRangeDecoder rc, ushort[] probs, int offset, int numBits)
        {
            var m = 1;
            var symbol = 0;
            for (var i = 0; i < numBits; i++)
            {
                var bit = rc.DecodeBit(ref probs[offset + m]);
                m = (m << 1) | bit;
                symbol |= bit << i;
            }

            return symbol;
        }

        private sealed class LzmaLenDecoder
        {
            private readonly ushort[] _choice = new ushort[2];
            private readonly ushort[] _low = new ushort[NumPosStatesMax << 3];
            private readonly ushort[] _mid = new ushort[NumPosStatesMax << 3];
            private readonly ushort[] _high = new ushort[1 << 8];

            public void Init()
            {
                InitProbs(_choice);
                InitProbs(_low);
                InitProbs(_mid);
                InitProbs(_high);
            }

            public int Decode(ref LzmaRangeDecoder rc, uint posState)
            {
                if (rc.DecodeBit(ref _choice[0]) == 0)
                {
                    return DecodeBitTree(ref rc, _low, (int)posState << 3, 3);
                }

                if (rc.DecodeBit(ref _choice[1]) == 0)
                {
                    return 8 + DecodeBitTree(ref rc, _mid, (int)posState << 3, 3);
                }

                return 16 + DecodeBitTree(ref rc, _high, 0, 8);
            }
        }
    }

    internal ref struct LzmaRangeDecoder
    {
        private const uint TopValue = 1u << 24;
        private readonly ReadOnlySpan<byte> _data;
        private int _pos;
        private uint _range;
        private uint _code;

        public LzmaRangeDecoder(ReadOnlySpan<byte> data)
        {
            if (data.Length < 5 || data[0] != 0)
            {
                throw new InvalidDataException("Invalid LZMA range coder header byte.");
            }

            _data = data;
            _pos = 5;
            _range = 0xFFFF_FFFFu;
            _code = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(1, 4));
        }

        public int DecodeBit(ref ushort prob)
        {
            var bound = (_range >> 11) * prob;
            int bit;
            if (_code < bound)
            {
                _range = bound;
                prob = (ushort)(prob + ((2048 - prob) >> 5));
                bit = 0;
            }
            else
            {
                _range -= bound;
                _code -= bound;
                prob = (ushort)(prob - (prob >> 5));
                bit = 1;
            }

            Normalize();
            return bit;
        }

        public uint DecodeDirectBits(int numBits)
        {
            uint res = 0;
            for (var i = 0; i < numBits; i++)
            {
                _range >>= 1;
                var t = (_code - _range) >> 31;
                _code -= _range & (t - 1u);
                res = (res << 1) | (1u - t);
                Normalize();
            }

            return res;
        }

        private void Normalize()
        {
            if (_range < TopValue)
            {
                if (_pos >= _data.Length)
                {
                    throw new InvalidDataException("Unexpected end of LZMA range-coded bitstream.");
                }

                _range <<= 8;
                _code = (_code << 8) | _data[_pos++];
            }
        }
    }
}

/// <summary>
/// Clean-room pure-.NET BZip2 stream decoder supporting <c>InstallOperation.Type.REPLACE_BZ</c>
/// blocks without external packages.
/// </summary>
internal static class PureBzip2Decoder
{
    public static byte[] Decompress(ReadOnlySpan<byte> compressed, long maxOutputBytes = 64L * 1024 * 1024)
    {
        if (compressed.Length < 10 || compressed[0] != (byte)'B' || compressed[1] != (byte)'Z' || compressed[2] != (byte)'h')
        {
            throw new InvalidDataException("Invalid BZip2 stream header.");
        }

        var level = compressed[3] - '0';
        if (level is < 1 or > 9)
        {
            throw new InvalidDataException($"Invalid BZip2 block size level byte 0x{compressed[3]:X2}.");
        }

        var maxBlockSize = level * 100_000;
        var br = new MsbBitReader(compressed[4..]);
        using var outMs = new MemoryStream();
        uint combinedCrc = 0;

        while (true)
        {
            var magicHi = br.ReadBits(24);
            var magicLo = br.ReadBits(24);
            var magic48 = ((ulong)magicHi << 24) | magicLo;

            if (magic48 == 0x1772_4538_5090UL)
            {
                var expectedCombinedCrc = br.ReadBits(32);
                if (combinedCrc != expectedCombinedCrc)
                {
                    throw new InvalidDataException(
                        $"BZip2 combined CRC32 mismatch (expected 0x{expectedCombinedCrc:X8}, actual 0x{combinedCrc:X8}).");
                }
                break;
            }

            if (magic48 != 0x3141_5926_5359UL)
            {
                throw new InvalidDataException($"Invalid BZip2 block magic 0x{magic48:X12}.");
            }

            var expectedBlockCrc = br.ReadBits(32);
            if (br.ReadBits(1) != 0)
            {
                throw new NotSupportedException("Deprecated randomized BZip2 blocks are not supported.");
            }

            var origPtr = (int)br.ReadBits(24);
            var seqToUnseq = ReadSymbolMap(ref br, out var nInUse);
            var alphaSize = nInUse + 2;
            var nGroups = (int)br.ReadBits(3);
            if (nGroups is < 2 or > 6)
            {
                throw new InvalidDataException($"Invalid BZip2 Huffman table count {nGroups}.");
            }

            var nSelectors = (int)br.ReadBits(15);
            if (nSelectors is < 1 or > 65536)
            {
                throw new InvalidDataException($"Invalid BZip2 selector count {nSelectors}.");
            }

            var selectors = new byte[nSelectors];
            var selectorMtf = new byte[nGroups];
            for (var i = 0; i < nGroups; i++) selectorMtf[i] = (byte)i;
            for (var i = 0; i < nSelectors; i++)
            {
                var idx = 0;
                while (br.ReadBits(1) == 1)
                {
                    if (++idx >= nGroups)
                    {
                        throw new InvalidDataException("BZip2 selector MTF index out of range.");
                    }
                }

                var val = selectorMtf[idx];
                while (idx > 0)
                {
                    selectorMtf[idx] = selectorMtf[idx - 1];
                    idx--;
                }
                selectorMtf[0] = val;
                selectors[i] = val;
            }

            const int MaxCodeLen = 20;
            var limit = new int[nGroups][];
            var baseArr = new int[nGroups][];
            var perm = new int[nGroups][];
            var minLen = new int[nGroups];
            var maxLen = new int[nGroups];

            for (var g = 0; g < nGroups; g++)
            {
                var lengths = new int[alphaSize];
                var curr = (int)br.ReadBits(5);
                if (curr is < 1 or > MaxCodeLen)
                {
                    throw new InvalidDataException("BZip2 initial Huffman code length out of range.");
                }

                var minL = 32;
                var maxL = 0;
                for (var s = 0; s < alphaSize; s++)
                {
                    while (br.ReadBits(1) == 1)
                    {
                        curr += br.ReadBits(1) == 0 ? 1 : -1;
                        if (curr is < 1 or > MaxCodeLen)
                        {
                            throw new InvalidDataException("BZip2 Huffman code length out of range.");
                        }
                    }

                    lengths[s] = curr;
                    if (curr < minL) minL = curr;
                    if (curr > maxL) maxL = curr;
                }

                minLen[g] = minL;
                maxLen[g] = maxL;
                BuildHuffmanDecodeTable(alphaSize, lengths, minL, maxL, out limit[g], out baseArr[g], out perm[g]);
            }

            var tt = new byte[maxBlockSize];
            var mtf = new byte[nInUse];
            for (var i = 0; i < nInUse; i++) mtf[i] = (byte)i;

            var nBlock = 0;
            var groupNo = -1;
            var groupPos = 0;
            var currentGroup = 0;
            var eob = nInUse + 1;
            var runAcc = 0;
            var runPower = 0;

            while (true)
            {
                if (groupPos == 0)
                {
                    groupNo++;
                    if (groupNo >= nSelectors)
                    {
                        throw new InvalidDataException("BZip2 group index exceeded selector table.");
                    }

                    currentGroup = selectors[groupNo];
                    groupPos = 50;
                }
                groupPos--;

                var zn = minLen[currentGroup];
                var zvec = (int)br.ReadBits(zn);
                while (zvec > limit[currentGroup][zn])
                {
                    zn++;
                    if (zn > maxLen[currentGroup])
                    {
                        throw new InvalidDataException("BZip2 Huffman decode overflow.");
                    }
                    zvec = (zvec << 1) | (int)br.ReadBits(1);
                }

                var sym = perm[currentGroup][zvec - baseArr[currentGroup][zn]];

                if (sym is 0 or 1)
                {
                    runAcc += (sym + 1) << runPower;
                    runPower++;
                    continue;
                }

                if (runAcc > 0)
                {
                    var runByte = seqToUnseq[mtf[0]];
                    if (nBlock + runAcc > maxBlockSize)
                    {
                        throw new InvalidDataException("BZip2 RLE zero-run exceeded block capacity.");
                    }

                    tt.AsSpan(nBlock, runAcc).Fill(runByte);
                    nBlock += runAcc;
                    runAcc = 0;
                    runPower = 0;
                }

                if (sym == eob)
                {
                    break;
                }

                var mtfIdx = sym - 1;
                var ch = mtf[mtfIdx];
                for (var j = mtfIdx; j > 0; j--) mtf[j] = mtf[j - 1];
                mtf[0] = ch;

                if (nBlock >= maxBlockSize)
                {
                    throw new InvalidDataException("BZip2 decoded block exceeded capacity.");
                }

                tt[nBlock++] = seqToUnseq[ch];
            }

            if (origPtr >= nBlock)
            {
                throw new InvalidDataException("BZip2 BWT origPtr out of bounds.");
            }

            var counts = new int[256];
            for (var i = 0; i < nBlock; i++) counts[tt[i]]++;

            var cum = new int[256];
            var sum = 0;
            for (var i = 0; i < 256; i++)
            {
                cum[i] = sum;
                sum += counts[i];
            }

            var next = new int[nBlock];
            for (var i = 0; i < nBlock; i++)
            {
                var b = tt[i];
                next[cum[b]++] = i;
            }

            // Inverse BWT + RLE4 expansion
            var blockCrc = 0xFFFF_FFFFu;
            var tPos = next[origPtr];
            var lastByte = -1;
            var runLen = 0;
            for (var i = 0; i < nBlock; i++)
            {
                var b = tt[tPos];
                tPos = next[tPos];

                if (runLen == 4)
                {
                    int extra = b;
                    if (outMs.Length + extra > maxOutputBytes)
                    {
                        throw new InvalidDataException("BZip2 expanded output exceeds safety limit.");
                    }

                    for (var r = 0; r < extra; r++)
                    {
                        outMs.WriteByte((byte)lastByte);
                        blockCrc = UpdateBzip2Crc32(blockCrc, (byte)lastByte);
                    }
                    runLen = 0;
                    lastByte = -1;
                    continue;
                }

                if (outMs.Length + 1 > maxOutputBytes)
                {
                    throw new InvalidDataException("BZip2 expanded output exceeds safety limit.");
                }

                outMs.WriteByte(b);
                blockCrc = UpdateBzip2Crc32(blockCrc, b);
                if (b == lastByte)
                {
                    runLen++;
                }
                else
                {
                    lastByte = b;
                    runLen = 1;
                }
            }

            var finalizedBlockCrc = ~blockCrc;
            if (finalizedBlockCrc != expectedBlockCrc)
            {
                throw new InvalidDataException(
                    $"BZip2 block CRC32 mismatch (expected 0x{expectedBlockCrc:X8}, actual 0x{finalizedBlockCrc:X8}).");
            }

            combinedCrc = ((combinedCrc << 1) | (combinedCrc >> 31)) ^ finalizedBlockCrc;
        }

        return outMs.ToArray();
    }

    internal static uint UpdateBzip2Crc32(uint crc, byte value)
    {
        crc ^= (uint)value << 24;
        for (var bit = 0; bit < 8; bit++)
        {
            crc = (crc & 0x8000_0000u) != 0 ? (crc << 1) ^ 0x04C1_1DB7u : (crc << 1);
        }

        return crc;
    }

    private static byte[] ReadSymbolMap(ref MsbBitReader br, out int nInUse)
    {
        var inUse16 = br.ReadBits(16);
        var unseq = new byte[256];
        nInUse = 0;
        for (var i = 0; i < 16; i++)
        {
            if (((inUse16 >> (15 - i)) & 1) != 0)
            {
                var sub = br.ReadBits(16);
                for (var j = 0; j < 16; j++)
                {
                    if (((sub >> (15 - j)) & 1) != 0)
                    {
                        unseq[nInUse++] = (byte)((i * 16) + j);
                    }
                }
            }
        }

        if (nInUse == 0)
        {
            throw new InvalidDataException("BZip2 symbol map is empty.");
        }

        return unseq;
    }

    private static void BuildHuffmanDecodeTable(
        int alphaSize,
        int[] lengths,
        int minLen,
        int maxLen,
        out int[] limit,
        out int[] baseArr,
        out int[] perm)
    {
        limit = new int[24];
        baseArr = new int[24];
        perm = new int[alphaSize];

        var pp = 0;
        for (var len = minLen; len <= maxLen; len++)
        {
            for (var s = 0; s < alphaSize; s++)
            {
                if (lengths[s] == len)
                {
                    perm[pp++] = s;
                }
            }
        }

        for (var len = 0; len < 23; len++) baseArr[len] = 0;
        for (var s = 0; s < alphaSize; s++) baseArr[lengths[s] + 1]++;
        for (var len = 1; len < 23; len++) baseArr[len] += baseArr[len - 1];

        for (var len = 0; len < 23; len++) limit[len] = 0;
        var vec = 0;
        for (var len = minLen; len <= maxLen; len++)
        {
            vec += baseArr[len + 1] - baseArr[len];
            limit[len] = vec - 1;
            vec <<= 1;
        }

        for (var len = minLen + 1; len <= maxLen; len++)
        {
            baseArr[len] = ((limit[len - 1] + 1) << 1) - baseArr[len];
        }
    }

    private ref struct MsbBitReader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _pos = 0;
        private ulong _buff = 0;
        private int _live = 0;

        public uint ReadBits(int n)
        {
            while (_live < n)
            {
                if (_pos >= _data.Length)
                {
                    throw new InvalidDataException("Unexpected end of BZip2 bitstream.");
                }

                _buff = (_buff << 8) | _data[_pos++];
                _live += 8;
            }

            _live -= n;
            var mask = n == 32 ? uint.MaxValue : (1u << n) - 1u;
            return (uint)((_buff >> _live) & mask);
        }
    }
}
