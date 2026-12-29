using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Application.Services;

/// <summary>
/// Pure-.NET AOSP <c>payload.bin</c> (<c>CrAU</c> / <c>DeltaArchiveManifest</c>) reader and
/// partition extractor supporting <c>REPLACE</c>, <c>REPLACE_XZ</c>, <c>REPLACE_BZ</c>,
/// <c>ZERO</c>, and <c>DISCARD</c> operations with SHA-256 verification and strict
/// destination containment.
/// </summary>
public static class PayloadBinExtractor
{
    public const int MaxManifestBytes = 64 * 1024 * 1024; // 64 MiB
    public const long MaxPartitionOutputBytes = 16L * 1024 * 1024 * 1024; // 16 GiB

    private static readonly byte[] CrAuMagic = "CrAU"u8.ToArray();

    public static async Task<PayloadManifest> ParseManifestAsync(Stream payloadStream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payloadStream);

        var header = new byte[24];
        var read = await ReadAtMostAsync(payloadStream, header, 20, cancellationToken).ConfigureAwait(false);
        if (read < 20 || !header.AsSpan(0, 4).SequenceEqual(CrAuMagic))
        {
            throw new InvalidDataException("Not a valid AOSP payload.bin (missing 'CrAU' magic header).");
        }

        var formatVersion = BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(4, 8));
        var manifestSizeU64 = BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(12, 8));
        if (formatVersion is < 1 or > 10)
        {
            throw new NotSupportedException($"Unsupported CrAU payload format version {formatVersion}.");
        }

        if (manifestSizeU64 == 0 || manifestSizeU64 > MaxManifestBytes)
        {
            throw new InvalidDataException($"Payload manifest size ({manifestSizeU64:N0} B) exceeds safety limit.");
        }

        uint metadataSigSize = 0;
        long headerBytes = 20;
        if (formatVersion >= 2)
        {
            var sigRead = await ReadAtMostAsync(payloadStream, header.AsMemory(20, 4), 4, cancellationToken).ConfigureAwait(false);
            if (sigRead < 4)
            {
                throw new InvalidDataException("Truncated CrAU v2 payload header (missing metadata signature size).");
            }

            metadataSigSize = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(20, 4));
            if (metadataSigSize > 16 * 1024 * 1024)
            {
                throw new InvalidDataException($"Metadata signature size ({metadataSigSize:N0} B) exceeds safety limit.");
            }

            headerBytes = 24;
        }

        var manifestSize = (int)manifestSizeU64;
        var manifestBytes = new byte[manifestSize];
        var mRead = await ReadAtMostAsync(payloadStream, manifestBytes, manifestSize, cancellationToken).ConfigureAwait(false);
        if (mRead < manifestSize)
        {
            throw new InvalidDataException("Truncated payload.bin DeltaArchiveManifest.");
        }

        var dataBlobStart = headerBytes + manifestSize + metadataSigSize;
        return DecodeManifest(manifestBytes, formatVersion, dataBlobStart);
    }

    public static async Task<PayloadManifest> InspectManifestAsync(string archiveOrPayloadPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(archiveOrPayloadPath) || !File.Exists(archiveOrPayloadPath))
        {
            throw new FileNotFoundException("Firmware archive or payload.bin not found on disk.", archiveOrPayloadPath);
        }

        if (archiveOrPayloadPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            using var zip = ZipFile.OpenRead(archiveOrPayloadPath);
            var entry = zip.Entries.FirstOrDefault(e => e.FullName.Replace('\\', '/').Equals("payload.bin", StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException("ZIP archive does not contain a root payload.bin entry.");

            await using var entryStream = entry.Open();
            return await ParseManifestAsync(entryStream, cancellationToken).ConfigureAwait(false);
        }

        await using var fs = new FileStream(archiveOrPayloadPath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true);
        return await ParseManifestAsync(fs, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<Result<PayloadExtractionResult>> ExtractPartitionsAsync(
        string archiveOrPayloadPath,
        IReadOnlyCollection<string> partitionNames,
        string outputDirectory,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(archiveOrPayloadPath) || !File.Exists(archiveOrPayloadPath))
        {
            return Result<PayloadExtractionResult>.Failure(ErrorCode.ValidationFailed, "Source OTA .zip or payload.bin file was not found on disk.");
        }

        if (partitionNames.Count == 0)
        {
            return Result<PayloadExtractionResult>.Failure(ErrorCode.ValidationFailed, "Specify at least one partition name to extract.");
        }

        if (!LocalDestinationGuard.TryValidateRootDirectory(outputDirectory, out var safeOutDir, out var dirErr))
        {
            return Result<PayloadExtractionResult>.Failure(ErrorCode.ValidationFailed, dirErr ?? "Invalid destination folder.");
        }

        Directory.CreateDirectory(safeOutDir);
        var wanted = new HashSet<string>(partitionNames.Select(n => n.Trim()), StringComparer.OrdinalIgnoreCase);

        try
        {
            if (archiveOrPayloadPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                using var zip = ZipFile.OpenRead(archiveOrPayloadPath);
                var payloadEntry = zip.Entries.FirstOrDefault(e => e.FullName.Replace('\\', '/').Equals("payload.bin", StringComparison.OrdinalIgnoreCase));
                if (payloadEntry is null)
                {
                    return Result<PayloadExtractionResult>.Failure(ErrorCode.ValidationFailed, "Selected .zip does not contain payload.bin.");
                }

                await using var entryStream = payloadEntry.Open();
                return await ExtractFromZipEntryStreamAsync(archiveOrPayloadPath, entryStream, wanted, safeOutDir, progress, cancellationToken)
                    .ConfigureAwait(false);
            }

            await using var fs = new FileStream(archiveOrPayloadPath, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024, useAsync: true);
            return await ExtractFromSeekableStreamAsync(archiveOrPayloadPath, fs, wanted, safeOutDir, progress, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Result<PayloadExtractionResult>.Failure(ErrorCode.Cancelled, "payload.bin extraction was cancelled.");
        }
        catch (Exception ex)
        {
            return Result<PayloadExtractionResult>.Failure(ErrorCode.CommandFailed, $"Failed to extract payload.bin partitions: {ex.Message}");
        }
    }

    private static async Task<Result<PayloadExtractionResult>> ExtractFromSeekableStreamAsync(
        string sourcePath,
        Stream payloadStream,
        HashSet<string> wanted,
        string safeOutDir,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        var manifest = await ParseManifestAsync(payloadStream, cancellationToken).ConfigureAwait(false);
        var targets = manifest.Partitions.Where(p => wanted.Contains(p.PartitionName)).ToList();
        if (targets.Count == 0)
        {
            return Result<PayloadExtractionResult>.Failure(
                ErrorCode.ValidationFailed,
                $"None of the requested partition(s) ({string.Join(", ", wanted)}) were present in payload.bin.");
        }

        if (manifest.MinorVersion > 0)
        {
            var hasDelta = targets.SelectMany(t => t.Operations).Any(op => !IsFullOtaOperation((PayloadInstallOpType)op.RawType));
            if (hasDelta)
            {
                return Result<PayloadExtractionResult>.Failure(
                    ErrorCode.ValidationFailed,
                    $"Selected OTA payload uses incremental delta operations (minor_version={manifest.MinorVersion}); provide a Full OTA payload.bin.");
            }
        }

        var outputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var verified = new List<string>();
        var totalOps = Math.Max(1, targets.Sum(t => Math.Max(1, t.Operations.Count)));
        var doneOps = 0;

        foreach (var part in targets)
        {
            var outRes = await ExtractSinglePartitionSeekableAsync(
                payloadStream,
                manifest,
                part,
                safeOutDir,
                () =>
                {
                    doneOps++;
                    progress?.Report(Math.Clamp((double)doneOps / totalOps, 0.0, 1.0));
                },
                cancellationToken).ConfigureAwait(false);

            if (!outRes.IsSuccess)
            {
                return Result<PayloadExtractionResult>.Failure(outRes.Error);
            }

            outputs[part.PartitionName] = outRes.Value.Path;
            if (outRes.Value.HashVerified)
            {
                verified.Add(part.PartitionName);
            }
        }

        progress?.Report(1.0);
        return Result<PayloadExtractionResult>.Success(new PayloadExtractionResult(sourcePath, outputs, verified));
    }

    // Both standalone and ZIP entrypoints use ParseHeaderAndManifestAsync so MetadataSignatureSize is exact.
    private static async Task<(PayloadManifest Manifest, long MetadataSignatureSize)> ParseHeaderAndManifestAsync(
        Stream payloadStream,
        CancellationToken cancellationToken)
    {
        var header = new byte[24];
        var read = await ReadAtMostAsync(payloadStream, header, 20, cancellationToken).ConfigureAwait(false);
        if (read < 20 || !header.AsSpan(0, 4).SequenceEqual(CrAuMagic))
        {
            throw new InvalidDataException("Not a valid AOSP payload.bin (missing 'CrAU' magic header).");
        }

        var formatVersion = BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(4, 8));
        var manifestSizeU64 = BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(12, 8));
        if (formatVersion is < 1 or > 10)
        {
            throw new NotSupportedException($"Unsupported CrAU payload format version {formatVersion}.");
        }

        if (manifestSizeU64 == 0 || manifestSizeU64 > MaxManifestBytes)
        {
            throw new InvalidDataException($"Payload manifest size ({manifestSizeU64:N0} B) exceeds safety limit.");
        }

        uint metadataSigSize = 0;
        long headerBytes = 20;
        if (formatVersion >= 2)
        {
            var sigRead = await ReadAtMostAsync(payloadStream, header.AsMemory(20, 4), 4, cancellationToken).ConfigureAwait(false);
            if (sigRead < 4)
            {
                throw new InvalidDataException("Truncated CrAU v2 payload header (missing metadata signature size).");
            }

            metadataSigSize = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(20, 4));
            if (metadataSigSize > 16 * 1024 * 1024)
            {
                throw new InvalidDataException($"Metadata signature size ({metadataSigSize:N0} B) exceeds safety limit.");
            }

            headerBytes = 24;
        }

        var manifestSize = (int)manifestSizeU64;
        var manifestBytes = new byte[manifestSize];
        var mRead = await ReadAtMostAsync(payloadStream, manifestBytes, manifestSize, cancellationToken).ConfigureAwait(false);
        if (mRead < manifestSize)
        {
            throw new InvalidDataException("Truncated payload.bin DeltaArchiveManifest.");
        }

        var dataBlobStart = headerBytes + manifestSize + metadataSigSize;
        var manifest = DecodeManifest(manifestBytes, formatVersion, dataBlobStart);
        return (manifest, metadataSigSize);
    }

    private static async Task<Result<(string Path, bool HashVerified)>> ExtractSinglePartitionSeekableAsync(
        Stream payloadStream,
        PayloadManifest manifest,
        PayloadPartitionManifest part,
        string safeOutDir,
        Action onOpCompleted,
        CancellationToken cancellationToken)
    {
        if (part.NewSizeBytes > MaxPartitionOutputBytes)
        {
            return Result<(string, bool)>.Failure(
                ErrorCode.ValidationFailed,
                $"Partition '{part.PartitionName}' declared size ({part.NewSizeBytes:N0} B) exceeds safety limit.");
        }

        var fileName = $"{SanitizePartitionToken(part.PartitionName)}.img";
        if (!LocalDestinationGuard.TryResolveContainedPath(safeOutDir, [fileName], out var outPath, out var pathErr))
        {
            return Result<(string, bool)>.Failure(ErrorCode.ValidationFailed, pathErr ?? "Unsafe partition filename.");
        }

        var blockSize = manifest.BlockSize == 0 ? 4096L : manifest.BlockSize;
        await using (var outFs = new FileStream(outPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 256 * 1024, useAsync: true))
        {
            if (part.NewSizeBytes > 0)
            {
                outFs.SetLength((long)part.NewSizeBytes);
            }

            foreach (var op in part.Operations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var opType = (PayloadInstallOpType)op.RawType;
                if (!IsFullOtaOperation(opType))
                {
                    return Result<(string, bool)>.Failure(
                        ErrorCode.ValidationFailed,
                        $"Partition '{part.PartitionName}' contains delta operation {(PayloadInstallOpType)op.RawType}; only Full OTA partitions can be extracted standalone.");
                }

                byte[]? opData = null;
                if (opType is PayloadInstallOpType.Replace or PayloadInstallOpType.ReplaceXz or PayloadInstallOpType.ReplaceBz)
                {
                    if (op.DataLength > 128L * 1024 * 1024)
                    {
                        return Result<(string, bool)>.Failure(ErrorCode.ValidationFailed, $"Operation payload length ({op.DataLength:N0} B) exceeds block buffer cap.");
                    }

                    var targetOffset = manifest.DataBlobStartOffset + (long)op.DataOffset;
                    payloadStream.Position = targetOffset;
                    var rawBlob = new byte[(int)op.DataLength];
                    var got = await ReadAtMostAsync(payloadStream, rawBlob, rawBlob.Length, cancellationToken).ConfigureAwait(false);
                    if (got < rawBlob.Length)
                    {
                        return Result<(string, bool)>.Failure(ErrorCode.VerificationFailed, $"Unexpected EOF reading operation blob for '{part.PartitionName}'.");
                    }

                    if (op.DataSha256Hash is { Length: 32 })
                    {
                        var actualHash = SHA256.HashData(rawBlob);
                        if (!actualHash.AsSpan().SequenceEqual(op.DataSha256Hash))
                        {
                            return Result<(string, bool)>.Failure(ErrorCode.VerificationFailed, $"SHA-256 mismatch on operation blob in '{part.PartitionName}'.");
                        }
                    }

                    opData = opType switch
                    {
                        PayloadInstallOpType.Replace => rawBlob,
                        PayloadInstallOpType.ReplaceXz => PureXzDecoder.Decompress(rawBlob),
                        PayloadInstallOpType.ReplaceBz => PureBzip2Decoder.Decompress(rawBlob),
                        _ => rawBlob,
                    };
                }

                await WriteOperationExtentsAsync(outFs, blockSize, opType, op.DstExtents, opData, cancellationToken).ConfigureAwait(false);
                onOpCompleted();
            }

            if (part.Operations.Count == 0)
            {
                onOpCompleted();
            }

            await outFs.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        var verified = false;
        if (part.NewSha256Hash is { Length: 32 })
        {
            byte[] actualPartHash;
            await using (var checkFs = new FileStream(outPath, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024, useAsync: true))
            {
                actualPartHash = await SHA256.HashDataAsync(checkFs, cancellationToken).ConfigureAwait(false);
            }

            if (!actualPartHash.AsSpan().SequenceEqual(part.NewSha256Hash))
            {
                try { File.Delete(outPath); } catch { }
                return Result<(string, bool)>.Failure(
                    ErrorCode.VerificationFailed,
                    $"Extracted partition '{part.PartitionName}' failed final SHA-256 verification against payload.bin manifest.");
            }

            verified = true;
        }

        return Result<(string, bool)>.Success((outPath!, verified));
    }

    private static async Task WriteOperationExtentsAsync(
        Stream outFs,
        long blockSize,
        PayloadInstallOpType opType,
        IReadOnlyList<PayloadExtent> extents,
        byte[]? opData,
        CancellationToken cancellationToken)
    {
        if (opType is PayloadInstallOpType.Zero or PayloadInstallOpType.Discard)
        {
            var zeroBuf = new byte[Math.Min(256 * 1024, (int)Math.Max(blockSize, 4096))];
            foreach (var ext in extents)
            {
                outFs.Position = (long)ext.StartBlock * blockSize;
                var rem = (long)ext.NumBlocks * blockSize;
                while (rem > 0)
                {
                    var chunk = (int)Math.Min(zeroBuf.Length, rem);
                    await outFs.WriteAsync(zeroBuf.AsMemory(0, chunk), cancellationToken).ConfigureAwait(false);
                    rem -= chunk;
                }
            }

            return;
        }

        var dataOffset = 0;
        var src = opData ?? [];
        foreach (var ext in extents)
        {
            outFs.Position = (long)ext.StartBlock * blockSize;
            var extentBytes = (long)ext.NumBlocks * blockSize;
            var toWrite = (int)Math.Min(extentBytes, src.Length - dataOffset);
            if (toWrite > 0)
            {
                await outFs.WriteAsync(src.AsMemory(dataOffset, toWrite), cancellationToken).ConfigureAwait(false);
                dataOffset += toWrite;
            }
        }
    }

    internal static async Task<Result<PayloadExtractionResult>> ExtractFromZipEntryStreamAsync(
        string sourcePath,
        Stream zipEntryStream,
        HashSet<string> wanted,
        string safeOutDir,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        var (manifest, sigSize) = await ParseHeaderAndManifestAsync(zipEntryStream, cancellationToken).ConfigureAwait(false);
        if (sigSize > 0)
        {
            await SkipExactAsync(zipEntryStream, sigSize, cancellationToken).ConfigureAwait(false);
        }

        var targets = manifest.Partitions.Where(p => wanted.Contains(p.PartitionName)).ToList();
        if (targets.Count == 0)
        {
            return Result<PayloadExtractionResult>.Failure(
                ErrorCode.ValidationFailed,
                $"None of the requested partition(s) ({string.Join(", ", wanted)}) were present in payload.bin.");
        }

        var blockSize = manifest.BlockSize == 0 ? 4096L : manifest.BlockSize;
        var outputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var verified = new List<string>();
        var openStreams = new Dictionary<string, FileStream>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var opsPlan = new List<(PayloadPartitionManifest Part, PayloadInstallOperation Op)>();
            foreach (var part in targets)
            {
                if (part.NewSizeBytes > MaxPartitionOutputBytes)
                {
                    return Result<PayloadExtractionResult>.Failure(ErrorCode.ValidationFailed, $"Partition '{part.PartitionName}' declared size exceeds safety ceiling.");
                }

                var fileName = $"{SanitizePartitionToken(part.PartitionName)}.img";
                if (!LocalDestinationGuard.TryResolveContainedPath(safeOutDir, [fileName], out var outPath, out var pathErr))
                {
                    return Result<PayloadExtractionResult>.Failure(ErrorCode.ValidationFailed, pathErr ?? "Unsafe partition filename.");
                }

                var fs = new FileStream(outPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 256 * 1024, useAsync: true);
                if (part.NewSizeBytes > 0)
                {
                    fs.SetLength((long)part.NewSizeBytes);
                }

                openStreams[part.PartitionName] = fs;
                outputs[part.PartitionName] = outPath;

                foreach (var op in part.Operations)
                {
                    var opType = (PayloadInstallOpType)op.RawType;
                    if (!IsFullOtaOperation(opType))
                    {
                        return Result<PayloadExtractionResult>.Failure(
                            ErrorCode.ValidationFailed,
                            $"Partition '{part.PartitionName}' uses delta operation {opType}; provide a Full OTA payload.bin.");
                    }

                    opsPlan.Add((part, op));
                }
            }

            // Process data-bearing operations strictly in ascending data_offset order so forward-only Zip Deflate stream needs zero multi-GB temp copy!
            var zeroOps = opsPlan.Where(x => (PayloadInstallOpType)x.Op.RawType is PayloadInstallOpType.Zero or PayloadInstallOpType.Discard).ToList();
            foreach (var (part, op) in zeroOps)
            {
                await WriteOperationExtentsAsync(openStreams[part.PartitionName], blockSize, (PayloadInstallOpType)op.RawType, op.DstExtents, null, cancellationToken)
                    .ConfigureAwait(false);
            }

            var dataOps = opsPlan
                .Where(x => (PayloadInstallOpType)x.Op.RawType is not PayloadInstallOpType.Zero and not PayloadInstallOpType.Discard)
                .OrderBy(x => x.Op.DataOffset)
                .ToList();

            long blobCursor = 0;
            var totalOps = Math.Max(1, dataOps.Count);
            for (var i = 0; i < dataOps.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (part, op) = dataOps[i];
                var opType = (PayloadInstallOpType)op.RawType;
                var opOffset = (long)op.DataOffset;
                if (opOffset < blobCursor)
                {
                    return Result<PayloadExtractionResult>.Failure(ErrorCode.ValidationFailed, "Non-monotonic data_offset in compressed ZIP payload.bin is not supported in streaming mode; extract payload.bin to disk first.");
                }

                if (opOffset > blobCursor)
                {
                    await SkipExactAsync(zipEntryStream, opOffset - blobCursor, cancellationToken).ConfigureAwait(false);
                    blobCursor = opOffset;
                }

                if (op.DataLength > 128L * 1024 * 1024)
                {
                    return Result<PayloadExtractionResult>.Failure(ErrorCode.ValidationFailed, "Operation blob size exceeds safety limit.");
                }

                var rawBlob = new byte[(int)op.DataLength];
                var got = await ReadAtMostAsync(zipEntryStream, rawBlob, rawBlob.Length, cancellationToken).ConfigureAwait(false);
                if (got < rawBlob.Length)
                {
                    return Result<PayloadExtractionResult>.Failure(ErrorCode.VerificationFailed, $"Unexpected EOF reading ZIP payload operation for '{part.PartitionName}'.");
                }

                blobCursor += rawBlob.Length;

                if (op.DataSha256Hash is { Length: 32 } && !SHA256.HashData(rawBlob).AsSpan().SequenceEqual(op.DataSha256Hash))
                {
                    return Result<PayloadExtractionResult>.Failure(ErrorCode.VerificationFailed, $"SHA-256 mismatch on operation blob in '{part.PartitionName}'.");
                }

                var decoded = opType switch
                {
                    PayloadInstallOpType.Replace => rawBlob,
                    PayloadInstallOpType.ReplaceXz => PureXzDecoder.Decompress(rawBlob),
                    PayloadInstallOpType.ReplaceBz => PureBzip2Decoder.Decompress(rawBlob),
                    _ => rawBlob,
                };

                await WriteOperationExtentsAsync(openStreams[part.PartitionName], blockSize, opType, op.DstExtents, decoded, cancellationToken).ConfigureAwait(false);
                progress?.Report(Math.Clamp((double)(i + 1) / totalOps, 0.0, 1.0));
            }

            foreach (var fs in openStreams.Values)
            {
                await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
                await fs.DisposeAsync().ConfigureAwait(false);
            }
            openStreams.Clear();

            foreach (var part in targets)
            {
                if (part.NewSha256Hash is { Length: 32 })
                {
                    byte[] hash;
                    await using (var checkFs = new FileStream(outputs[part.PartitionName], FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024, useAsync: true))
                    {
                        hash = await SHA256.HashDataAsync(checkFs, cancellationToken).ConfigureAwait(false);
                    }

                    if (!hash.AsSpan().SequenceEqual(part.NewSha256Hash))
                    {
                        try { File.Delete(outputs[part.PartitionName]); } catch { }
                        return Result<PayloadExtractionResult>.Failure(
                            ErrorCode.VerificationFailed,
                            $"Extracted partition '{part.PartitionName}' failed final SHA-256 verification.");
                    }

                    verified.Add(part.PartitionName);
                }
            }

            progress?.Report(1.0);
            return Result<PayloadExtractionResult>.Success(new PayloadExtractionResult(sourcePath, outputs, verified));
        }
        finally
        {
            foreach (var fs in openStreams.Values)
            {
                await fs.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static PayloadManifest DecodeManifest(ReadOnlySpan<byte> manifestBytes, ulong formatVersion, long dataBlobStart)
    {
        uint blockSize = 4096;
        uint minorVersion = 0;
        long? maxTimestamp = null;
        bool? snapshotEnabled = null;
        var partitions = new List<PayloadPartitionManifest>();

        var reader = new ProtobufWireReader(manifestBytes);
        while (reader.TryReadTag(out var field, out var wire))
        {
            switch (field)
            {
                case 3 when wire == 0:
                    blockSize = (uint)reader.ReadVarint();
                    break;
                case 12 when wire == 0:
                    minorVersion = (uint)reader.ReadVarint();
                    break;
                case 13 when wire == 2:
                    partitions.Add(DecodePartition(reader.ReadLengthDelimited()));
                    break;
                case 14 when wire == 0:
                    maxTimestamp = (long)reader.ReadVarint();
                    break;
                case 15 when wire == 2:
                    snapshotEnabled = DecodeDynamicPartitionSnapshot(reader.ReadLengthDelimited());
                    break;
                default:
                    reader.SkipField(wire);
                    break;
            }
        }

        return new PayloadManifest(formatVersion, blockSize == 0 ? 4096 : blockSize, minorVersion, maxTimestamp, snapshotEnabled, dataBlobStart, partitions);
    }

    private static bool? DecodeDynamicPartitionSnapshot(ReadOnlySpan<byte> span)
    {
        bool? snapshot = null;
        var r = new ProtobufWireReader(span);
        while (r.TryReadTag(out var field, out var wire))
        {
            if (field == 2 && wire == 0)
            {
                snapshot = r.ReadVarint() != 0;
            }
            else
            {
                r.SkipField(wire);
            }
        }

        return snapshot;
    }

    private static PayloadPartitionManifest DecodePartition(ReadOnlySpan<byte> span)
    {
        var name = string.Empty;
        ulong newSize = 0;
        byte[]? newHash = null;
        var ops = new List<PayloadInstallOperation>();

        var r = new ProtobufWireReader(span);
        while (r.TryReadTag(out var field, out var wire))
        {
            switch (field)
            {
                case 1 when wire == 2:
                    name = Encoding.UTF8.GetString(r.ReadLengthDelimited());
                    break;
                case 6 when wire == 2:
                    DecodePartitionInfo(r.ReadLengthDelimited(), out newSize, out newHash);
                    break;
                case 8 when wire == 2:
                    ops.Add(DecodeInstallOperation(r.ReadLengthDelimited()));
                    break;
                default:
                    r.SkipField(wire);
                    break;
            }
        }

        return new PayloadPartitionManifest(name, newSize, newHash, ops);
    }

    private static void DecodePartitionInfo(ReadOnlySpan<byte> span, out ulong size, out byte[]? hash)
    {
        size = 0;
        hash = null;
        var r = new ProtobufWireReader(span);
        while (r.TryReadTag(out var field, out var wire))
        {
            switch (field)
            {
                case 1 when wire == 0:
                    size = r.ReadVarint();
                    break;
                case 2 when wire == 2:
                    hash = r.ReadLengthDelimited().ToArray();
                    break;
                default:
                    r.SkipField(wire);
                    break;
            }
        }
    }

    private static PayloadInstallOperation DecodeInstallOperation(ReadOnlySpan<byte> span)
    {
        var rawType = 0;
        ulong dataOffset = 0;
        ulong dataLength = 0;
        byte[]? dataHash = null;
        var extents = new List<PayloadExtent>();

        var r = new ProtobufWireReader(span);
        while (r.TryReadTag(out var field, out var wire))
        {
            switch (field)
            {
                case 1 when wire == 0:
                    rawType = (int)r.ReadVarint();
                    break;
                case 2 when wire == 0:
                    dataOffset = r.ReadVarint();
                    break;
                case 3 when wire == 0:
                    dataLength = r.ReadVarint();
                    break;
                case 5 when wire == 2:
                    extents.Add(DecodeExtent(r.ReadLengthDelimited()));
                    break;
                case 6 when wire == 2:
                    dataHash = r.ReadLengthDelimited().ToArray();
                    break;
                default:
                    r.SkipField(wire);
                    break;
            }
        }

        return new PayloadInstallOperation(rawType, dataOffset, dataLength, extents, dataHash);
    }

    private static PayloadExtent DecodeExtent(ReadOnlySpan<byte> span)
    {
        ulong startBlock = 0;
        ulong numBlocks = 0;
        var r = new ProtobufWireReader(span);
        while (r.TryReadTag(out var field, out var wire))
        {
            switch (field)
            {
                case 1 when wire == 0:
                    startBlock = r.ReadVarint();
                    break;
                case 2 when wire == 0:
                    numBlocks = r.ReadVarint();
                    break;
                default:
                    r.SkipField(wire);
                    break;
            }
        }

        return new PayloadExtent(startBlock, numBlocks);
    }

    private static bool IsFullOtaOperation(PayloadInstallOpType type) =>
        type is PayloadInstallOpType.Replace
            or PayloadInstallOpType.ReplaceBz
            or PayloadInstallOpType.ReplaceXz
            or PayloadInstallOpType.Zero
            or PayloadInstallOpType.Discard;

    private static string SanitizePartitionToken(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            sb.Append(char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-' ? ch : '_');
        }

        return sb.Length > 0 ? sb.ToString() : "partition";
    }

    private static async Task<int> ReadAtMostAsync(Stream stream, Memory<byte> dest, int count, CancellationToken ct)
    {
        var total = 0;
        while (total < count)
        {
            var n = await stream.ReadAsync(dest[total..count], ct).ConfigureAwait(false);
            if (n <= 0) break;
            total += n;
        }

        return total;
    }

    private static async Task SkipExactAsync(Stream stream, long bytesToSkip, CancellationToken ct)
    {
        var scratch = new byte[Math.Min(128 * 1024, (int)Math.Min(bytesToSkip, 128 * 1024))];
        var rem = bytesToSkip;
        while (rem > 0)
        {
            var toRead = (int)Math.Min(scratch.Length, rem);
            var n = await stream.ReadAsync(scratch.AsMemory(0, toRead), ct).ConfigureAwait(false);
            if (n <= 0)
            {
                throw new EndOfStreamException("Unexpected end of stream while skipping payload.bin gap.");
            }

            rem -= n;
        }
    }
}
