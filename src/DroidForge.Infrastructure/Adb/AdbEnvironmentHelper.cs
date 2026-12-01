namespace DroidForge.Infrastructure.Adb;

internal static class AdbEnvironmentHelper
{
    public const string AdbHomeOverrideVariable = "DROIDFORGE_ADB_HOME";

    /// <summary>Legacy pre-rebranding override variable honored when <see cref="AdbHomeOverrideVariable"/> is not set.</summary>
    public const string LegacyAdbHomeOverrideVariable = "DROIDLAB_ADB_HOME";

    public static IReadOnlyDictionary<string, string>? BuildOptionalEnvironment()
    {
        var customHome = Environment.GetEnvironmentVariable(AdbHomeOverrideVariable);
        if (string.IsNullOrWhiteSpace(customHome))
        {
            customHome = Environment.GetEnvironmentVariable(LegacyAdbHomeOverrideVariable);
        }

        if (string.IsNullOrWhiteSpace(customHome) || !Path.IsPathFullyQualified(customHome))
        {
            return null;
        }

        Directory.CreateDirectory(customHome);
        var androidDir = Path.Combine(customHome, ".android");
        Directory.CreateDirectory(androidDir);

        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ANDROID_USER_HOME"] = androidDir,
            ["ANDROID_SDK_HOME"] = customHome,
            ["HOME"] = customHome,
            ["USERPROFILE"] = customHome,
        };
    }
}
