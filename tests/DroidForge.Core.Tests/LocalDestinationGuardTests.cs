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
    [InlineData(".AME")]
    [InlineData(".hidden_folder")]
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

    [Fact]
    public void TryEnsureNoReparsePointEscape_AllowsNormalSubdirectoriesAndBlocksSymlinkEscape()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "droidforge-reparse-" + Guid.NewGuid().ToString("N"));
        var safeRoot = Path.Combine(baseDir, "safe");
        var outsideDir = Path.Combine(baseDir, "outside");
        var normalSub = Path.Combine(safeRoot, "sub");
        Directory.CreateDirectory(normalSub);
        Directory.CreateDirectory(outsideDir);

        try
        {
            var normalTarget = Path.Combine(normalSub, "file.bin");
            Assert.True(LocalDestinationGuard.TryEnsureNoReparsePointEscape(safeRoot, normalTarget, out var okErr));
            Assert.Null(okErr);

            // Unique atomic part paths must differ per attempt
            var p1 = LocalDestinationGuard.BuildAtomicPartPath(normalTarget);
            var p2 = LocalDestinationGuard.BuildAtomicPartPath(normalTarget);
            Assert.NotEqual(p1, p2);
            Assert.EndsWith(".droidforge.part", p1, StringComparison.Ordinal);

            // Create a real directory symlink pointing outside safeRoot (when OS permits symlink creation).
            var escapeLink = Path.Combine(safeRoot, "escape_link");
            var createdLink = false;
            try
            {
                Directory.CreateSymbolicLink(escapeLink, outsideDir);
                createdLink = true;
            }
            catch (UnauthorizedAccessException)
            {
                // Windows without Developer Mode / SeCreateSymbolicLinkPrivilege.
            }
            catch (IOException)
            {
            }

            if (createdLink)
            {
                var escapedFile = Path.Combine(escapeLink, "pwned.txt");
                Assert.False(LocalDestinationGuard.TryEnsureNoReparsePointEscape(safeRoot, escapedFile, out var linkErr));
                Assert.Contains("reparse point", linkErr ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            }

            // Trailing separator on root must still recognize root == target cleanly
            var rootWithSep = safeRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            Assert.True(LocalDestinationGuard.TryEnsureNoReparsePointEscape(rootWithSep, safeRoot, out var trailingErr));
            Assert.Null(trailingErr);

            // Dangling symbolic link inside safeRoot MUST be detected and blocked
            var danglingLink = Path.Combine(safeRoot, "dangling_link");
            var createdDangling = false;
            try
            {
                Directory.CreateSymbolicLink(danglingLink, Path.Combine(outsideDir, "nonexistent_target"));
                createdDangling = true;
            }
            catch (UnauthorizedAccessException)
            {
            }
            catch (IOException)
            {
            }

            if (createdDangling)
            {
                var danglingTarget = Path.Combine(danglingLink, "payload.txt");
                Assert.False(LocalDestinationGuard.TryEnsureNoReparsePointEscape(safeRoot, danglingTarget, out var danglingErr));
                Assert.Contains("reparse point", danglingErr ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            }

            // On Windows, OneDrive cloud-sync directories have FileAttributes.ReparsePoint (non-surrogate)
            // and MUST be permitted as user-selected download roots.
            if (OperatingSystem.IsWindows())
            {
                var oneDrive = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "OneDrive");
                if (Directory.Exists(oneDrive))
                {
                    var cloudTarget = Path.Combine(oneDrive, "droidforge_probe.txt");
                    Assert.True(LocalDestinationGuard.TryEnsureNoReparsePointEscape(oneDrive, cloudTarget, out var cloudErr));
                    Assert.Null(cloudErr);
                }
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(baseDir))
                {
                    Directory.Delete(baseDir, recursive: true);
                }
            }
            catch
            {
            }
        }
    }
}
