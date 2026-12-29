using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using DroidForge.Core.Models;

namespace DroidForge.Application.Services;

/// <summary>
/// Pure-.NET streaming inspector &amp; extractor for Samsung Odin <c>.tar</c>, <c>.tar.md5</c>, and <c>.pit</c>
/// firmware archives, supporting appended MD5 trailer validation, POSIX/ustar header walking without
/// loading multi-GB archives into memory, and bounded <c>.lz4</c> payload decompression.
/// </summary>
public static partial class SamsungTarMd5Inspector
{
    public const int MaxTarEntries = 512;
    public const long MaxExtractSingleEntryBytes = 16L * 1024 * 1024 * 1024; // 16 GiB (modern super.img)

    private static readonly HashSet<string> AllowlistedOdinPartitions = new(StringComparer.OrdinalIgnoreCase)
    {
        "BOOT", "INIT_BOOT", "VENDOR_BOOT", "DTBO", "RECOVERY", "VBMETA", "VBMETA_SYSTEM", "VBMETA_VENDOR",
        "SUPER", "SYSTEM", "VENDOR", "PRODUCT", "ODM", "USERDATA", "CACHE", "METADATA", "OPTICS", "PRISM",
        "OMR", "MODEM", "NON-HLOS", "RADIO", "CP_DEBUG", "ABL", "XBL", "XBL_CONFIG", "TZ", "HYP", "DEVCFG",
        "AOP", "KEYMASTER", "QUPFW", "IMAGEFV", "UEFISECAPP", "SBOOT", "PARAM", "UP_PARAM", "BOTA0", "BOTA1",
        "BOTA2", "UH", "LDFW", "KEYSTORAGE", "HARX", "TZN", "PIT"
    };

    public static SamsungOdinSlot ClassifySlotByFileName(string filePath)
    {
        var name = Path.GetFileName(filePath);
        if (name.EndsWith(".pit", StringComparison.OrdinalIgnoreCase)) return SamsungOdinSlot.Pit;
        if (name.StartsWith("HOME_CSC_", StringComparison.OrdinalIgnoreCase)) return SamsungOdinSlot.HomeCsc;
        if (name.StartsWith("CSC_", StringComparison.OrdinalIgnoreCase)) return SamsungOdinSlot.CSC;
        if (name.StartsWith("BL_", StringComparison.OrdinalIgnoreCase)) return SamsungOdinSlot.BL;
        if (name.StartsWith("AP_", StringComparison.OrdinalIgnoreCase)) return SamsungOdinSlot.AP;
        if (name.StartsWith("CP_", StringComparison.OrdinalIgnoreCase)) return SamsungOdinSlot.CP;
        if (name.StartsWith("USERDATA_", StringComparison.OrdinalIgnoreCase)) return SamsungOdinSlot.Userdata;
        return SamsungOdinSlot.Unknown;
    }

