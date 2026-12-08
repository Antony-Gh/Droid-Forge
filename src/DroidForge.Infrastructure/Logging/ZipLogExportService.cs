using System.IO.Compression;
using DroidForge.Core.Interfaces;
using DroidForge.Infrastructure.Storage;
using DroidForge.Platform.Abstractions;

namespace DroidForge.Infrastructure.Logging;

/// <summary>Packages log files into a zip bundle safely even while Serilog holds the active log file open.</summary>
public sealed class ZipLogExportService : ILogExportService
{
    private readonly IRuntimeStoragePaths _runtimeStoragePaths;

    public ZipLogExportService(IRuntimeStoragePaths runtimeStoragePaths)
    {
        _runtimeStoragePaths = runtimeStoragePaths ?? throw new ArgumentNullException(nameof(runtimeStoragePaths));
    }

    public ZipLogExportService(IPlatformService platformService)
    {
        ArgumentNullException.ThrowIfNull(platformService);
        _runtimeStoragePaths = new RuntimeStoragePaths(platformService);
    }

    public string LogDirectory => _runtimeStoragePaths.EffectiveLogDirectory;

    public async Task<int> ExportAsync(string destinationFile, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationFile);
        if (!Path.IsPathFullyQualified(destinationFile))
        {
            throw new ArgumentException("Destination export path must be fully qualified.", nameof(destinationFile));
        }

        var targetDir = Path.GetDirectoryName(destinationFile);
        if (!string.IsNullOrWhiteSpace(targetDir))
        {
            Directory.CreateDirectory(targetDir);
        }

        if (File.Exists(destinationFile))
        {
            File.Delete(destinationFile);
        }

        await using var zipStream = new FileStream(destinationFile, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: false);

        if (!Directory.Exists(LogDirectory))
        {
            return 0;
        }

        var files = Directory.GetFiles(LogDirectory, "*.log", SearchOption.TopDirectoryOnly);
        var exportedCount = 0;

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = archive.CreateEntry(Path.GetFileName(file), CompressionLevel.Optimal);
            await using var entryStream = entry.Open();
            await using var sourceStream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            await sourceStream.CopyToAsync(entryStream, cancellationToken).ConfigureAwait(false);
            exportedCount++;
        }

        return exportedCount;
    }
}
