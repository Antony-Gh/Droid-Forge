using System.Reflection;

namespace DroidForge.Desktop;

/// <summary>Resolves the displayable DroidForge desktop version from assembly metadata without stale fallbacks.</summary>
internal static class AppVersionResolver
{
    internal const string FallbackVersion = "7.11.0";

    internal static string Resolve(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);

        var informationalVersion = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var assemblyVersion = assembly.GetName().Version;
        return ResolveFromMetadata(informationalVersion, assemblyVersion);
    }

    internal static string ResolveFromMetadata(string? informationalVersion, Version? assemblyVersion)
    {
        if (!string.IsNullOrWhiteSpace(informationalVersion))
        {
            var normalized = informationalVersion.Split('+', 2)[0].Trim();
            if (!string.IsNullOrEmpty(normalized))
            {
                return normalized;
            }
        }

        if (assemblyVersion is not null)
        {
            return assemblyVersion.ToString();
        }

        return FallbackVersion;
    }
}
