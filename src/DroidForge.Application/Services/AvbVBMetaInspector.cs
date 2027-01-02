using System.Buffers.Binary;
using System.Text;
using DroidForge.Core.Models;

namespace DroidForge.Application.Services;

/// <summary>
/// Pure-.NET parser for AOSP Android Verified Boot headers (<c>AVB0</c>) and appended partition
/// footers (<c>AVBf</c>, 64 bytes at EOF) across <c>vbmeta.img</c>, <c>boot.img</c>,
/// <c>init_boot.img</c>, <c>vendor_boot.img</c>, and <c>recovery.img</c>.
/// </summary>
public static class AvbVBMetaInspector
{
    private const int AvbHeaderSize = 256;
    private const int AvbFooterSize = 64;
    private static readonly byte[] Avb0Magic = "AVB0"u8.ToArray();
    private static readonly byte[] AvbfMagic = "AVBf"u8.ToArray();

    public static async Task<AvbInspectionReport> InspectFileAsync(string imagePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
        {
            throw new FileNotFoundException("Image file was not found.", imagePath);
        }

        await using var fs = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
        if (fs.Length < AvbHeaderSize)
        {
            throw new InvalidDataException($"File is smaller than 256-byte AVB0 header ({fs.Length} B).");
        }

        var head = new byte[AvbHeaderSize];
        await ReadExactAsync(fs, head, cancellationToken).ConfigureAwait(false);

        long vbmetaOffset;
        long? originalImageSize = null;
        string locationKind;

        if (head.AsSpan(0, 4).SequenceEqual(Avb0Magic))
        {
            vbmetaOffset = 0;
            locationKind = "StandaloneAVB0";
        }
        else if (fs.Length >= AvbFooterSize)
        {
            var footer = new byte[AvbFooterSize];
            fs.Position = fs.Length - AvbFooterSize;
            await ReadExactAsync(fs, footer, cancellationToken).ConfigureAwait(false);
            if (!footer.AsSpan(0, 4).SequenceEqual(AvbfMagic))
            {
                throw new InvalidDataException("Image contains neither a leading AVB0 header nor a trailing AVBf footer.");
            }

            var origU64 = BinaryPrimitives.ReadUInt64LittleEndian(footer.AsSpan(12, 8)) == 0
                ? BinaryPrimitives.ReadUInt64BigEndian(footer.AsSpan(12, 8))
                : BinaryPrimitives.ReadUInt64BigEndian(footer.AsSpan(12, 8)); // AVBf fields are big-endian per libavb spec.
            var offsetU64 = BinaryPrimitives.ReadUInt64BigEndian(footer.AsSpan(20, 8));
            if (offsetU64 > (ulong)(fs.Length - AvbHeaderSize))
            {
                throw new InvalidDataException($"AVBf vbmeta_offset ({offsetU64}) points past end of file.");
            }

            vbmetaOffset = (long)offsetU64;
            originalImageSize = checked((long)origU64);
            locationKind = "EmbeddedAVBfFooter";
            fs.Position = vbmetaOffset;
            await ReadExactAsync(fs, head, cancellationToken).ConfigureAwait(false);
            if (!head.AsSpan(0, 4).SequenceEqual(Avb0Magic))
            {
                throw new InvalidDataException("AVBf footer vbmeta_offset does not point to a valid AVB0 header.");
            }
        }
        else
        {
            throw new InvalidDataException("Image does not contain AVB0 metadata.");
        }

        var auxSize = BinaryPrimitives.ReadUInt64BigEndian(head.AsSpan(20, 8));
        var authSize = BinaryPrimitives.ReadUInt64BigEndian(head.AsSpan(12, 8));
        byte[]? auxBytes = null;
        if (auxSize > 0 && auxSize <= 4 * 1024 * 1024)
        {
            var auxStart = vbmetaOffset + AvbHeaderSize + (long)authSize;
            if (auxStart + (long)auxSize <= fs.Length)
            {
                auxBytes = new byte[(int)auxSize];
                fs.Position = auxStart;
                await ReadExactAsync(fs, auxBytes, cancellationToken).ConfigureAwait(false);
            }
        }

        return ParseVbmetaHeader(imagePath, locationKind, vbmetaOffset, originalImageSize, head, auxBytes);
    }

