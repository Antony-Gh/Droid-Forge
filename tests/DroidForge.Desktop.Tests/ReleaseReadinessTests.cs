using System.Xml.Linq;
using DroidForge.Modules;
using Xunit;

namespace DroidForge.Desktop.Tests;

public sealed class ReleaseReadinessTests
{
    [Fact]
    public void ModuleCatalog_AllTwelveModulesAreActiveWithZeroPlannedPlaceholders()
    {
        Assert.Equal(12, ModuleCatalog.All.Count);
        foreach (var module in ModuleCatalog.All)
        {
            Assert.Equal(ModuleAvailability.Available, module.Availability);
            Assert.NotEmpty(module.Title);
        }
    }

    [Fact]
    public void Phase7PackagingTemplatesAndScripts_ExistAndAreValidXml()
    {
        var repoRoot = FindRepoRoot();
        Assert.NotNull(repoRoot);

        string[] requiredFiles =
        [
            "tools/packaging/windows/Package.wxs",
            "tools/packaging/windows/AppxManifest.xml.template",
            "tools/packaging/macos/Info.plist.template",
            "tools/packaging/macos/entitlements.plist",
            "tools/packaging/linux/droidforge.desktop",
            "tools/packaging/linux/DEBIAN/control.template",
            "scripts/package-windows.ps1",
            "scripts/package-macos.sh",
            "scripts/package-linux.sh",
            ".github/workflows/release.yml",
        ];

        foreach (var rel in requiredFiles)
        {
            var full = Path.Combine(repoRoot!, rel.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(full), $"Expected Phase 7 packaging artifact to exist: {rel}");
        }

        // Validate XML packaging templates parse cleanly
        string[] xmlFiles =
        [
            "tools/packaging/windows/Package.wxs",
            "tools/packaging/windows/AppxManifest.xml.template",
            "tools/packaging/macos/entitlements.plist",
        ];

        foreach (var rel in xmlFiles)
        {
            var full = Path.Combine(repoRoot!, rel.Replace('/', Path.DirectorySeparatorChar));
            var doc = XDocument.Load(full);
            Assert.NotNull(doc.Root);
        }
    }

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "DroidForge.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        return null;
    }
}
