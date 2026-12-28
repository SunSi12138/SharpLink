using System.Threading.Channels;

namespace SharpLink.Transport.Quic;

/// <summary>Accepts independent SharpLink sessions over bounded, multiplexed QUIC connections.</summary>
public sealed class QuicServerTransportListener : IServerTransportListener
{
    private const int ConnectionLimit = 16;
    private const int SessionLimitPerConnection = 64;
    private readonly Channel<QuicSessionConnection> _ready =
        Channel.CreateBounded<QuicSessionConnection>(SessionLimitPerConnection);
    private readonly QuicListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _accept = new(1, 1);
    private readonly Lock _disposeGate = new();
    private readonly Task[] _workers;
    private Task? _shutdown;
    private int _accepted;
    private int _rejected;

    private QuicServerTransportListener(QuicListener listener)
    {
        _listener = listener;
        LocalEndPoint = listener.LocalEndPoint;
        _workers = Enumerable.Range(0, ConnectionLimit).Select(_ => RunWorkerAsync(_stop.Token)).ToArray();
    }

    public EndPoint LocalEndPoint { get; }
    public int ConnectionsAccepted => Volatile.Read(ref _accepted);
    public int ConnectionsRejected => Volatile.Read(ref _rejected);

    /// <summary>Binds a UDP endpoint. The caller retains the certificate for the listener lifetime.</summary>
    public static async ValueTask<QuicServerTransportListener> ListenAsync(
        IPEndPoint endpoint, X509Certificate2 certificate, CancellationToken cancellationToken = default,
        QuicReceiveWindowSizes? initialWindows = null)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(certificate);
        if (!certificate.HasPrivateKey)
            throw new ArgumentException("A TLS server certificate with a private key is required.", nameof(certificate));
        if (!QuicListener.IsSupported)
            throw new PlatformNotSupportedException("QUIC requires MsQuic and TLS 1.3.");

        var listener = await QuicListener.ListenAsync(new QuicListenerOptions
        {
            ListenEndPoint = endpoint,
            ListenBacklog = ConnectionLimit,
            ApplicationProtocols = [QuicTransport.Protocol],
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new QuicServerConnectionOptions
            {
                DefaultCloseErrorCode = 0,
                DefaultStreamErrorCode = QuicTransport.StreamError,
                InitialReceiveWindowSizes = initialWindows ?? new(),
                MaxInboundBidirectionalStreams = SessionLimitPerConnection,
                MaxInboundUnidirectionalStreams = 0,
                HandshakeTimeout = QuicTransport.HandshakeTimeout,
                IdleTimeout = QuicTransport.IdleTimeout,
                ServerAuthenticationOptions = new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    ApplicationProtocols = [QuicTransport.Protocol]
                }
            })
        }, cancellationToken).ConfigureAwait(false);
        return new QuicServerTransportListener(listener);
    }

    public async ValueTask<ITransportConnection> AcceptAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _shutdown) is not null, this);
        try
        {
            return await _ready.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ChannelClosedException ex) when (ex.InnerException is null)
        {
            throw new ObjectDisposedException(nameof(QuicServerTransportListener));
        }
    }

    // One physical accept at a time. Each worker independently waits for as many client
    // streams as its connection opens; a peer that sends no bytes cannot stall the listener.
    private async Task RunWorkerAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await _accept.WaitAsync(token).ConfigureAwait(false);
                    QuicConnection connection;
                    try
                    {
                        connection = await _listener.AcceptConnectionAsync(token).ConfigureAwait(false);
                    }
                    finally
                    {
                        _accept.Release();
                    }
                    await using var shared = new SharedConnection(connection);
                    QuicTransport.Verify(connection);
                    Interlocked.Increment(ref _accepted);
                    while (!token.IsCancellationRequested)
                    {
                        var stream = await connection.AcceptInboundStreamAsync(token).ConfigureAwait(false);
                        var session = await shared.AttachAsync(stream).ConfigureAwait(false);
                        try
                        {
                            await _ready.Writer.WriteAsync(session, token).ConfigureAwait(false);
                        }
                        catch
                        {
                            await session.DisposeAsync().ConfigureAwait(false);
                            throw;
                        }
                    }
                }
                catch (AuthenticationException)
                {
                    Interlocked.Increment(ref _rejected);
                }
                catch (QuicException ex) when (ex.QuicError is not
                    (QuicError.InternalError or QuicError.CallbackError or QuicError.AlpnInUse))
                {
                    // Per-peer handshake failure, timeout or normal disconnect.
                    if (ex.QuicError is not (QuicError.ConnectionAborted or QuicError.ConnectionIdle))
                        Interlocked.Increment(ref _rejected);
                }
            }
        }
        catch (Exception ex) when (token.IsCancellationRequested &&
            ex is OperationCanceledException or ObjectDisposedException or ChannelClosedException)
        {
        }
        catch (Exception ex)
        {
            _ready.Writer.TryComplete(ex);
            await _stop.CancelAsync().ConfigureAwait(false);
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeGate)
            return new ValueTask(_shutdown ??= StopAsync());
    }

    private async Task StopAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        _ready.Writer.TryComplete();
        try
        {
            await _listener.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            await Task.WhenAll(_workers).ConfigureAwait(false);
            var unclaimed = new List<Task>();
            while (_ready.Reader.TryRead(out var session))
                unclaimed.Add(session.DisposeAsync().AsTask());
            await Task.WhenAll(unclaimed).ConfigureAwait(false);
        }
    }
}
