namespace DroidForge.Infrastructure.Security;

/// <summary>Sanitizes host paths and potential control characters before strings are written to logs or technical details.</summary>
public static class LogSanitizer
{
    private static readonly string UserHome = Environment.GetFolderPath(
        Environment.SpecialFolder.UserProfile,
        Environment.SpecialFolderOption.DoNotVerify);

    public static string Sanitize(string? input, int maxLength = 2048)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        var cleaned = input;
        if (!string.IsNullOrWhiteSpace(UserHome) && UserHome.Length > 3)
        {
            cleaned = cleaned.Replace(UserHome, "~", StringComparison.OrdinalIgnoreCase);
        }

        if (cleaned.Length > maxLength)
        {
            cleaned = string.Concat(cleaned.AsSpan(0, maxLength), "… [truncated]");
        }

        return cleaned;
    }
}