    public static AvbInspectionReport ParseVbmetaHeader(
        string imagePath,
        string headerLocationKind,
        long vbmetaOffset,
        long? originalImageSize,
        ReadOnlySpan<byte> header256,
        ReadOnlySpan<byte> auxiliaryBlock = default)
    {
        if (header256.Length < AvbHeaderSize || !header256[..4].SequenceEqual(Avb0Magic))
        {
            throw new InvalidDataException("Missing AVB0 header magic.");
        }

        var major = BinaryPrimitives.ReadUInt32BigEndian(header256.Slice(4, 4));
        var minor = BinaryPrimitives.ReadUInt32BigEndian(header256.Slice(8, 4));
        var algoRaw = BinaryPrimitives.ReadUInt32BigEndian(header256.Slice(28, 4));
        var descriptorsOffset = BinaryPrimitives.ReadUInt64BigEndian(header256.Slice(96, 8));
        var descriptorsSize = BinaryPrimitives.ReadUInt64BigEndian(header256.Slice(104, 8));
        var rollbackIndex = BinaryPrimitives.ReadUInt64BigEndian(header256.Slice(112, 8));
        var flags = BinaryPrimitives.ReadUInt32BigEndian(header256.Slice(120, 4));
        var rollbackLocation = BinaryPrimitives.ReadUInt32BigEndian(header256.Slice(124, 4));
        var releaseString = ReadNullTerminatedAscii(header256.Slice(128, 48));

        var algoName = Enum.IsDefined(typeof(AvbAlgorithmType), algoRaw)
            ? ((AvbAlgorithmType)algoRaw).ToString().ToUpperInvariant()
            : $"UNKNOWN({algoRaw})";
        var isSigned = algoRaw != 0;
        var hashtreeDisabled = (flags & 0x1u) != 0;
        var verificationDisabled = (flags & 0x2u) != 0;

        var descriptors = ParseDescriptors(auxiliaryBlock, descriptorsOffset, descriptorsSize);

        var warnings = new List<string>();
        if (!isSigned)
        {
            warnings.Add("AVB algorithm is NONE (unsigned metadata block).");
        }
        if (hashtreeDisabled)
        {
            warnings.Add("AVB_VBMETA_IMAGE_FLAGS_HASHTREE_DISABLED (dm-verity disabled flag set).");
        }
        if (verificationDisabled)
        {
            warnings.Add("AVB_VBMETA_IMAGE_FLAGS_VERIFICATION_DISABLED (AVB verification disabled flag set).");
        }

        var warnTag = warnings.Count > 0 ? $" • {warnings.Count} security warning(s)" : " • Verification enabled";
        var summary = $"AVB {major}.{minor} ({headerLocationKind}) • {algoName} • rollback_idx={rollbackIndex} (loc={rollbackLocation}) • flags=0x{flags:X} • {descriptors.Count} descriptor(s){warnTag}";

        return new AvbInspectionReport(
            ImagePath: imagePath,
            HeaderLocationKind: headerLocationKind,
            VbmetaOffset: vbmetaOffset,
            OriginalImageSize: originalImageSize,
            RequiredLibavbVersion: $"{major}.{minor}",
            AlgorithmName: algoName,
            IsSigned: isSigned,
            RollbackIndex: rollbackIndex,
            RollbackIndexLocation: rollbackLocation,
            Flags: flags,
            IsHashtreeDisabled: hashtreeDisabled,
            IsVerificationDisabled: verificationDisabled,
            ReleaseString: releaseString,
            Descriptors: descriptors,
            SecurityWarnings: warnings,
            Summary: summary);
    }

    private static IReadOnlyList<AvbDescriptorSummary> ParseDescriptors(
        ReadOnlySpan<byte> aux,
        ulong descriptorsOffset,
        ulong descriptorsSize)
    {
        var list = new List<AvbDescriptorSummary>();
        if (aux.IsEmpty || descriptorsSize == 0 || descriptorsOffset + descriptorsSize > (ulong)aux.Length)
        {
            return list;
        }

        var span = aux.Slice((int)descriptorsOffset, (int)descriptorsSize);
        var pos = 0;
        while (pos + 16 <= span.Length)
        {
            var tag = BinaryPrimitives.ReadUInt64BigEndian(span.Slice(pos, 8));
            var numFollowing = BinaryPrimitives.ReadUInt64BigEndian(span.Slice(pos + 8, 8));
            var bodyStart = pos + 16;
            if (numFollowing > (ulong)(span.Length - bodyStart))
            {
                break;
            }

            var body = span.Slice(bodyStart, (int)numFollowing);
            list.Add(DescribeTag(tag, body));

            var totalBytes = 16 + (int)numFollowing;
            var padded = (totalBytes + 7) & ~7;
            pos += Math.Max(16, padded);
        }

        return list;
    }

