using System.Text;
using DroidForge.Application.Services;
using Xunit;

namespace DroidForge.Application.Tests;

public sealed class AtomicFileWriterTests : IDisposable
{
    private readonly string _tempDir;

    public AtomicFileWriterTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "droidforge-atomic-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public async Task WriteAllTextAsync_WritesUtf8WithoutBomAndLeavesNoTempFiles()
    {
        var destPath = Path.Combine(_tempDir, "nested", "profile.json");

        await AtomicFileWriter.WriteAllTextAsync(destPath, "{\"name\":\"test\"}");

        var bytes = await File.ReadAllBytesAsync(destPath);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        Assert.Equal("{\"name\":\"test\"}", Encoding.UTF8.GetString(bytes));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(destPath)!, "*.droidforge.part"));
    }

    [Fact]
    public async Task WriteWithStreamAsync_FailurePreservesExistingTargetAndCleansUpTempFile()
    {
        var destPath = Path.Combine(_tempDir, "existing.json");
        await File.WriteAllTextAsync(destPath, "{\"original\":true}");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AtomicFileWriter.WriteWithStreamAsync(
                destPath,
                async (stream, ct) =>
                {
                    await stream.WriteAsync("partial"u8.ToArray(), ct);
                    throw new InvalidOperationException("Simulated write fault");
                },
                overwrite: true));

        Assert.Equal("{\"original\":true}", await File.ReadAllTextAsync(destPath));
        Assert.Empty(Directory.GetFiles(_tempDir, "*.droidforge.part"));
    }

    [Fact]
    public async Task WriteWithStreamAsync_WhenOverwriteFalseAndTargetExists_ThrowsAndCleansUpTempFile()
    {
        var destPath = Path.Combine(_tempDir, "locked.json");
        await File.WriteAllTextAsync(destPath, "original");

        await Assert.ThrowsAsync<IOException>(() =>
            AtomicFileWriter.WriteWithStreamAsync(
                destPath,
                async (stream, ct) => await stream.WriteAsync("replacement"u8.ToArray(), ct),
                overwrite: false));

        Assert.Equal("original", await File.ReadAllTextAsync(destPath));
        Assert.Empty(Directory.GetFiles(_tempDir, "*.droidforge.part"));
    }
}
