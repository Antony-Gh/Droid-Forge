using DroidForge.Core.ValueObjects;
using Xunit;

namespace DroidForge.Core.Tests;

public sealed class LocalDestinationGuardTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("relative\\folder")]
    [InlineData("relative/folder")]
    public void TryValidateRootDirectory_RejectsEmptyAndRelativeRoots(string? root)
    {
        Assert.False(LocalDestinationGuard.TryValidateRootDirectory(root, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("sub/file.txt")]
    [InlineData("sub\\file.txt")]
    [InlineData("CON")]
    [InlineData("nul.txt")]
    [InlineData("COM1")]
    [InlineData("LPT9.log")]
    [InlineData("bad:name.txt")]
    [InlineData("bad*name.txt")]
    [InlineData("trailingdot.")]
    [InlineData("trailingspace ")]
    [InlineData("bad\0name")]
    [InlineData("bad\nname")]
    public void TryValidateHostEntryName_RejectsUnsafeOrReservedNames(string? name)
    {
        Assert.False(LocalDestinationGuard.TryValidateHostEntryName(name, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Theory]
    [InlineData("report.pdf")]
    [InlineData("My Vacation '26 (1).mp4")]
    [InlineData("测试_🚀_café.txt")]
    public void TryValidateHostEntryName_AcceptsSafeCrossPlatformNames(string name)
    {
        Assert.True(LocalDestinationGuard.TryValidateHostEntryName(name, out var error));
        Assert.Null(error);
    }

    [Fact]
    public void TryResolveContainedPath_ContainsValidTargetsAndBlocksTraversal()
    {
        var root = Path.Combine(Path.GetTempPath(), "droidforge-guard-test");

        Assert.True(LocalDestinationGuard.TryResolveContainedPath(root, ["Download", "测试_🚀_café.txt"], out var resolved, out var err));
        Assert.Null(err);
        Assert.StartsWith(Path.GetFullPath(root), resolved, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(".droidforge.part", LocalDestinationGuard.BuildAtomicPartPath(resolved), StringComparison.Ordinal);

        Assert.False(LocalDestinationGuard.TryResolveContainedPath(root, ["..", "escape.txt"], out _, out _));
        Assert.False(LocalDestinationGuard.TryResolveContainedPath(root, ["sub", "..", "escape.txt"], out _, out _));
        Assert.False(LocalDestinationGuard.TryResolveContainedPath(root, ["CON.txt"], out _, out _));
    }
}
