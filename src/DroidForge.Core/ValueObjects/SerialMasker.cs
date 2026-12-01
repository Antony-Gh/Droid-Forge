namespace DroidForge.Core.ValueObjects;

/// <summary>Privacy helper that masks device serial numbers for display.</summary>
public static class SerialMasker
{
    private const char MaskChar = '•';

    /// <summary>
    /// Masks the middle of a serial, keeping a short prefix and suffix so devices remain distinguishable.
    /// At most eight mask characters are emitted so long identifiers stay compact.
    /// </summary>
    public static string Mask(string? serial)
    {
        if (string.IsNullOrEmpty(serial))
        {
            return string.Empty;
        }

        if (serial.Length <= 4)
        {
            return new string(MaskChar, serial.Length);
        }

        var keepStart = serial.Length >= 10 ? 3 : 1;
        var keepEnd = serial.Length >= 10 ? 2 : 1;
        var hidden = serial.Length - keepStart - keepEnd;
        return string.Concat(serial.AsSpan(0, keepStart), new string(MaskChar, Math.Min(hidden, 8)), serial.AsSpan(serial.Length - keepEnd));
    }
}
