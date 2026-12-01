using System.Diagnostics.CodeAnalysis;

namespace DroidForge.Core.ValueObjects;

/// <summary>
/// Ephemeral Wireless Debugging pairing code. <see cref="ToString"/> intentionally returns a redacted mask so
/// accidental string formatting in logs can never leak the pairing code.
/// </summary>
public readonly record struct PairingCode
{
    public const int MinLength = 4;
    public const int MaxLength = 32;

    private readonly string _secret;

    private PairingCode(string secret) => _secret = secret;

    public static bool TryCreate(string? raw, [NotNullWhen(true)] out PairingCode? code)
    {
        code = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        if (trimmed.Length is < MinLength or > MaxLength || trimmed[0] == '-')
        {
            return false;
        }

        foreach (var ch in trimmed)
        {
            if (ch <= 0x20 || ch >= 0x7F)
            {
                return false;
            }
        }

        code = new PairingCode(trimmed);
        return true;
    }

    public static PairingCode Create(string raw) =>
        TryCreate(raw, out var code)
            ? code.Value
            : throw new ArgumentException("Pairing code must be 4–32 printable ASCII characters without spaces.", nameof(raw));

    /// <summary>Exposes the secret exclusively for passing to <c>ProcessStartInfo.ArgumentList</c>.</summary>
    public string ExposeSecret() => _secret ?? string.Empty;

    public override string ToString() => "••••••";
}
