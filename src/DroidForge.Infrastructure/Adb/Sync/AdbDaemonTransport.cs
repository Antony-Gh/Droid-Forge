using System.Globalization;
using System.Text;
using DroidForge.Core.Models;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Infrastructure.Adb.Sync;

/// <summary>Thrown when the ADB daemon or device returns a malformed, truncated, or out-of-bounds wire packet.</summary>
public sealed class AdbSyncProtocolException(string message, Exception? innerException = null)
    : Exception(message, innerException);

/// <summary>Thrown when the ADB daemon or device explicitly rejects a command via a <c>FAIL</c> response.</summary>
public sealed class AdbDaemonFailureException(string remoteMessage)
    : Exception(remoteMessage)
{
    public string RemoteMessage { get; } = remoteMessage;
}

/// <summary>
/// Handles the ASCII length-prefixed ADB host daemon framing (<c>{len:X4}{payload}</c>, <c>OKAY</c>/<c>FAIL</c>),
/// server/device feature negotiation, transport selection (<c>host:transport:&lt;serial&gt;</c>), and <c>sync:</c> switching.
/// Kept strictly separate from binary sync packet encoding/decoding (<see cref="AdbSyncProtocol"/>).
/// </summary>
public sealed class AdbDaemonTransport(IAdbSocketFactory socketFactory)
{
    public const int MaxHostPayloadBytes = 64 * 1024;
    public const int MaxFailMessageBytes = 4096;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>Queries the host ADB server protocol version via <c>host:version</c>.</summary>
    public async Task<string> QueryServerVersionAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await socketFactory.ConnectAsync(cancellationToken).ConfigureAwait(false);
        await SendCommandAndExpectOkayAsync(conn.Stream, "host:version", cancellationToken).ConfigureAwait(false);
        return await ReadLengthPrefixedStringAsync(conn.Stream, MaxHostPayloadBytes, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Opens a long-lived <c>host:track-devices-l</c> stream to the local ADB daemon and invokes
    /// <paramref name="onPayloadAsync"/> whenever the daemon pushes a device state update.
    /// </summary>
    public async Task TrackDevicesAsync(
        Func<string, Task> onPayloadAsync,
        Func<Task>? onStreamReadyAsync = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onPayloadAsync);

        await using var conn = await socketFactory.ConnectAsync(cancellationToken).ConfigureAwait(false);
        await SendCommandAndExpectOkayAsync(conn.Stream, "host:track-devices-l", cancellationToken).ConfigureAwait(false);

        if (onStreamReadyAsync is not null)
        {
            await onStreamReadyAsync().ConfigureAwait(false);
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            var payload = await ReadLengthPrefixedStringAsync(conn.Stream, MaxHostPayloadBytes, cancellationToken).ConfigureAwait(false);
            await onPayloadAsync(payload).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Negotiates ADB Sync capabilities dynamically by querying BOTH the host ADB server (<c>host:host-features</c>)
    /// and the target device (<c>host-serial:&lt;serial&gt;:features</c>), returning their intersection.
    /// Using <c>host:host-features</c> (rather than device-ambiguous <c>host:features</c>) works reliably even
    /// when multiple devices are attached simultaneously.
    /// Never assumes protocol extensions without server and device advertisement.
    /// </summary>
    public async Task<AdbSyncCapabilities> NegotiateCapabilitiesAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default)
    {
        HashSet<string> serverFeatures;
        try
        {
            serverFeatures = await QueryFeatureSetAsync("host:host-features", cancellationToken).ConfigureAwait(false);
        }
        catch (AdbDaemonFailureException)
        {
            // Legacy ADB server without host:host-features -> fall back strictly to v1.
            return AdbSyncCapabilities.V1Only;
        }

        var deviceFeatures = await QueryFeatureSetAsync($"host-serial:{serial.Value}:features", cancellationToken)
            .ConfigureAwait(false);

        var negotiated = new HashSet<string>(serverFeatures, StringComparer.Ordinal);
        negotiated.IntersectWith(deviceFeatures);

        return new AdbSyncCapabilities(
            SupportsStatV2: negotiated.Contains("stat_v2"),
            SupportsListV2: negotiated.Contains("ls_v2"),
            SupportsSendRecvV2: negotiated.Contains("sendrecv_v2"),
            RawFeatures: negotiated);
    }

    /// <summary>
    /// Opens a fresh, isolated loopback connection switched to <c>host:transport:&lt;serial&gt;</c>
    /// and then into the binary <c>sync:</c> service. Caller owns disposal.
    /// </summary>
    public async Task<IAdbStreamConnection> OpenSyncSessionAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default)
    {
        var conn = await socketFactory.ConnectAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await SendCommandAndExpectOkayAsync(conn.Stream, $"host:transport:{serial.Value}", cancellationToken)
                .ConfigureAwait(false);
            await SendCommandAndExpectOkayAsync(conn.Stream, "sync:", cancellationToken)
                .ConfigureAwait(false);
            return conn;
        }
        catch
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<HashSet<string>> QueryFeatureSetAsync(string command, CancellationToken cancellationToken)
    {
        await using var conn = await socketFactory.ConnectAsync(cancellationToken).ConfigureAwait(false);
        await SendCommandAndExpectOkayAsync(conn.Stream, command, cancellationToken).ConfigureAwait(false);
        var raw = await ReadLengthPrefixedStringAsync(conn.Stream, MaxHostPayloadBytes, cancellationToken).ConfigureAwait(false);

        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var token in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (token.Length > 0)
            {
                set.Add(token);
            }
        }

