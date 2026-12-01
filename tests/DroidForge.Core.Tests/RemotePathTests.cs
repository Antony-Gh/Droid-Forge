using DroidForge.Core.ValueObjects;
using Xunit;

namespace DroidForge.Core.Tests;

public sealed class RemotePathTests
{
    [Theory]
    [InlineData("/", "/")]
    [InlineData("///", "/")]
    [InlineData("/sdcard/", "/sdcard")]
    [InlineData("/storage//emulated///0/Download/", "/storage/emulated/0/Download")]
    [InlineData("/storage/emulated/0/测试_🚀_café.txt", "/storage/emulated/0/测试_🚀_café.txt")]
    [InlineData("/storage/emulated/0/My Vacation '26 (1).mp4", "/storage/emulated/0/My Vacation '26 (1).mp4")]
    public void TryCreate_NormalizesValidAbsolutePosixPaths(string input, string expected)
    {
        Assert.True(RemotePath.TryCreate(input, out var path));
        Assert.Equal(expected, path.Value.Value);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("sdcard/Download")]
    [InlineData("relative.txt")]
    [InlineData("/sdcard/../etc/passwd")]
    [InlineData("/sdcard/./file.txt")]
    [InlineData("/sdcard/bad\0null")]
    [InlineData("/sdcard/bad\nline")]
    [InlineData("/sdcard/bad\rreturn")]
    public void TryCreate_RejectsInvalidAndTraversalPaths(string? input)
    {
        Assert.False(RemotePath.TryCreate(input, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void Properties_AndCombine_WorkSafely()
    {
        var root = RemotePath.Root;
        Assert.True(root.IsRoot);
        Assert.True(root.IsProtectedSystemRoot);
        Assert.Equal("/", root.FileName);
        Assert.Equal(root, root.Parent);

        var sdcard = RemotePath.Create("/storage/emulated/0");
        Assert.True(sdcard.IsProtectedSystemRoot);

        var downloads = sdcard.Combine("Download");
        Assert.Equal("/storage/emulated/0/Download", downloads.Value);
        Assert.Equal("Download", downloads.FileName);
        Assert.Equal(sdcard, downloads.Parent);
        Assert.False(downloads.IsProtectedSystemRoot);

        Assert.False(downloads.TryCombine("..", out _, out _));
        Assert.False(downloads.TryCombine("sub/dir", out _, out _));
        Assert.False(downloads.TryCombine("bad\0name", out _, out _));
        Assert.False(downloads.TryCombine("bad\nname", out _, out _));
    }
}