    public static async Task<SamsungOdinSlotPackage> InspectAsync(
        SamsungOdinSlot slotHint,
        string archivePath,
        CancellationToken cancellationToken = default)
    {
        var fi = new FileInfo(archivePath);
        if (!fi.Exists)
        {
            throw new FileNotFoundException("Samsung Odin archive file not found on disk.", archivePath);
        }

        var classified = ClassifySlotByFileName(archivePath);
        var detectedSlot = slotHint == SamsungOdinSlot.Unknown
            ? classified
            : (slotHint == SamsungOdinSlot.CSC && classified == SamsungOdinSlot.HomeCsc)
                ? SamsungOdinSlot.HomeCsc
                : slotHint;
        var notes = new List<string>();
        var wipesData = detectedSlot == SamsungOdinSlot.CSC;

        if (archivePath.EndsWith(".pit", StringComparison.OrdinalIgnoreCase))
        {
            string pitMd5;
            IReadOnlyList<SamsungPitPartitionEntry>? parsedPit = null;
            await using (var pfs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true))
            {
                pitMd5 = Convert.ToHexStringLower(await MD5.HashDataAsync(pfs, cancellationToken).ConfigureAwait(false));
            }

            if (fi.Length <= 2 * 1024 * 1024)
            {
                var pitBytes = await File.ReadAllBytesAsync(archivePath, cancellationToken).ConfigureAwait(false);
                if (SamsungBinaryPitParser.HasValidMagic(pitBytes))
                {
                    try
                    {
                        parsedPit = SamsungBinaryPitParser.Parse(pitBytes);
                        notes.Add($"Binary PIT 0x12349876 verified ({parsedPit.Count} partition entries).");
                    }
                    catch (InvalidDataException ex)
                    {
                        notes.Add($"PIT binary structure warning: {ex.Message}");
                    }
                }
            }

            if (parsedPit is null)
            {
                notes.Add("Samsung PIT partition layout descriptor detected.");
            }

            return new SamsungOdinSlotPackage(
                SamsungOdinSlot.Pit,
                archivePath,
                fi.Length,
                HasEmbeddedMd5: false,
                Md5Verified: null,
                ExpectedMd5: null,
                ComputedMd5: pitMd5,
                WipesUserDataByDefault: false,
                Entries: [new SamsungOdinPartitionEntry(fi.Name, "PIT", fi.Length, IsLz4Compressed: false, IsAllowlistedForHeimdall: true)],
                Notes: notes,
                PitEntries: parsedPit);
        }

