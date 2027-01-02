using System.Xml;
using System.Xml.Linq;
using DroidForge.Desktop;
using DroidForge.Desktop.ViewModels;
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
            ".github/workflows/ci.yml",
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

    [Fact]
    public void LinuxPackagingMetadataAndScript_EnforceLauncherVersionDepsAndPermissions()
    {
        var repoRoot = FindRepoRoot();
        Assert.NotNull(repoRoot);

        var desktopPath = Path.Combine(repoRoot!, "tools", "packaging", "linux", "droidforge.desktop");
        var controlPath = Path.Combine(repoRoot!, "tools", "packaging", "linux", "DEBIAN", "control.template");
        var scriptPath = Path.Combine(repoRoot!, "scripts", "package-linux.sh");

        var desktop = File.ReadAllText(desktopPath);
        Assert.Contains("Exec=/usr/bin/droidforge\n", desktop.Replace("\r\n", "\n"), StringComparison.Ordinal);
        Assert.DoesNotContain("Exec=DroidForge", desktop, StringComparison.Ordinal);
        Assert.Contains("Categories=Utility;\n", desktop.Replace("\r\n", "\n"), StringComparison.Ordinal);
        Assert.Contains("Icon=droidforge", desktop, StringComparison.Ordinal);
        Assert.Contains("Type=Application", desktop, StringComparison.Ordinal);
        Assert.Contains("Terminal=false", desktop, StringComparison.Ordinal);
        Assert.False(File.ReadAllBytes(desktopPath).Contains((byte)'\r'), "droidforge.desktop must use LF line endings.");

        var control = File.ReadAllText(controlPath);
        Assert.Contains("Version: __VERSION__", control, StringComparison.Ordinal);
        Assert.Contains("Architecture: __DEB_ARCH__", control, StringComparison.Ordinal);
        var substitutedControl = control
            .Replace("__VERSION__", "8.6.0", StringComparison.Ordinal)
            .Replace("__DEB_ARCH__", "amd64", StringComparison.Ordinal);
        Assert.Contains("Version: 8.6.0", substitutedControl, StringComparison.Ordinal);
        Assert.Contains("Architecture: amd64", substitutedControl, StringComparison.Ordinal);
        var dependsLine = control
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Single(l => l.StartsWith("Depends:", StringComparison.Ordinal));
        foreach (var requiredDep in new[] { "libc6", "libfontconfig1", "libgcc-s1", "libice6", "libicu", "libsm6", "libstdc++6", "libx11-6" })
        {
            Assert.Contains(requiredDep, dependsLine, StringComparison.Ordinal);
        }
        Assert.Contains("Recommends: android-sdk-platform-tools, android-sdk-platform-tools-common", control, StringComparison.Ordinal);
        Assert.False(File.ReadAllBytes(controlPath).Contains((byte)'\r'), "control.template must use LF line endings.");

        var script = File.ReadAllText(scriptPath);
        Assert.Contains("VERSION=\"${2:-8.6.0}\"", script, StringComparison.Ordinal);
        Assert.Contains("resolve_deb_version()", script, StringComparison.Ordinal);
        Assert.Contains("printf '%s~%s\\n' \"${BASH_REMATCH[1]}\" \"${BASH_REMATCH[2]}\"", script, StringComparison.Ordinal);
        Assert.Contains("DEB_VERSION=\"$(resolve_deb_version \"$VERSION\")\"", script, StringComparison.Ordinal);
        Assert.Contains("droidforge_${DEB_VERSION}_${DEB_ARCH}.deb", script, StringComparison.Ordinal);
        Assert.Contains("mktemp -d", script, StringComparison.Ordinal);
        Assert.Contains("chmod 0755", script, StringComparison.Ordinal);
        Assert.Contains("chmod 0644", script, StringComparison.Ordinal);
        Assert.Contains("desktop-file-validate", script, StringComparison.Ordinal);
        Assert.Contains("dpkg-deb --build --root-owner-group", script, StringComparison.Ordinal);
        Assert.Contains("THIRD-PARTY-NOTICES.md", script, StringComparison.Ordinal);
        Assert.Contains("DroidForge.Cli.csproj", script, StringComparison.Ordinal);
        Assert.Contains("ln -sf /opt/droidforge/droidforge-cli \"$DEB_ROOT/usr/bin/droidforge-cli\"", script, StringComparison.Ordinal);
        Assert.DoesNotContain("chmod -R +x", script, StringComparison.Ordinal);
        Assert.False(File.ReadAllBytes(scriptPath).Contains((byte)'\r'), "package-linux.sh must use LF line endings.");
    }

    [Fact]
    public void WindowsAndMacOsPackagingScripts_IncludeHeadlessCliPayload()
    {
        var repoRoot = FindRepoRoot();
        Assert.NotNull(repoRoot);

        var winScript = File.ReadAllText(Path.Combine(repoRoot!, "scripts", "package-windows.ps1"));
        Assert.Contains("[string]$Version = \"8.6.0\"", winScript, StringComparison.Ordinal);
        Assert.Contains("DroidForge.Cli.csproj", winScript, StringComparison.Ordinal);
        Assert.Contains("droidforge-cli.exe", winScript, StringComparison.Ordinal);
        Assert.Contains("-(alpha|beta|rc)", winScript, StringComparison.Ordinal);

        var macScriptPath = Path.Combine(repoRoot!, "scripts", "package-macos.sh");
        var macScript = File.ReadAllText(macScriptPath);
        Assert.Contains("VERSION=\"${2:-8.6.0}\"", macScript, StringComparison.Ordinal);
        Assert.Contains("DroidForge.Cli.csproj", macScript, StringComparison.Ordinal);
        Assert.Contains("droidforge-cli", macScript, StringComparison.Ordinal);
        Assert.False(File.ReadAllBytes(macScriptPath).Contains((byte)'\r'), "package-macos.sh must use LF line endings.");
    }

    [Fact]
    public void SolutionVersionMetadataAndChangelog_MatchVersion700()
    {
        var repoRoot = FindRepoRoot();
        Assert.NotNull(repoRoot);

        var props = File.ReadAllText(Path.Combine(repoRoot!, "Directory.Build.props"));
        Assert.Contains("<Version>8.6.0</Version>", props, StringComparison.Ordinal);
        Assert.Contains("<AssemblyVersion>8.6.0.0</AssemblyVersion>", props, StringComparison.Ordinal);
        Assert.Contains("<FileVersion>8.6.0.0</FileVersion>", props, StringComparison.Ordinal);
        Assert.Contains("<InformationalVersion>8.6.0</InformationalVersion>", props, StringComparison.Ordinal);

        var changelog = File.ReadAllText(Path.Combine(repoRoot!, "CHANGELOG.md"));
        Assert.Contains("## [8.6.0]", changelog, StringComparison.Ordinal);
        Assert.Contains("## [8.5.0]", changelog, StringComparison.Ordinal);
        Assert.Contains("## [8.4.0]", changelog, StringComparison.Ordinal);
        Assert.Contains("## [8.3.0]", changelog, StringComparison.Ordinal);
        Assert.Contains("## [8.2.0]", changelog, StringComparison.Ordinal);
        Assert.Contains("## [8.1.0]", changelog, StringComparison.Ordinal);
        Assert.Contains("## [8.0.0]", changelog, StringComparison.Ordinal);
        Assert.Contains("## [7.11.0]", changelog, StringComparison.Ordinal);
        Assert.Contains("## [7.10.0]", changelog, StringComparison.Ordinal);
        Assert.Contains("## [7.9.0]", changelog, StringComparison.Ordinal);
        Assert.Contains("## [7.8.0]", changelog, StringComparison.Ordinal);
        Assert.Contains("## [7.7.0]", changelog, StringComparison.Ordinal);
        Assert.Contains("## [7.6.0]", changelog, StringComparison.Ordinal);
        Assert.Contains("## [7.5.0]", changelog, StringComparison.Ordinal);
        Assert.Contains("## [7.4.0]", changelog, StringComparison.Ordinal);
        Assert.Contains("## [7.3.0]", changelog, StringComparison.Ordinal);
        Assert.Contains("## [7.2.0]", changelog, StringComparison.Ordinal);
        Assert.Contains("## [7.1.0]", changelog, StringComparison.Ordinal);
        Assert.Contains("## [7.0.0]", changelog, StringComparison.Ordinal);
        Assert.Contains("## [6.0.0]", changelog, StringComparison.Ordinal);
        Assert.Contains("## [5.4.0]", changelog, StringComparison.Ordinal);
        Assert.Contains("## [5.3.0]", changelog, StringComparison.Ordinal);
        Assert.Contains("## [5.2.0]", changelog, StringComparison.Ordinal);
        Assert.Contains("## [5.1.0]", changelog, StringComparison.Ordinal);
        Assert.Contains("## [5.0.0]", changelog, StringComparison.Ordinal);
        Assert.Contains("## [4.0.0]", changelog, StringComparison.Ordinal);
        Assert.Contains("## [3.0.0]", changelog, StringComparison.Ordinal);

        var gradle = File.ReadAllText(Path.Combine(repoRoot!, "android", "DroidForgeCompanion", "app", "build.gradle.kts"));
        Assert.Contains("versionCode = 80600", gradle, StringComparison.Ordinal);
        Assert.Contains("versionName = \"8.6.0\"", gradle, StringComparison.Ordinal);

        var exporter = File.ReadAllText(Path.Combine(repoRoot!, "android", "DroidForgeCompanion", "app", "src", "main", "kotlin", "com", "droidforge", "companion", "data", "CompanionDataExporter.kt"));
        Assert.Contains("var versionName = \"8.6.0\"", exporter, StringComparison.Ordinal);
        Assert.Contains("var versionCode = 80600L", exporter, StringComparison.Ordinal);

        var mirrorServer = File.ReadAllText(Path.Combine(repoRoot!, "android", "DroidForgeCompanion", "app", "src", "main", "kotlin", "com", "droidforge", "companion", "mirror", "MirrorServerMain.kt"));
        Assert.DoesNotContain("INFO_OUTPUT_BUFFERS_CHANGED", mirrorServer, StringComparison.Ordinal);

        var releaseWorkflow = File.ReadAllText(Path.Combine(repoRoot!, ".github", "workflows", "release.yml"));
        Assert.Contains("default: '8.6.0'", releaseWorkflow, StringComparison.Ordinal);
        Assert.Contains("actions/checkout@v7", releaseWorkflow, StringComparison.Ordinal);
        Assert.Contains("actions/setup-dotnet@v6", releaseWorkflow, StringComparison.Ordinal);
        Assert.Contains("actions/setup-java@v6", releaseWorkflow, StringComparison.Ordinal);
        Assert.Contains("actions/upload-artifact@v7", releaseWorkflow, StringComparison.Ordinal);
        Assert.Contains("actions/download-artifact@v8", releaseWorkflow, StringComparison.Ordinal);
        Assert.Contains("android-actions/setup-android@v4", releaseWorkflow, StringComparison.Ordinal);
        Assert.Contains("gradle/actions/setup-gradle@v6", releaseWorkflow, StringComparison.Ordinal);
        Assert.Contains("softprops/action-gh-release@v3", releaseWorkflow, StringComparison.Ordinal);
        Assert.Contains("win-arm64", releaseWorkflow, StringComparison.Ordinal);
        Assert.Contains("linux-arm64", releaseWorkflow, StringComparison.Ordinal);
        Assert.Contains("package-android-companion:", releaseWorkflow, StringComparison.Ordinal);
        Assert.Contains("publish-github-release:", releaseWorkflow, StringComparison.Ordinal);
        Assert.Contains("testReleaseUnitTest assembleRelease", releaseWorkflow, StringComparison.Ordinal);
        Assert.Contains("DROIDFORGE_ANDROID_KEYSTORE_BASE64", releaseWorkflow, StringComparison.Ordinal);

        var overviewDoc = File.ReadAllText(Path.Combine(repoRoot!, "docs", "architecture", "overview.md"));
        Assert.Contains("v8.6.0", overviewDoc, StringComparison.Ordinal);
        Assert.Contains("IMirrorAudioDecoder", overviewDoc, StringComparison.Ordinal);
        Assert.Contains("IMirrorAudioSink", overviewDoc, StringComparison.Ordinal);
        Assert.Contains("LocalizationService", overviewDoc, StringComparison.Ordinal);
    }

    [Fact]
    public void AppVersionResolver_ResolvesCurrentVersionStripsMetadataAndAvoidsStaleFallback()
    {
        Assert.Equal("8.6.0", AppVersionResolver.Resolve(typeof(App).Assembly));
        Assert.Equal("8.6.0", MainWindowViewModel.ResolveAppVersion());
        Assert.Equal("8.6.0", AppVersionResolver.ResolveFromMetadata("8.6.0+abc123", new Version(1, 0, 0, 0)));
        Assert.Equal("8.6.0.0", AppVersionResolver.ResolveFromMetadata("  ", new Version(8, 6, 0, 0)));

        var fallback = AppVersionResolver.ResolveFromMetadata(null, null);
        Assert.Equal("8.6.0", fallback);
        Assert.NotEqual("8.5.0", fallback);
        Assert.NotEqual("8.4.0", fallback);
        Assert.NotEqual("8.3.0", fallback);
        Assert.NotEqual("8.2.0", fallback);
        Assert.NotEqual("8.1.0", fallback);
        Assert.NotEqual("8.0.0", fallback);
        Assert.NotEqual("7.11.0", fallback);
        Assert.NotEqual("7.10.0", fallback);
        Assert.NotEqual("7.9.0", fallback);
        Assert.NotEqual("7.8.0", fallback);
        Assert.NotEqual("7.7.0", fallback);
        Assert.NotEqual("7.6.0", fallback);
        Assert.NotEqual("7.5.0", fallback);
        Assert.NotEqual("7.4.0", fallback);
        Assert.NotEqual("7.3.0", fallback);
        Assert.NotEqual("7.2.0", fallback);
        Assert.NotEqual("7.1.0", fallback);
        Assert.NotEqual("7.0.0", fallback);
        Assert.NotEqual("6.0.0", fallback);
        Assert.NotEqual("5.4.0", fallback);
        Assert.NotEqual("5.3.0", fallback);
        Assert.NotEqual("5.2.0", fallback);
        Assert.NotEqual("5.1.0", fallback);
        Assert.NotEqual("5.0.0", fallback);
        Assert.NotEqual("4.0.0", fallback);
        Assert.NotEqual("3.0.0", fallback);
        Assert.NotEqual("2.0.0", fallback);
    }

    [Fact]
    public void DesktopManifestAndMacOsPlistTemplate_ExposeValidCurrentOrTemplatedVersions()
    {
        var repoRoot = FindRepoRoot();
        Assert.NotNull(repoRoot);

        var manifestPath = Path.Combine(repoRoot!, "src", "DroidForge.Desktop", "app.manifest");
        var manifestDoc = XDocument.Load(manifestPath);
        XNamespace asmNamespace = "urn:schemas-microsoft-com:asm.v1";
        var manifestVersion = manifestDoc.Root?
            .Element(asmNamespace + "assemblyIdentity")?
            .Attribute("version")?.Value;
        Assert.Equal("8.6.0.0", manifestVersion);
        Assert.NotEqual("0.1.0.0", manifestVersion);

        var plistPath = Path.Combine(repoRoot!, "tools", "packaging", "macos", "Info.plist.template");
        Assert.False(File.ReadAllBytes(plistPath).Contains((byte)'\r'), "Info.plist.template must use LF line endings.");
        var plistRaw = File.ReadAllText(plistPath);
        Assert.DoesNotContain("<string>0.1.0</string>", plistRaw, StringComparison.Ordinal);

        var readerSettings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore };
        using (var templateReader = XmlReader.Create(new StringReader(plistRaw), readerSettings))
        {
            var templateDoc = XDocument.Load(templateReader);
            var templateDict = templateDoc.Root?.Element("dict");
            Assert.NotNull(templateDict);
            Assert.Equal("__VERSION__", GetPlistStringValue(templateDict!, "CFBundleVersion"));
            Assert.Equal("__VERSION__", GetPlistStringValue(templateDict!, "CFBundleShortVersionString"));
        }

        var substitutedPlist = plistRaw.Replace("__VERSION__", "8.6.0", StringComparison.Ordinal);
        using (var substitutedReader = XmlReader.Create(new StringReader(substitutedPlist), readerSettings))
        {
            var substitutedDoc = XDocument.Load(substitutedReader);
            var substitutedDict = substitutedDoc.Root?.Element("dict");
            Assert.NotNull(substitutedDict);
            Assert.Equal("8.6.0", GetPlistStringValue(substitutedDict!, "CFBundleVersion"));
            Assert.Equal("8.6.0", GetPlistStringValue(substitutedDict!, "CFBundleShortVersionString"));
        }

        var packagingReadmePath = Path.Combine(repoRoot!, "tools", "packaging", "README.md");
        var packagingReadme = File.ReadAllText(packagingReadmePath);
        Assert.Contains("8.6.0", packagingReadme, StringComparison.Ordinal);
        Assert.DoesNotContain("1.0.0", packagingReadme, StringComparison.Ordinal);
    }

    [Fact]
    public void WindowsInstallerTemplates_SupportVersion700SubstitutionAndPreserveUpgradeCode()
    {
        var repoRoot = FindRepoRoot();
        Assert.NotNull(repoRoot);

        XNamespace wixNamespace = "http://wixtoolset.org/schemas/v4/wxs";
        XNamespace wixUiNamespace = "http://wixtoolset.org/schemas/v4/wxs/ui";
        var wxsPath = Path.Combine(repoRoot!, "tools", "packaging", "windows", "Package.wxs");
        var wxsDoc = XDocument.Load(wxsPath);
        var packageElement = wxsDoc.Root?.Element(wixNamespace + "Package");
        Assert.NotNull(packageElement);
        Assert.Equal("$(var.ProductVersion)", packageElement!.Attribute("Version")?.Value);
        Assert.Equal("{8F2E7D14-3B6A-4E21-9D4C-1A8B7E6F5023}", packageElement.Attribute("UpgradeCode")?.Value);
        Assert.Equal("yes", packageElement.Element(wixNamespace + "MajorUpgrade")?.Attribute("AllowSameVersionUpgrades")?.Value);
        var wixUi = packageElement.Element(wixUiNamespace + "WixUI");
        Assert.NotNull(wixUi);
        Assert.Equal("WixUI_FeatureTree", wixUi!.Attribute("Id")?.Value);

        var cliPathFeature = packageElement.Elements(wixNamespace + "Feature")
            .SingleOrDefault(e => e.Attribute("Id")?.Value == "CliPathFeature");
        Assert.NotNull(cliPathFeature);
        Assert.Equal("2", cliPathFeature!.Attribute("Level")?.Value);
        Assert.Equal("yes", cliPathFeature.Attribute("AllowAbsent")?.Value);

        var pathComponent = packageElement.Elements(wixNamespace + "Component")
            .SingleOrDefault(e => e.Attribute("Id")?.Value == "UserPathRegistration");
        Assert.NotNull(pathComponent);
        var envElement = pathComponent!.Element(wixNamespace + "Environment");
        Assert.NotNull(envElement);
        Assert.Equal("DroidForgeUserPath", envElement!.Attribute("Id")?.Value);
        Assert.Equal("PATH", envElement.Attribute("Name")?.Value);
        Assert.Equal("last", envElement.Attribute("Part")?.Value);
        Assert.Equal("no", envElement.Attribute("System")?.Value);
        Assert.Equal("no", envElement.Attribute("Permanent")?.Value);

        Assert.NotNull(packageElement.Elements(wixNamespace + "Component").SingleOrDefault(e => e.Attribute("Id")?.Value == "DesktopShortcut"));
        Assert.True(File.Exists(Path.Combine(repoRoot!, "tools", "packaging", "windows", "License.rtf")));

        XNamespace appxNamespace = "http://schemas.microsoft.com/appx/manifest/foundation/windows10";
        var appxPath = Path.Combine(repoRoot!, "tools", "packaging", "windows", "AppxManifest.xml.template");
        var appxRaw = File.ReadAllText(appxPath);
        var appxDoc = XDocument.Parse(appxRaw);
        var identityElement = appxDoc.Root?.Element(appxNamespace + "Identity");
        Assert.NotNull(identityElement);
        Assert.Equal("__VERSION__.0", identityElement!.Attribute("Version")?.Value);

        var substitutedAppx = appxRaw
            .Replace("__VERSION__", "8.6.0", StringComparison.Ordinal)
            .Replace("__ARCH__", "x64", StringComparison.Ordinal);
        var substitutedAppxDoc = XDocument.Parse(substitutedAppx);
        var substitutedIdentity = substitutedAppxDoc.Root?.Element(appxNamespace + "Identity");
        Assert.NotNull(substitutedIdentity);
        Assert.Equal("8.6.0.0", substitutedIdentity!.Attribute("Version")?.Value);
        Assert.Equal("x64", substitutedIdentity.Attribute("ProcessorArchitecture")?.Value);
    }

    private static string? GetPlistStringValue(XElement dict, string keyName)
    {
        var keyElement = dict.Elements("key")
            .SingleOrDefault(e => string.Equals(e.Value, keyName, StringComparison.Ordinal));
        var valueElement = keyElement?.ElementsAfterSelf().FirstOrDefault();
        return valueElement?.Name == "string" ? valueElement.Value : null;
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
