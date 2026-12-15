using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;

namespace DroidForge.Core.ValueObjects;

/// <summary>
/// Ephemeral 256-bit session authentication token shared between the DroidForge desktop host and
/// the first-party Android Companion / Mirroring server. <see cref="ToString"/> always returns a mask
/// so accidental logging can never expose the token.
/// </summary>
public readonly record struct CompanionToken
{
    public const int ByteLength = 32;
    public const int HexLength = ByteLength * 2;

    private readonly string _hexSecret;

    private CompanionToken(string hexSecret) => _hexSecret = hexSecret;

    /// <summary>Generates a fresh CSPRNG 256-bit ephemeral session token.</summary>
    public static CompanionToken Generate()
    {
        Span<byte> bytes = stackalloc byte[ByteLength];
        RandomNumberGenerator.Fill(bytes);
        return new CompanionToken(Convert.ToHexString(bytes));
    }

    public static bool TryCreate(string? raw, [NotNullWhen(true)] out CompanionToken? token)
    {
        token = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        if (trimmed.Length != HexLength)
        {
            return false;
        }

        foreach (var ch in trimmed)
        {
            if (!Uri.IsHexDigit(ch))
            {
                return false;
            }
        }

        token = new CompanionToken(trimmed.ToUpperInvariant());
        return true;
    }

    public static CompanionToken Create(string raw) =>
        TryCreate(raw, out var token)
            ? token.Value
            : throw new ArgumentException("Companion token must be a 64-character hexadecimal 256-bit value.", nameof(raw));

    /// <summary>Computes the HMAC-SHA256 challenge proof for <c>DFCP/1</c> handshake authentication.</summary>
    public byte[] ComputeAuthProof(ReadOnlySpan<byte> serverNonce, ReadOnlySpan<byte> clientNonce, string purpose)
    {
        if (serverNonce.Length == 0)
        {
            throw new ArgumentException("Server nonce cannot be empty.", nameof(serverNonce));
        }

        if (clientNonce.Length == 0)
        {
            throw new ArgumentException("Client nonce cannot be empty.", nameof(clientNonce));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);

        var keyBytes = Convert.FromHexString(ExposeSecret());
        try
        {
            var purposeBytes = Encoding.UTF8.GetBytes(purpose);
            var transcript = new byte[serverNonce.Length + clientNonce.Length + purposeBytes.Length];
            serverNonce.CopyTo(transcript);
            clientNonce.CopyTo(transcript.AsSpan(serverNonce.Length));
            purposeBytes.CopyTo(transcript.AsSpan(serverNonce.Length + clientNonce.Length));
            return HMACSHA256.HashData(keyBytes, transcript);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyBytes);
        }
    }

    /// <summary>Verifies a received HMAC-SHA256 challenge proof using constant-time comparison.</summary>
    public bool VerifyAuthProof(
        ReadOnlySpan<byte> serverNonce,
        ReadOnlySpan<byte> clientNonce,
        string purpose,
        ReadOnlySpan<byte> candidateProof)
    {
        if (candidateProof.Length != SHA256.HashSizeInBytes)
        {
            return false;
        }

        var expected = ComputeAuthProof(serverNonce, clientNonce, purpose);
        return CryptographicOperations.FixedTimeEquals(expected, candidateProof);
    }

    /// <summary>Exposes the raw hex token exclusively for ADB-restricted session launch or HMAC computation.</summary>
    public string ExposeSecret() => _hexSecret ?? string.Empty;

    public override string ToString() => "••••••";
}