        await using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true);
        var (tarEndOffset, expectedMd5) = TryReadTrailingMd5Footer(fs, fi.Length);
        var hasMd5 = expectedMd5 is not null;

        fs.Seek(0, SeekOrigin.Begin);
        var computedMd5 = await ComputeRangeMd5Async(fs, tarEndOffset, cancellationToken).ConfigureAwait(false);
        bool? md5Ok = hasMd5 ? string.Equals(computedMd5, expectedMd5, StringComparison.OrdinalIgnoreCase) : null;

        if (hasMd5)
        {
            notes.Add(md5Ok == true
                ? $"Samsung .tar.md5 trailer verified ({computedMd5[..12]}...)."
                : $"CRITICAL: .tar.md5 checksum mismatch! Expected {expectedMd5}, actual {computedMd5}. Do NOT flash.");
        }
        else
        {
            notes.Add("Plain .tar archive (no embedded MD5 trailer). Verify source hash externally.");
        }

        if (wipesData)
        {
            notes.Add("WARNING: Standard CSC_* package repartitions userdata and performs a factory wipe. Use HOME_CSC_* to preserve user data.");
        }
        else if (detectedSlot == SamsungOdinSlot.HomeCsc)
        {
            notes.Add("HOME_CSC package preserves existing /data user partition.");
        }

        fs.Seek(0, SeekOrigin.Begin);
        var (entries, hasUnsafe) = WalkTarHeaders(fs, tarEndOffset, notes, cancellationToken);
        int? swRevBinary = SamsungFirmwareSafetyParser.TryParseSwRevBinaryBit(Path.GetFileName(archivePath), out var parsedSwRev)
            ? parsedSwRev
            : null;
        if (swRevBinary is not null)
        {
            notes.Add($"Detected SW REV binary U{SamsungFirmwareSafetyParser.FormatSwRevChar(swRevBinary.Value)}.");
        }

        return new SamsungOdinSlotPackage(
            detectedSlot,
            archivePath,
            fi.Length,
            hasMd5,
            md5Ok,
            expectedMd5,
            computedMd5,
            wipesData,
            entries,
            notes,
            HasUnsafeEntries: hasUnsafe,
            SwRevBinary: swRevBinary);
    }

    /// <summary>
    /// Safely extracts allowlisted image/binary entries from validated Samsung Odin archives into
    /// <paramref name="stagingDirectory"/>, decompressing <c>.lz4</c> entries via <see cref="Lz4FrameDecoder"/>
    /// and re-verifying <c>.tar.md5</c> trailers before extracting.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, string>> ExtractPartitionsForFlashingAsync(
        IReadOnlyList<SamsungOdinSlotPackage> packages,
        string stagingDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(packages);
        return await ExtractPartitionsCoreAsync(packages, stagingDirectory, targetPartitionFilter: null, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Extracts only specific partition entries (e.g., <c>INIT_BOOT</c>, <c>BOOT</c>) from a single inspected
    /// Samsung <c>AP_*</c> <c>.tar</c> / <c>.tar.md5</c> package for stock boot-image patching.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, string>> ExtractSpecificPartitionsAsync(
        SamsungOdinSlotPackage package,
        string stagingDirectory,
        IReadOnlySet<string> targetPartitions,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(targetPartitions);
        return await ExtractPartitionsCoreAsync([package], stagingDirectory, targetPartitions, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<IReadOnlyDictionary<string, string>> ExtractPartitionsCoreAsync(
        IReadOnlyList<SamsungOdinSlotPackage> packages,
        string stagingDirectory,
        IReadOnlySet<string>? targetPartitionFilter,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(stagingDirectory);

        var extractedMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var seenPartitions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var pkg in packages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (pkg.HasUnsafeEntries || pkg.Md5Verified == false)
            {
                throw new InvalidOperationException($"Refusing to extract unsafe or checksum-failed Odin archive: {Path.GetFileName(pkg.FilePath)}.");
            }

            if (pkg.Slot == SamsungOdinSlot.Pit)
            {
                continue;
            }

            await using var fs = new FileStream(pkg.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: false);
            var (tarEndOffset, expectedMd5) = TryReadTrailingMd5Footer(fs, fs.Length);
            if (expectedMd5 is not null)
            {
                fs.Seek(0, SeekOrigin.Begin);
                var actualMd5 = await ComputeRangeMd5Async(fs, tarEndOffset, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(actualMd5, expectedMd5, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"Archive MD5 changed or failed verification prior to extraction: {Path.GetFileName(pkg.FilePath)}.");
                }
            }

            fs.Seek(0, SeekOrigin.Begin);
            foreach (var rawEntry in EnumerateTarEntries(fs, tarEndOffset, cancellationToken))
            {
                if (rawEntry.IsDirectory || FirmwareArchiveInspector.IsUnsafeZipEntryName(rawEntry.Name))
                {
                    continue;
                }

                var fileName = Path.GetFileName(rawEntry.Name.Replace('\\', '/'));
                var (partName, isLz4) = ClassifyPartitionFromEntryName(fileName);
                if (!AllowlistedOdinPartitions.Contains(partName) || partName == "PIT")
                {
                    continue;
                }

                if (targetPartitionFilter is not null && !targetPartitionFilter.Contains(partName))
                {
                    continue;
                }

                if (rawEntry.Size < 0 || rawEntry.Size > MaxExtractSingleEntryBytes)
                {
                    throw new InvalidDataException($"Tar entry '{fileName}' exceeds maximum allowed size.");
                }

                var outName = isLz4 && fileName.EndsWith(".lz4", StringComparison.OrdinalIgnoreCase)
                    ? fileName[..^4]
                    : fileName;
                var outPath = Path.Combine(stagingDirectory, $"{partName}_{Guid.NewGuid():N}_{outName}");

                using var boundedTarSlice = new BoundedReadStream(fs, rawEntry.DataOffset, rawEntry.Size);
                await using var outFile = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: false);
                if (isLz4)
                {
                    Lz4FrameDecoder.DecompressStream(boundedTarSlice, outFile, MaxExtractSingleEntryBytes, cancellationToken);
                }
                else
                {
                    await boundedTarSlice.CopyToAsync(outFile, cancellationToken).ConfigureAwait(false);
                }

                if (seenPartitions.Add(partName))
                {
                    extractedMap[partName] = outPath;
                }
            }
        }

        return extractedMap;
    }

    /// <summary>
    /// Wraps a single verified image (e.g. <c>boot.img</c> or <c>init_boot.img</c>) into a Samsung Odin
    /// <c>ustar</c> container with optional trailing <c>.tar.md5</c> verification line.
    /// </summary>
    public static async Task<OdinTarPackagedImage> CreateSingleImageOdinTarAsync(
        string sourceImgPath,
        string targetImageFileName,
        string outputTarPath,
        bool appendMd5Footer = true,
        CancellationToken cancellationToken = default)
    {
        var fi = new FileInfo(sourceImgPath);
        if (!fi.Exists)
        {
            throw new FileNotFoundException("Source image file not found on disk.", sourceImgPath);
        }

        var cleanEntryName = Path.GetFileName(targetImageFileName.Trim());
        if (string.IsNullOrWhiteSpace(cleanEntryName) ||
            cleanEntryName.Length > 99 ||
            cleanEntryName.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')))
        {
            throw new ArgumentException($"Invalid Odin tar entry filename '{targetImageFileName}'.", nameof(targetImageFileName));
        }

        var outDir = Path.GetDirectoryName(outputTarPath);
        if (!string.IsNullOrWhiteSpace(outDir))
        {
            Directory.CreateDirectory(outDir);
        }

        var header = new byte[512];
        Encoding.ASCII.GetBytes(cleanEntryName).CopyTo(header, 0);
        Encoding.ASCII.GetBytes("0000644\0").CopyTo(header, 100);
        Encoding.ASCII.GetBytes("0000000\0").CopyTo(header, 108);
        Encoding.ASCII.GetBytes("0000000\0").CopyTo(header, 116);
        Encoding.ASCII.GetBytes(Convert.ToString(fi.Length, 8).PadLeft(11, '0') + "\0").CopyTo(header, 124);
        Encoding.ASCII.GetBytes(Convert.ToString(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 8).PadLeft(11, '0') + "\0").CopyTo(header, 136);
        for (var i = 148; i < 156; i++) header[i] = (byte)' ';
        header[156] = (byte)'0';
        Encoding.ASCII.GetBytes("ustar\0").CopyTo(header, 257);
        Encoding.ASCII.GetBytes("00").CopyTo(header, 263);

        var checksum = 0;
        for (var i = 0; i < 512; i++) checksum += header[i];
        Encoding.ASCII.GetBytes(Convert.ToString(checksum, 8).PadLeft(6, '0') + "\0 ").CopyTo(header, 148);

        string md5Hex;
        await using (var outStream = new FileStream(outputTarPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 256 * 1024, useAsync: true))
        {
            using var md5 = MD5.Create();
            await outStream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
            md5.TransformBlock(header, 0, header.Length, null, 0);

            await using (var inStream = new FileStream(sourceImgPath, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024, useAsync: true))
            {
                var buffer = new byte[256 * 1024];
                int read;
                while ((read = await inStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await outStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    md5.TransformBlock(buffer, 0, read, null, 0);
                }
            }

            var pad = (int)((512 - (fi.Length % 512)) % 512);
            if (pad > 0)
            {
                var padBlock = new byte[pad];
                await outStream.WriteAsync(padBlock, cancellationToken).ConfigureAwait(false);
                md5.TransformBlock(padBlock, 0, padBlock.Length, null, 0);
            }

            var eofBlocks = new byte[1024];
            await outStream.WriteAsync(eofBlocks, cancellationToken).ConfigureAwait(false);
            md5.TransformFinalBlock(eofBlocks, 0, eofBlocks.Length);
            md5Hex = Convert.ToHexStringLower(md5.Hash!);

            if (appendMd5Footer)
            {
                var footerLine = Encoding.ASCII.GetBytes($"{md5Hex}  {Path.GetFileName(outputTarPath)}\n");
                await outStream.WriteAsync(footerLine, cancellationToken).ConfigureAwait(false);
            }
        }

        return new OdinTarPackagedImage(
            SourceImagePath: sourceImgPath,
            OutputTarPath: outputTarPath,
            PartitionEntryName: cleanEntryName,
            TarSizeBytes: new FileInfo(outputTarPath).Length,
            Md5Hex: md5Hex,
            IncludesMd5Footer: appendMd5Footer);
    }

    public static (string PartitionName, bool IsLz4Compressed) ClassifyPartitionFromEntryName(string fileName)
    {
        var clean = Path.GetFileName(fileName.Replace('\\', '/'));
        var isLz4 = clean.EndsWith(".lz4", StringComparison.OrdinalIgnoreCase);
        var withoutLz4 = isLz4 ? clean[..^4] : clean;
        var baseName = Path.GetFileNameWithoutExtension(withoutLz4);
        var upper = string.IsNullOrWhiteSpace(baseName) ? withoutLz4.ToUpperInvariant() : baseName.ToUpperInvariant();
        return (upper, isLz4);
    }

    private static (long TarEndOffset, string? ExpectedMd5) TryReadTrailingMd5Footer(FileStream fs, long fileLength)
    {
        if (fileLength < 34)
        {
            return (fileLength, null);
        }

        var tailSize = (int)Math.Min(1024, fileLength);
        fs.Seek(fileLength - tailSize, SeekOrigin.Begin);
        var buf = new byte[tailSize];
        var total = 0;
        while (total < tailSize)
        {
            var r = fs.Read(buf, total, tailSize - total);
            if (r == 0) break;
            total += r;
        }

        var text = Encoding.ASCII.GetString(buf, 0, total);
        var match = Md5FooterPattern().Match(text);
        if (!match.Success)
        {
            return (fileLength, null);
        }

        var md5Group = match.Groups["md5"];
        var byteOffsetFromStart = (fileLength - total) + md5Group.Index;
        return (byteOffsetFromStart, md5Group.Value.ToLowerInvariant());
    }

    private static async Task<string> ComputeRangeMd5Async(Stream stream, long length, CancellationToken ct)
    {
        using var md5 = MD5.Create();
        var buf = new byte[256 * 1024];
        long remaining = length;
        while (remaining > 0)
        {
            var toRead = (int)Math.Min(buf.Length, remaining);
            var read = await stream.ReadAsync(buf.AsMemory(0, toRead), ct).ConfigureAwait(false);
            if (read <= 0) break;
            md5.TransformBlock(buf, 0, read, null, 0);
            remaining -= read;
        }
        md5.TransformFinalBlock([], 0, 0);
        return Convert.ToHexStringLower(md5.Hash!);
    }

    private static (IReadOnlyList<SamsungOdinPartitionEntry> Entries, bool HasUnsafe) WalkTarHeaders(
        Stream fs,
        long tarEndOffset,
        List<string> notes,
        CancellationToken ct)
    {
        var entries = new List<SamsungOdinPartitionEntry>();
        var hasUnsafe = false;

        foreach (var raw in EnumerateTarEntries(fs, tarEndOffset, ct))
        {
            if (entries.Count >= MaxTarEntries)
            {
                hasUnsafe = true;
                notes.Add($"Blocked archive: tar entry count exceeds safety limit ({MaxTarEntries}).");
                break;
            }

            if (FirmwareArchiveInspector.IsUnsafeZipEntryName(raw.Name))
            {
                hasUnsafe = true;
                notes.Add($"Blocked unsafe tar path-traversal entry: '{raw.Name}'.");
                continue;
            }

            if (raw.IsDirectory)
            {
                continue;
            }

            var (partName, isLz4) = ClassifyPartitionFromEntryName(raw.Name);
            var allowlisted = AllowlistedOdinPartitions.Contains(partName);
            entries.Add(new SamsungOdinPartitionEntry(
                raw.Name,
                partName,
                raw.Size,
                isLz4,
                allowlisted));
        }

        if (entries.Count == 0 && !hasUnsafe)
        {
            notes.Add("No partition image entries detected inside tar archive.");
        }

        return (entries, hasUnsafe);
    }

    private static IEnumerable<(string Name, long Size, long DataOffset, bool IsDirectory)> EnumerateTarEntries(
        Stream fs,
        long tarEndOffset,
        CancellationToken ct)
    {
        var header = new byte[512];
        string? gnuLongName = null;

        while (fs.Position + 512 <= tarEndOffset)
        {
            ct.ThrowIfCancellationRequested();
            var read = ReadExactHeader(fs, header);
            if (read < 512 || IsAllZero(header))
            {
                yield break;
            }

            var nameField = ReadNullTerminatedAscii(header, 0, 100);
            var typeFlag = (char)header[156];
            var size = ParseTarOctal(header, 124, 12);
            var prefix = ReadNullTerminatedAscii(header, 345, 155);

            var dataOffset = fs.Position;
            if (size < 0 || dataOffset + size > tarEndOffset)
            {
                yield break;
            }

            // GNU long link target extension ('L')
            if (typeFlag == 'L' && size is > 0 and <= 4096)
            {
                var nameBuf = new byte[(int)size];
                _ = ReadExactHeader(fs, nameBuf);
                gnuLongName = Encoding.UTF8.GetString(nameBuf).TrimEnd('\0', '\r', '\n');
                AdvancePadding(fs, size);
                continue;
            }

            var entryName = gnuLongName
                ?? (string.IsNullOrEmpty(prefix) ? nameField : $"{prefix}/{nameField}");
            gnuLongName = null;

            var isDir = typeFlag == '5' || entryName.EndsWith('/');
            yield return (entryName, size, dataOffset, isDir);

            // Re-align stream in case caller consumed part/all of payload via BoundedReadStream
            var padded = ((size + 511) / 512) * 512;
            fs.Seek(dataOffset + padded, SeekOrigin.Begin);
        }
    }

    private static int ReadExactHeader(Stream fs, byte[] buf)
    {
        var offset = 0;
        while (offset < buf.Length)
        {
            var r = fs.Read(buf, offset, buf.Length - offset);
            if (r <= 0) break;
            offset += r;
        }
        return offset;
    }

    private static void AdvancePadding(Stream fs, long size)
    {
        var rem = size % 512;
        if (rem != 0)
        {
            fs.Seek(512 - rem, SeekOrigin.Current);
        }
    }

    private static bool IsAllZero(byte[] block)
    {
        foreach (var b in block)
        {
            if (b != 0) return false;
        }
        return true;
    }

    private static string ReadNullTerminatedAscii(byte[] buf, int offset, int count)
    {
        var end = offset;
        var limit = offset + count;
        while (end < limit && buf[end] != 0)
        {
            end++;
        }
        return Encoding.ASCII.GetString(buf, offset, end - offset);
    }

    private static long ParseTarOctal(byte[] buf, int offset, int count)
    {
        var s = ReadNullTerminatedAscii(buf, offset, count).Trim();
        if (string.IsNullOrEmpty(s))
        {
            return 0;
        }

        long val = 0;
        foreach (var ch in s)
        {
            if (ch is < '0' or > '7')
            {
                return -1;
            }
            val = (val * 8) + (ch - '0');
        }
        return val;
    }

    private sealed class BoundedReadStream(Stream inner, long startOffset, long length) : Stream
    {
        private long _position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= length) return 0;
            if (inner.Position != startOffset + _position)
            {
                inner.Seek(startOffset + _position, SeekOrigin.Begin);
            }
            var toRead = (int)Math.Min(count, length - _position);
            var r = inner.Read(buffer, offset, toRead);
            _position += r;
            return r;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [GeneratedRegex(@"(?:^|[\r\n\0])(?<md5>[0-9a-fA-F]{32})[ \t]+[^\r\n\0]+\r?\n?$", RegexOptions.CultureInvariant)]
    private static partial Regex Md5FooterPattern();
}
