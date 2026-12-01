using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace DroidForge.Infrastructure.Adb.Sync;

/// <summary>An isolated, disposable bidirectional stream connected to the local ADB daemon.</summary>
public interface IAdbStreamConnection : IDisposable, IAsyncDisposable
{
    Stream Stream { get; }
}

/// <summary>
/// Creates isolated loopback connections to the local ADB daemon. Abstracted for deterministic
/// protocol and fragmentation testing without requiring a live socket.
/// </summary>
public interface IAdbSocketFactory
{
    Task<IAdbStreamConnection> ConnectAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Production <see cref="IAdbSocketFactory"/> connecting strictly to <see cref="IPAddress.Loopback"/> (<c>127.0.0.1</c>)
/// on <c>ANDROID_ADB_SERVER_PORT</c> (default <c>5037</c>). Never opens outbound non-loopback sockets.
/// </summary>
public sealed class LoopbackAdbSocketFactory(int? portOverride = null) : IAdbSocketFactory
{
    public const int DefaultAdbServerPort = 5037;

    public int Port => portOverride ?? ResolveConfiguredPort();

    public async Task<IAdbStreamConnection> ConnectAsync(CancellationToken cancellationToken = default)
    {
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            await tcp.ConnectAsync(IPAddress.Loopback, Port, cancellationToken).ConfigureAwait(false);
            return new TcpAdbStreamConnection(tcp);
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    public static int ResolveConfiguredPort()
    {
        var raw = Environment.GetEnvironmentVariable("ANDROID_ADB_SERVER_PORT");
        if (!string.IsNullOrWhiteSpace(raw)
            && int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            && parsed is >= 1 and <= 65535)
        {
            return parsed;
        }

        return DefaultAdbServerPort;
    }

    private sealed class TcpAdbStreamConnection(TcpClient client) : IAdbStreamConnection
    {
        private readonly NetworkStream _stream = client.GetStream();

        public Stream Stream => _stream;

        public void Dispose()
        {
            try
            {
                _stream.Dispose();
            }
            finally
            {
                client.Dispose();
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
