using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;

namespace DroidForge.Core.ValueObjects;

/// <summary>
/// Validated <c>host:port</c> network endpoint passed safely to <c>adb pair</c>, <c>adb connect</c>, or <c>adb disconnect</c>.
/// Rejects option-injection strings, whitespace, and out-of-range ports.
/// </summary>
public readonly partial record struct NetworkEndpoint
{
    public const int DefaultAdbTcpPort = 5555;
    public const int MaxHostLength = 253;

    private NetworkEndpoint(string host, int port)
    {
        Host = host;
        Port = port;
        Value = host.Contains(':', StringComparison.Ordinal) && !host.StartsWith('[')
            ? $"[{host}]:{port.ToString(CultureInfo.InvariantCulture)}"
            : $"{host}:{port.ToString(CultureInfo.InvariantCulture)}";
    }

    public string Host { get; }

    public int Port { get; }

    public string Value { get; }

    public static bool TryCreate(
        string? raw,
        bool allowDefaultPort,
        [NotNullWhen(true)] out NetworkEndpoint? endpoint)
    {
        endpoint = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        if (trimmed[0] == '-' || trimmed.Any(char.IsWhiteSpace) || trimmed.Contains('\0', StringComparison.Ordinal))
        {
            return false;
        }

        string hostPart;
        string? portPart = null;

        if (trimmed.StartsWith('['))
        {
            var closeBracket = trimmed.IndexOf(']');
            if (closeBracket <= 1)
            {
                return false;
            }

            hostPart = trimmed[..(closeBracket + 1)];
            var rest = trimmed[(closeBracket + 1)..];
            if (rest.Length > 0)
            {
                if (rest[0] != ':' || rest.Length == 1)
                {
                    return false;
                }

                portPart = rest[1..];
            }
        }
        else
        {
            var lastColon = trimmed.LastIndexOf(':');
            var firstColon = trimmed.IndexOf(':');
            if (lastColon > 0 && firstColon == lastColon)
            {
                hostPart = trimmed[..lastColon];
                portPart = trimmed[(lastColon + 1)..];
            }
            else if (firstColon < 0)
            {
                hostPart = trimmed;
            }
            else
            {
                // Unbracketed IPv6 without port or malformed colons
                return false;
            }
        }

        if (hostPart.Length == 0 || hostPart.Length > MaxHostLength || hostPart[0] == '-')
        {
            return false;
        }

        if (hostPart.StartsWith('['))
        {
            var inner = hostPart[1..^1];
            if (!Ipv6InnerPattern().IsMatch(inner))
            {
                return false;
            }
        }
        else if (!HostnameOrIpv4Pattern().IsMatch(hostPart))
        {
            return false;
        }

        int port;
        if (portPart is null)
        {
            if (!allowDefaultPort)
            {
                return false;
            }

            port = DefaultAdbTcpPort;
        }
        else if (!int.TryParse(portPart, NumberStyles.None, CultureInfo.InvariantCulture, out port)
                 || port is < 1 or > 65535)
        {
            return false;
        }

        endpoint = new NetworkEndpoint(hostPart, port);
        return true;
    }

    public static NetworkEndpoint Create(string raw, bool allowDefaultPort = false) =>
        TryCreate(raw, allowDefaultPort, out var ep)
            ? ep.Value
            : throw new ArgumentException($"'{raw}' is not a valid host:port network endpoint.", nameof(raw));

    public override string ToString() => Value;

    [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9.\-]*[A-Za-z0-9])?$", RegexOptions.CultureInvariant)]
    private static partial Regex HostnameOrIpv4Pattern();

    [GeneratedRegex(@"^[0-9A-Fa-f:.]+(?:%[A-Za-z0-9_.\-]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex Ipv6InnerPattern();
}