        return set;
    }

    internal static async Task SendCommandAndExpectOkayAsync(
        Stream stream,
        string command,
        CancellationToken cancellationToken)
    {
        var payload = Utf8NoBom.GetBytes(command);
        if (payload.Length == 0 || payload.Length > 0xFFFF)
        {
            throw new AdbSyncProtocolException($"ADB host command length {payload.Length} is out of valid 16-bit hex range.");
        }

        var frame = new byte[4 + payload.Length];
        var headerAscii = payload.Length.ToString("X4", CultureInfo.InvariantCulture);
        Encoding.ASCII.GetBytes(headerAscii, frame.AsSpan(0, 4));
        payload.CopyTo(frame, 4);

        await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);

        var statusBuf = new byte[4];
        await AdbSyncProtocol.ReadExactlyAsync(stream, statusBuf, cancellationToken).ConfigureAwait(false);
        var status = Encoding.ASCII.GetString(statusBuf);

        if (string.Equals(status, "OKAY", StringComparison.Ordinal))
        {
            return;
        }

        if (string.Equals(status, "FAIL", StringComparison.Ordinal))
        {
            var reason = await ReadLengthPrefixedStringAsync(stream, MaxFailMessageBytes, cancellationToken)
                .ConfigureAwait(false);
            throw new AdbDaemonFailureException(string.IsNullOrWhiteSpace(reason) ? "ADB daemon returned FAIL." : reason);
        }

        throw new AdbSyncProtocolException($"Unexpected ADB daemon status token '{SanitizeToken(status)}'; expected OKAY or FAIL.");
    }

    internal static async Task<string> ReadLengthPrefixedStringAsync(
        Stream stream,
        int maxLengthBytes,
        CancellationToken cancellationToken)
    {
        var lenHexBuf = new byte[4];
        await AdbSyncProtocol.ReadExactlyAsync(stream, lenHexBuf, cancellationToken).ConfigureAwait(false);
        var lenHex = Encoding.ASCII.GetString(lenHexBuf);

        if (!int.TryParse(lenHex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var length)
            || length < 0
            || length > maxLengthBytes)
        {
            throw new AdbSyncProtocolException(
                $"Invalid ADB length prefix '{SanitizeToken(lenHex)}' (max allowed: {maxLengthBytes} bytes).");
        }

        if (length == 0)
        {
            return string.Empty;
        }

        var data = new byte[length];
        await AdbSyncProtocol.ReadExactlyAsync(stream, data, cancellationToken).ConfigureAwait(false);
        return Utf8NoBom.GetString(data);
    }

    private static string SanitizeToken(string token) =>
        new([.. token.Select(c => c is >= ' ' and <= '~' ? c : '?')]);
}
