namespace DroidForge.Platform.Abstractions;

/// <summary>Abstraction over process environment access so platform logic can be unit tested.</summary>
public interface IPlatformEnvironment
{
    string? GetEnvironmentVariable(string name);

    string GetFolderPath(Environment.SpecialFolder folder);

    /// <summary>Directory containing the running application.</summary>
    string ApplicationBaseDirectory { get; }

    char PathListSeparator { get; }
}

/// <summary>Production implementation backed by <see cref="Environment"/>.</summary>
public sealed class SystemPlatformEnvironment : IPlatformEnvironment
{
    public string? GetEnvironmentVariable(string name) => Environment.GetEnvironmentVariable(name);

    public string GetFolderPath(Environment.SpecialFolder folder) =>
        Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);

    public string ApplicationBaseDirectory => AppContext.BaseDirectory;

    public char PathListSeparator => Path.PathSeparator;
}
