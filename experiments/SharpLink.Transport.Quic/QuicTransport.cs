global using System.Net;
global using System.Net.Quic;
global using System.Net.Security;
global using System.Security.Authentication;
global using System.Security.Cryptography.X509Certificates;
global using SharpLink.Abstractions;
using System.Runtime.Versioning;

[assembly: SupportedOSPlatform("linux")]
[assembly: SupportedOSPlatform("windows")]
[assembly: SupportedOSPlatform("macos")]

namespace SharpLink.Transport.Quic;

internal static class QuicTransport
{
    internal static readonly SslApplicationProtocol Protocol = new("sharplink-v2-exp1");
    internal static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(2);
    internal const long StreamError = 1;

    internal static void Verify(QuicConnection connection)
    {
        if (connection.SslProtocol != SslProtocols.Tls13 ||
            connection.NegotiatedApplicationProtocol != Protocol)
            throw new AuthenticationException("Unexpected TLS version or SharpLink ALPN.");
    }
}

// The factory or accept loop holds one reference. Every stream handed to SharpLink
// acquires its own. Stopping admission must not preempt sessions already draining.
internal sealed class SharedConnection(QuicConnection connection) : IAsyncDisposable
{
    private int _owners = 1;
    internal QuicConnection Connection { get; } = connection;
    internal Guid Id { get; } = Guid.NewGuid();

    // Only called by the owning loop or under the dial gate, before it releases its reference.
    internal async ValueTask<QuicSessionConnection> AttachAsync(QuicStream stream)
    {
        try
        {
            var session = new QuicSessionConnection(this, stream);
            Interlocked.Increment(ref _owners);
            return session;
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Decrement(ref _owners) != 0)
            return;
        try
        {
            await Connection.CloseAsync(0).ConfigureAwait(false);
        }
        catch (QuicException)
        {
            // Peer disconnect can win the close race.
        }
        finally
        {
            await Connection.DisposeAsync().ConfigureAwait(false);
        }
    }
}
