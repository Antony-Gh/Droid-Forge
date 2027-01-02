using System.Text.RegularExpressions;
using DroidForge.Infrastructure.Usb;
using DroidForge.Modules;
using DroidForge.Modules.ConnectionCenter;
using DroidForge.Modules.DeviceManager;
using Xunit;

namespace DroidForge.Desktop.Tests;

public sealed partial class Phase1BaselineTests
{
    [Fact]
    public void UsbMonitorAndModuleDescriptors_DoNotContainStalePhasePlaceholders()
    {
        var fallback = new PollingFallbackUsbMonitor();
        Assert.False(fallback.IsNativeMonitoringActive);
        Assert.Equal("Periodic Polling", fallback.MechanismDescription);

        var usbFactorySource = ReadRepoFile("src", "DroidForge.Infrastructure", "Usb", "UsbMonitorFactory.cs");
        Assert.DoesNotContain("macOS IOKit planned", usbFactorySource, StringComparison.OrdinalIgnoreCase);

        var deviceModule = DeviceManagerModule.Descriptor;
        Assert.Equal(ModuleAvailability.Available, deviceModule.Availability);
        Assert.DoesNotContain("Phase 1.5", deviceModule.RoadmapPhase, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            deviceModule.PlannedCapabilities,
            item => item.Contains("Phase 2", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(
            deviceModule.SafetyAndPlatformNotes,
            note => note.Contains("partition writes remain disabled", StringComparison.OrdinalIgnoreCase));

        var connectionModule = ConnectionCenterModule.Descriptor;
        Assert.Equal(ModuleAvailability.Available, connectionModule.Availability);
        Assert.Contains(
            connectionModule.ActiveCapabilities,
            cap => cap.Contains("macOS", StringComparison.Ordinal)
                && cap.Contains("IOKit", StringComparison.Ordinal));
    }

    [Fact]
    public void ArchitectureAndPlatformDocs_MatchV3DatabaseAndActiveSubsystems()
    {
        var overview = ReadRepoFile("docs", "architecture", "overview.md");
        foreach (var expected in new[] { "DatabaseMigrator", "v4", "MacOsIokitUsbMonitor", "DroidForge.Cli", "DroidForgeCompanion" })
        {
            Assert.Contains(expected, overview, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("DroidForge 2.0", overview, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DatabaseMigrator v2", overview, StringComparison.OrdinalIgnoreCase);

        var fileManagerDoc = ReadRepoFile("docs", "architecture", "file-manager.md");
        Assert.DoesNotContain("DatabaseMigrator v2", fileManagerDoc, StringComparison.OrdinalIgnoreCase);

        var matrixDoc = ReadRepoFile("docs", "device-support", "platform-and-device-matrix.md");
        Assert.DoesNotContain("native IOKit planned", matrixDoc, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void GradleWrapperAndGitHubWorkflows_AreAligned()
    {
        var wrapperProps = ReadRepoFile("android", "DroidForgeCompanion", "gradle", "wrapper", "gradle-wrapper.properties");
        Assert.Contains("gradle-8.10.2-bin.zip", wrapperProps, StringComparison.Ordinal);

        string[] workflowNames = ["ci.yml", "release.yml", "build-windows.yml", "build-linux.yml", "build-macos.yml"];
        var workflows = workflowNames.ToDictionary(
            name => name,
            name => ReadRepoFile(".github", "workflows", name));
        Assert.False(File.Exists(Path.Combine(RequireRepoRoot(), ".github", "workflows", "test.yml")),
            "Duplicate test.yml workflow should remain consolidated into ci.yml.");

        foreach (var (name, raw) in workflows)
        {
            Assert.Contains("global-json-file: global.json", raw, StringComparison.Ordinal);
            Assert.False(StaleV20BranchRegex().IsMatch(raw), $"Workflow {name} contains stale v2.0 reference.");
            Assert.False(StaleMainBranchRegex().IsMatch(raw), $"Workflow {name} contains stale 'main' branch reference.");
        }

        foreach (var androidWorkflow in new[] { "ci.yml", "release.yml" })
        {
            var raw = workflows[androidWorkflow];
            var invokesWrapperInCompanion =
                raw.Contains("./gradlew -p android/DroidForgeCompanion", StringComparison.Ordinal)
                || (raw.Contains("working-directory: android/DroidForgeCompanion", StringComparison.Ordinal)
                    && raw.Contains("./gradlew", StringComparison.Ordinal));
            Assert.True(invokesWrapperInCompanion, $"Workflow {androidWorkflow} must invoke ./gradlew for android/DroidForgeCompanion.");
            Assert.DoesNotContain("gradle -p", raw, StringComparison.Ordinal);
            Assert.DoesNotContain("gradle-version:", raw, StringComparison.Ordinal);
        }

        var releaseArtifacts = ExtractArtifactNames(workflows["release.yml"]);
        Assert.NotEmpty(releaseArtifacts);
        Assert.All(releaseArtifacts, name => Assert.StartsWith("droidforge-", name, StringComparison.Ordinal));

        foreach (var buildWorkflow in new[] { "build-windows.yml", "build-linux.yml", "build-macos.yml" })
        {
            var buildArtifacts = ExtractArtifactNames(workflows[buildWorkflow]);
            Assert.NotEmpty(buildArtifacts);
            Assert.All(buildArtifacts, name => Assert.StartsWith("ci-publish-", name, StringComparison.Ordinal));
            Assert.Empty(buildArtifacts.Intersect(releaseArtifacts, StringComparer.Ordinal));
        }
    }

    [Fact]
    public void HelperScripts_ContainNoPersonalPathsOrObsoleteArtifacts()
    {
        var repoRoot = RequireRepoRoot();
        Assert.False(File.Exists(Path.Combine(repoRoot, "scripts", "inspect_round2.py")));

        var scriptsDir = Path.Combine(repoRoot, "scripts");
        var pythonScripts = Directory.EnumerateFiles(scriptsDir, "*.py", SearchOption.TopDirectoryOnly).ToArray();
        Assert.NotEmpty(pythonScripts);

        string[] forbiddenTokens = ["anthonygaius", "RF8NA0LLRJW", "ADB_V2"];
        foreach (var scriptPath in pythonScripts)
        {
            var content = ReadFileShared(scriptPath);
            foreach (var token in forbiddenTokens)
            {
                Assert.DoesNotContain(token, content, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    private static HashSet<string> ExtractArtifactNames(string workflowYaml)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in UploadArtifactNameRegex().Matches(workflowYaml))
        {
            names.Add(match.Groups["name"].Value);
        }
        return names;
    }

    private static string ReadRepoFile(params string[] relativeSegments)
    {
        var path = Path.Combine([RequireRepoRoot(), .. relativeSegments]);
        Assert.True(File.Exists(path), $"Expected repository file to exist: {Path.Combine(relativeSegments)}");
        return ReadFileShared(path);
    }

    private static string ReadFileShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string RequireRepoRoot()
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

        throw new InvalidOperationException("Could not locate DroidForge.sln above test base directory.");
    }

    [GeneratedRegex(@"\bv2\.0\b")]
    private static partial Regex StaleV20BranchRegex();

    [GeneratedRegex(@"\bmain\b")]
    private static partial Regex StaleMainBranchRegex();

    [GeneratedRegex(@"uses:\s*actions/upload-artifact@[^\r\n]+\r?\n\s*with:\r?\n\s*name:\s*(?<name>[A-Za-z0-9._-]+)")]
    private static partial Regex UploadArtifactNameRegex();
}
