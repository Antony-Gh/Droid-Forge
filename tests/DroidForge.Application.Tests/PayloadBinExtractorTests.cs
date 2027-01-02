using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using DroidForge.Application.Operations;
using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DroidForge.Application.Tests;

public sealed class PayloadBinExtractorTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "droidforge-payload-tests-" + Guid.NewGuid().ToString("N"));

    // Generated from Python C liblzma (CHECK_CRC32) & libbz2 over exact 4096-byte ANDROID! boot images
    private const string RealXzInitBootBase64 =
        "/Td6WFoAAAFpIt42AgAhARYAAAB0L+Wj4A//AD5dACCThJAokfCi3v7nrvfEOc771BlvROad/oRYKeFdyCf2Q75LfQ6wv863rLLEMhv0Xtix5LZe6+qjxc1nYI8AAAAAIofhcgABVoAgAAAAmyBWCD4wDYsCAAAAAAFZWg==";
    private const string RealBzBootBase64 =
        "QlpoOTFBWSZTWVDXt0oAABd3gsgAAAQgACQhkAC2DdQgQAAACCAAkCgAGgZMgKVSaAaADT1M8DTPblVbsuGOXPTTpv7+kplFPyU+pTVKd0p6SmqU1SmcU8apTCUwlOiUwlNEpwSm9KbEpzSnGP4u5IpwoSChr26U";

    public PayloadBinExtractorTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task PayloadBinExtractor_AndInspectors_ParseInspectExtractAndStageBootAcrossZipAndStandalone()
    {
        var initBootExpected = BuildInitBoot4K();
        var bootExpected = BuildBoot4K();
        var vendorBootFirst4K = new byte[4096];
        Encoding.ASCII.GetBytes("VNDRBOOT").CopyTo(vendorBootFirst4K, 0);
        var vendorBootExpected = new byte[8192];
        vendorBootFirst4K.CopyTo(vendorBootExpected, 0);

        var xzBlob = Convert.FromBase64String(RealXzInitBootBase64);
        var bzBlob = Convert.FromBase64String(RealBzBootBase64);

        var payloadBytes = BuildSyntheticCrAuPayload(
            blockSize: 4096,
            minorVersion: 0,
            partitions:
            [
                (
                    "init_boot",
                    initBootExpected,
                    [(PayloadInstallOpType.ReplaceXz, xzBlob, 0UL, 1UL)]
                ),
                (
                    "boot",
                    bootExpected,
                    [(PayloadInstallOpType.ReplaceBz, bzBlob, 0UL, 1UL)]
                ),
                (
                    "vendor_boot",
                    vendorBootExpected,
                    [
                        (PayloadInstallOpType.Replace, vendorBootFirst4K, 0UL, 1UL),
                        (PayloadInstallOpType.Zero, [], 1UL, 1UL),
                    ]
                ),
            ]);

        var standalonePath = Path.Combine(_tempDir, "payload.bin");
        await File.WriteAllBytesAsync(standalonePath, payloadBytes);

        var otaZipPath = Path.Combine(_tempDir, "pixel-ota.zip");
        using (var zip = ZipFile.Open(otaZipPath, ZipArchiveMode.Create))
        {
            using (var meta = zip.CreateEntry("META-INF/com/android/metadata").Open())
            {
                meta.Write(Encoding.UTF8.GetBytes("pre-device=husky\npost-build=AP2A.241205.013\npost-security-patch-level=2026-12-05\n"));
            }

            using var pl = zip.CreateEntry("payload.bin", CompressionLevel.NoCompression).Open();
            pl.Write(payloadBytes);
        }

        // 1. FirmwareArchiveInspector parses standalone CrAU payload.bin & OTA .zip manifest without extraction
        var binInspect = await FirmwareArchiveInspector.InspectAsync(standalonePath);
        Assert.Equal(FirmwareArchiveKind.OtaPayloadBin, binInspect.Kind);
        Assert.True(binInspect.HasPayloadBin);
        Assert.False(binInspect.HasUnsafeArchiveEntries);
        Assert.Equal(3, binInspect.Partitions.Count);
        Assert.Contains(binInspect.Partitions, p => p.PartitionName == "init_boot" && p.UncompressedBytes == 4096 && p.IsAllowlistedPartition);
        Assert.Contains(binInspect.Partitions, p => p.PartitionName == "vendor_boot" && p.UncompressedBytes == 8192);

        var zipInspect = await FirmwareArchiveInspector.InspectAsync(otaZipPath);
        Assert.Equal(FirmwareArchiveKind.OtaPayloadZip, zipInspect.Kind);
        Assert.True(zipInspect.HasPayloadBin);
        Assert.Equal("husky", zipInspect.DetectedBoard);
        Assert.Equal(3, zipInspect.Partitions.Count);

        // 2. Standalone payload.bin extraction matches expected bytes & verifies SHA-256
        var outBinDir = Path.Combine(_tempDir, "out_bin");
        var extBin = await PayloadBinExtractor.ExtractPartitionsAsync(standalonePath, ["init_boot", "boot", "vendor_boot"], outBinDir);
        Assert.True(extBin.IsSuccess, extBin.Error?.Message);
        Assert.Equal(3, extBin.Value.VerifiedPartitions.Count);
        Assert.Equal(initBootExpected, await File.ReadAllBytesAsync(extBin.Value.ExtractedImagePaths["init_boot"]));
        Assert.Equal(bootExpected, await File.ReadAllBytesAsync(extBin.Value.ExtractedImagePaths["boot"]));
        Assert.Equal(vendorBootExpected, await File.ReadAllBytesAsync(extBin.Value.ExtractedImagePaths["vendor_boot"]));

        // 3. Streaming OTA .zip payload.bin extraction matches expected bytes & verifies SHA-256
        var outZipDir = Path.Combine(_tempDir, "out_zip");
        var extZip = await PayloadBinExtractor.ExtractPartitionsAsync(otaZipPath, ["init_boot", "vendor_boot"], outZipDir);
        Assert.True(extZip.IsSuccess, extZip.Error?.Message);
        Assert.Equal(2, extZip.Value.ExtractedImagePaths.Count);
        Assert.Equal(initBootExpected, await File.ReadAllBytesAsync(extZip.Value.ExtractedImagePaths["init_boot"]));
        Assert.Equal(vendorBootExpected, await File.ReadAllBytesAsync(extZip.Value.ExtractedImagePaths["vendor_boot"]));

        // 4. BootPatchStagingService extracts init_boot automatically from OTA .zip & standalone payload.bin
        var staging = CreateBootStagingService();
        var stageWork = Path.Combine(_tempDir, "stage_work");
        Directory.CreateDirectory(stageWork);
        var stagedFromZip = await staging.PrepareStockBootImageAsync(otaZipPath, stageWork);
        Assert.True(stagedFromZip.IsSuccess, stagedFromZip.Error?.Message);
        Assert.Equal("init_boot", stagedFromZip.Value.TargetPartitionName);
        Assert.Equal("Android Boot/InitBoot (ANDROID! v4)", stagedFromZip.Value.FormatKind);
        Assert.Equal(initBootExpected, await File.ReadAllBytesAsync(stagedFromZip.Value.FilePath));
    }

    [Fact]
    public async Task PayloadBinExtractor_RejectsHashMismatchAndIncrementalDeltaOperations()
    {
        var raw = BuildBoot4K();
        var payloadBytes = BuildSyntheticCrAuPayload(
            blockSize: 4096,
            minorVersion: 0,
            partitions: [("boot", raw, [(PayloadInstallOpType.Replace, raw, 0UL, 1UL)])],
            corruptPartitionHash: true);

        var badPath = Path.Combine(_tempDir, "bad-hash.bin");
        await File.WriteAllBytesAsync(badPath, payloadBytes);

        var outDir = Path.Combine(_tempDir, "out_bad");
        var res = await PayloadBinExtractor.ExtractPartitionsAsync(badPath, ["boot"], outDir);
        Assert.False(res.IsSuccess);
        Assert.Equal(ErrorCode.VerificationFailed, res.Error.Code);
        Assert.False(File.Exists(Path.Combine(outDir, "boot.img")));

        // Incremental delta (SourceBsdiff / MinorVersion = 2) fails cleanly with NotSupported
        var deltaBytes = BuildSyntheticCrAuPayload(
            blockSize: 4096,
            minorVersion: 2,
            partitions: [("boot", raw, [(PayloadInstallOpType.SourceBsdiff, "BSDIFF"u8.ToArray(), 0UL, 1UL)])]);
        var deltaPath = Path.Combine(_tempDir, "delta.bin");
        await File.WriteAllBytesAsync(deltaPath, deltaBytes);

        var deltaRes = await PayloadBinExtractor.ExtractPartitionsAsync(deltaPath, ["boot"], Path.Combine(_tempDir, "out_delta"));
        Assert.False(deltaRes.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, deltaRes.Error.Code);
    }

    [Fact]
    public async Task BootPatchStagingService_StagesMagiskPatchedImageAsAllowlistedPartitionAndRejectsUnallowlistedImg()
    {
        var firmwareSpy = new DummyFirmwareService();
        var sut = new BootPatchStagingService(new StubRegistry(), new DummyFileService(), new DummyTransferQueue(), firmwareSpy);

        var patchedPath = Path.Combine(_tempDir, "magisk_patched-28100_abc.img");
        await File.WriteAllBytesAsync(patchedPath, BuildInitBoot4K());

        var staged = await sut.StageImageInFirmwareLibraryAsync(patchedPath, "Google", "Pixel 9", "init_boot");
        Assert.True(staged.IsSuccess, staged.IsSuccess ? "" : staged.Error.Message);
        Assert.NotNull(firmwareSpy.LastImportedInspection);
        Assert.False(firmwareSpy.LastImportedInspection!.HasUnsafeArchiveEntries);
        Assert.Equal("init_boot", Assert.Single(firmwareSpy.LastImportedInspection.Partitions).PartitionName);
        Assert.Equal("init_boot.img", Path.GetFileName(staged.Value.ArchivePath));

        var disallowedPath = Path.Combine(_tempDir, "userdata.img");
        await File.WriteAllBytesAsync(disallowedPath, [1, 2, 3, 4]);
        var blocked = await sut.StageImageInFirmwareLibraryAsync(disallowedPath, "Google", "Pixel 9", null);
        Assert.False(blocked.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, blocked.Error.Code);
    }

    private static byte[] BuildInitBoot4K()
    {
        var b = new byte[4096];
        "ANDROID!"u8.CopyTo(b);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(40, 4), 4u);
        var pattern = "init_boot_payload_"u8;
        var pos = 44;
        for (var i = 0; i < 100; i++)
        {
            pattern.CopyTo(b.AsSpan(pos));
            pos += pattern.Length;
        }
        return b;
    }

    private static byte[] BuildBoot4K()
    {
        var b = new byte[4096];
        "ANDROID!"u8.CopyTo(b);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(40, 4), 3u);
        var pattern = "kernel_boot_payload_"u8;
        var pos = 44;
        for (var i = 0; i < 90; i++)
        {
            pattern.CopyTo(b.AsSpan(pos));
            pos += pattern.Length;
        }
        return b;
    }

    private static byte[] BuildSyntheticCrAuPayload(
        uint blockSize,
        uint minorVersion,
        IReadOnlyList<(string Name, byte[] FullImage, (PayloadInstallOpType Type, byte[] Blob, ulong StartBlock, ulong NumBlocks)[] Ops)> partitions,
        bool corruptPartitionHash = false)
    {
        using var dataBlobStream = new MemoryStream();
        using var manifestStream = new MemoryStream();

        WriteVarintField(manifestStream, 3, blockSize);
        WriteVarintField(manifestStream, 12, minorVersion);

        foreach (var (name, fullImage, ops) in partitions)
        {
            using var partStream = new MemoryStream();
            WriteBytesField(partStream, 1, Encoding.UTF8.GetBytes(name));

            using var infoStream = new MemoryStream();
            WriteVarintField(infoStream, 1, (ulong)fullImage.Length);
            var hash = SHA256.HashData(fullImage);
            if (corruptPartitionHash) hash[0] ^= 0xFF;
            WriteBytesField(infoStream, 2, hash);
            WriteBytesField(partStream, 6, infoStream.ToArray());

            foreach (var (opType, blob, startBlock, numBlocks) in ops)
            {
                using var opStream = new MemoryStream();
                WriteVarintField(opStream, 1, (ulong)(int)opType);
                if (blob.Length > 0)
                {
                    var offset = (ulong)dataBlobStream.Position;
                    dataBlobStream.Write(blob, 0, blob.Length);
                    WriteVarintField(opStream, 2, offset);
                    WriteVarintField(opStream, 3, (ulong)blob.Length);
                    WriteBytesField(opStream, 6, SHA256.HashData(blob));
                }

                using var extStream = new MemoryStream();
                WriteVarintField(extStream, 1, startBlock);
                WriteVarintField(extStream, 2, numBlocks);
                WriteBytesField(opStream, 5, extStream.ToArray());
                WriteBytesField(partStream, 8, opStream.ToArray());
            }

            WriteBytesField(manifestStream, 13, partStream.ToArray());
        }

        var manifestBytes = manifestStream.ToArray();
        var dataBytes = dataBlobStream.ToArray();

        using var outMs = new MemoryStream();
        outMs.Write("CrAU"u8);
        Span<byte> buf8 = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(buf8, 2UL);
        outMs.Write(buf8);
        BinaryPrimitives.WriteUInt64BigEndian(buf8, (ulong)manifestBytes.Length);
        outMs.Write(buf8);
        Span<byte> buf4 = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(buf4, 0u); // metadata_signature_size = 0
        outMs.Write(buf4);
        outMs.Write(manifestBytes);
        outMs.Write(dataBytes);
        return outMs.ToArray();
    }

    private static void WriteVarintField(Stream s, int fieldNumber, ulong value)
    {
        WriteRawVarint(s, ((ulong)fieldNumber << 3) | 0UL);
        WriteRawVarint(s, value);
    }

    private static void WriteBytesField(Stream s, int fieldNumber, byte[] data)
    {
        WriteRawVarint(s, ((ulong)fieldNumber << 3) | 2UL);
        WriteRawVarint(s, (ulong)data.Length);
        s.Write(data, 0, data.Length);
    }

    private static void WriteRawVarint(Stream s, ulong value)
    {
        while (value >= 0x80)
        {
            s.WriteByte((byte)((value & 0x7F) | 0x80));
            value >>= 7;
        }

        s.WriteByte((byte)value);
    }

    private static IBootPatchStagingService CreateBootStagingService() =>
        new BootPatchStagingService(new StubRegistry(), new DummyFileService(), new DummyTransferQueue(), new DummyFirmwareService());

    private sealed class StubRegistry : IDeviceRegistry
    {
        public IReadOnlyList<AndroidDevice> Devices => [];
        public AndroidDevice? SelectedDevice => null;
        public ConnectionState ConnectionState => new() { AdbTool = new ToolInfo { Kind = ToolKind.Adb, Status = ToolStatus.Available, Path = "adb" } };
        public IReadOnlyList<DeviceSession> Sessions => [];
        public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices => [];
        public event EventHandler? StateChanged { add { } remove { } }
        public void SelectDevice(string? serial) { }
        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<AndroidDevice>>.Success(Devices));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
    }

    private sealed class DummyFileService : IFileManagerService
    {
        public Task<Result<IReadOnlyList<StorageRootEntry>>> DiscoverStorageRootsAsync(string serial, bool includeAdvancedRoots = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<DirectoryListingResult>> ListDirectoryAsync(string serial, RemotePath path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<AdbSyncEntry>> StatPathAsync(string serial, RemotePath path, bool followSymlinks = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<RemotePath> Outcome)> CreateDirectoryAsync(string serial, RemotePath parentDirectory, string folderName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<RemotePath> Outcome)> RenameAsync(string serial, RemotePath sourcePath, string newName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<int> Outcome)> DeleteAsync(string serial, IReadOnlyList<RemotePath> targetPaths, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class DummyTransferQueue : ITransferQueueService
    {
        public IReadOnlyList<TransferJob> Jobs => [];
        public event EventHandler<TransferJob>? JobUpdated { add { } remove { } }
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void StartQueuedJobs() { }
        public Task<Result<TransferJob>> EnqueueDownloadAsync(string serial, RemotePath remoteSource, string hostDestinationDirectory, string? hostFileNameOverride = null, TransferConflictPolicy conflictPolicy = TransferConflictPolicy.Skip, string? expectedSha256 = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<TransferJob>> EnqueueUploadAsync(string serial, string hostSourceFile, RemotePath remoteDestinationDirectory, string? remoteFileNameOverride = null, TransferConflictPolicy conflictPolicy = TransferConflictPolicy.Skip, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> CancelJobAsync(Guid jobId, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<Result<TransferJob>> RetryJobAsync(Guid jobId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<int> ClearTerminalJobsAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<TransferJob?> WaitForJobAsync(Guid jobId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DummyFirmwareService : IFirmwareCenterService
    {
        public FirmwareArchiveInspection? LastImportedInspection { get; private set; }
        public Task<Result<IReadOnlyList<FirmwarePackageRecord>>> ListPackagesAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<FirmwarePackageRecord>>.Success([]));
        public Task<Result<IReadOnlyList<FirmwareHistoryEntry>>> GetHistoryAsync(string? packageId = null, CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<FirmwareHistoryEntry>>.Success([]));
        public async Task<Result<(FirmwarePackageRecord Record, FirmwareArchiveInspection Inspection)>> ImportPackageAsync(FirmwareImportRequest request, CancellationToken cancellationToken = default)
        {
            var inspection = await FirmwareArchiveInspector.InspectAsync(request.ArchivePath, cancellationToken);
            LastImportedInspection = inspection;
            if (inspection.HasUnsafeArchiveEntries)
            {
                return Result<(FirmwarePackageRecord, FirmwareArchiveInspection)>.Failure(ErrorCode.ValidationFailed, string.Join("; ", inspection.Notes));
            }
            var record = new FirmwarePackageRecord("fw-1", request.Manufacturer, request.Model, request.HardwareVariant, request.Region, request.BuildNumber, request.ArchivePath, inspection.SizeBytes, inspection.ComputedSha256, DateTimeOffset.UtcNow);
            return Result<(FirmwarePackageRecord, FirmwareArchiveInspection)>.Success((record, inspection));
        }
        public Task<Result<FirmwareArchiveInspection>> InspectAndVerifyPackageAsync(string packageId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<FirmwareCompatibilityReport>> ValidateCompatibilityAsync(string serial, string packageId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<string>> FlashVerifiedPackageAsync(string serial, string packageId, bool isAdvancedMode, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result> DeletePackageAsync(string packageId, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
    }
}