    private static AvbDescriptorSummary DescribeTag(ulong tag, ReadOnlySpan<byte> body)
    {
        switch (tag)
        {
            case 0 when body.Length >= 16:
            {
                var kLen = (int)BinaryPrimitives.ReadUInt64BigEndian(body[..8]);
                var vLen = (int)BinaryPrimitives.ReadUInt64BigEndian(body.Slice(8, 8));
                var key = kLen > 0 && 16 + kLen <= body.Length ? Encoding.UTF8.GetString(body.Slice(16, kLen)) : "?";
                var val = vLen > 0 && 16 + kLen + 1 + vLen <= body.Length ? Encoding.UTF8.GetString(body.Slice(16 + kLen + 1, vLen)) : "";
                return new AvbDescriptorSummary("Property", $"{key}={val}");
            }
            case 1:
                return new AvbDescriptorSummary("Hashtree", $"{body.Length} B descriptor");
            case 2 when body.Length >= 48:
            {
                var imgSize = BinaryPrimitives.ReadUInt64BigEndian(body[..8]);
                var pNameLen = (int)BinaryPrimitives.ReadUInt32BigEndian(body.Slice(40, 4));
                var digestLen = (int)BinaryPrimitives.ReadUInt32BigEndian(body.Slice(48, 4));
                var saltLen = (int)BinaryPrimitives.ReadUInt32BigEndian(body.Slice(44, 4));
                var alg = ReadNullTerminatedAscii(body.Slice(8, 32));
                var pName = pNameLen > 0 && 64 + pNameLen <= body.Length
                    ? Encoding.UTF8.GetString(body.Slice(64, Math.Min(pNameLen, 128)))
                    : "partition";
                var digOffset = 64 + pNameLen + saltLen;
                var digHex = digestLen > 0 && digOffset + digestLen <= body.Length
                    ? Convert.ToHexStringLower(body.Slice(digOffset, Math.Min(digestLen, 8))) + "…"
                    : "";
                return new AvbDescriptorSummary("Hash", $"{pName} ({imgSize:N0} B, {alg} {digHex})");
            }
            case 3 when body.Length >= 16:
            {
                var cmdLen = (int)BinaryPrimitives.ReadUInt32BigEndian(body.Slice(12, 4));
                var cmd = cmdLen > 0 && 16 + cmdLen <= body.Length ? Encoding.UTF8.GetString(body.Slice(16, Math.Min(cmdLen, 200))) : "";
                return new AvbDescriptorSummary("KernelCmdline", cmd);
            }
            case 4 when body.Length >= 16:
            {
                var loc = BinaryPrimitives.ReadUInt32BigEndian(body[..4]);
                var pLen = (int)BinaryPrimitives.ReadUInt32BigEndian(body.Slice(4, 4));
                var pName = pLen > 0 && 16 + pLen <= body.Length ? Encoding.UTF8.GetString(body.Slice(16, Math.Min(pLen, 128))) : "?";
                return new AvbDescriptorSummary("ChainPartition", $"{pName} (rollback_loc={loc})");
            }
            default:
                return new AvbDescriptorSummary($"Tag({tag})", $"{body.Length} B");
        }
    }

    private static string ReadNullTerminatedAscii(ReadOnlySpan<byte> bytes)
    {
        var nul = bytes.IndexOf((byte)0);
        var slice = nul >= 0 ? bytes[..nul] : bytes;
        return Encoding.ASCII.GetString(slice).Trim();
    }

    private static async Task ReadExactAsync(Stream s, byte[] buf, CancellationToken ct)
    {
        var off = 0;
        while (off < buf.Length)
        {
            var n = await s.ReadAsync(buf.AsMemory(off, buf.Length - off), ct).ConfigureAwait(false);
            if (n <= 0) throw new EndOfStreamException("Unexpected EOF reading AVB metadata.");
            off += n;
        }
    }
}
