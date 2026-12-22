namespace DroidForge.Core.Interfaces;

/// <summary>A local first-party Android companion APK discovered on the host filesystem.</summary>
public sealed record CompanionApkCandidate(
    string FilePath,
    bool IsReleaseBuild,
    string SourceDescription);

/// <summary>
/// Discovers locally built or user-placed DroidForge Companion APK artifacts across workspace,
/// packaged companion folders, and per-user tool directories (ADR-003 compliant).
/// </summary>
public interface ICompanionApkLocator
{
    IReadOnlyList<CompanionApkCandidate> DiscoverLocalApks();
}
