using System.Threading.Channels;

namespace SharpLink.Transport.Quic;

/// <summary>Accepts independent SharpLink sessions over bounded, multiplexed QUIC connections.</summary>
public sealed class QuicServerTransportListener : IServerTransportListener
{
    private const int SessionLimitPerConnection = 64;
    private readonly Channel<ITransportConnection> _ready =
        Channel.CreateBounded<ITransportConnection>(SessionLimitPerConnection);
    private readonly QuicListener _listener;
    private readonly bool _lanes;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _disposeGate = new();
    private readonly Task _acceptLoop;
    private Task? _shutdown;
    private int _accepted;
    private int _rejected;

    private QuicServerTransportListener(QuicListener listener, int maxPhysicalConnections, bool lanes)
    {
        _listener = listener;
        _lanes = lanes;
        LocalEndPoint = listener.LocalEndPoint;
        _acceptLoop = AcceptConnectionsAsync(maxPhysicalConnections, _stop.Token);
    }

    public EndPoint LocalEndPoint { get; }
    public int ConnectionsAccepted => Volatile.Read(ref _accepted);
    public int ConnectionsRejected => Volatile.Read(ref _rejected);

    internal int ReadyCount => _ready.Reader.Count;
    internal TaskCompletionSource? ReadyWriterBlocked { private get; set; }

    /// <summary>Binds a UDP endpoint. The caller retains the certificate for the listener lifetime.</summary>
    /// <remarks>
    /// <paramref name="maxPhysicalConnections"/> (1–256) bounds active connections and sets the separate
    /// listen backlog. When full, new peers wait for a slot even if TLS has completed.
    /// </remarks>
    public static ValueTask<QuicServerTransportListener> ListenAsync(
        IPEndPoint endpoint, X509Certificate2 certificate, CancellationToken cancellationToken = default,
        QuicReceiveWindowSizes? initialWindows = null, int maxPhysicalConnections = 16)
        => ListenCoreAsync(endpoint, certificate, cancellationToken, initialWindows, maxPhysicalConnections, lanes: false);

    /// <summary>Accept only the experimental four-stream ALPN, with one session per physical connection.</summary>
    public static ValueTask<QuicServerTransportListener> ListenLanesAsync(
        IPEndPoint endpoint, X509Certificate2 certificate, CancellationToken cancellationToken = default,
        QuicReceiveWindowSizes? initialWindows = null, int maxPhysicalConnections = 16)
        => ListenCoreAsync(endpoint, certificate, cancellationToken, initialWindows, maxPhysicalConnections, lanes: true);

    private static async ValueTask<QuicServerTransportListener> ListenCoreAsync(
        IPEndPoint endpoint, X509Certificate2 certificate, CancellationToken cancellationToken,
        QuicReceiveWindowSizes? initialWindows, int maxPhysicalConnections, bool lanes)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(certificate);
        if (maxPhysicalConnections is < 1 or > 256)
            throw new ArgumentOutOfRangeException(nameof(maxPhysicalConnections));
        if (!certificate.HasPrivateKey)
            throw new ArgumentException("A TLS server certificate with a private key is required.", nameof(certificate));
        if (!QuicListener.IsSupported)
            throw new PlatformNotSupportedException("QUIC requires MsQuic and TLS 1.3.");

        var protocol = lanes ? QuicLaneConnection.Protocol : QuicTransport.Protocol;
        var listener = await QuicListener.ListenAsync(new QuicListenerOptions
        {
            ListenEndPoint = endpoint,
            ListenBacklog = maxPhysicalConnections,
            ApplicationProtocols = [protocol],
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new QuicServerConnectionOptions
            {
                DefaultCloseErrorCode = 0,
                DefaultStreamErrorCode = QuicTransport.StreamError,
                InitialReceiveWindowSizes = initialWindows ?? new(),
                MaxInboundBidirectionalStreams = lanes ? QuicLaneStream.LaneCount : SessionLimitPerConnection,
                MaxInboundUnidirectionalStreams = 0,
                HandshakeTimeout = QuicTransport.HandshakeTimeout,
                IdleTimeout = QuicTransport.IdleTimeout,
                ServerAuthenticationOptions = new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    ApplicationProtocols = [protocol]
                }
            })
        }, cancellationToken).ConfigureAwait(false);
        return new QuicServerTransportListener(listener, maxPhysicalConnections, lanes);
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

    // Only this loop owns the task list. Leave excess peers in the bounded listener
    // backlog until a worker has released its connection, including during shutdown.
    private async Task AcceptConnectionsAsync(int limit, CancellationToken token)
    {
        var workers = new List<Task>();
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (workers.Count == limit)
                    await Task.WhenAny(workers).ConfigureAwait(false);
                // A fault while stopping the listener must be observed at join.
                workers.RemoveAll(static worker => worker.IsCompletedSuccessfully);
                if (token.IsCancellationRequested)
                    break;
                try
                {
                    var connection = await _listener.AcceptConnectionAsync(token).ConfigureAwait(false);
                    workers.Add(ReceiveStreamsAsync(connection, token));
                }
                catch (Exception ex)
                {
                    await HandleFailureAsync(ex, token).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
    }

    private async Task ReceiveStreamsAsync(QuicConnection connection, CancellationToken token)
    {
        try
        {
            if (_lanes)
            {
                await ReceiveLanesAsync(connection, token).ConfigureAwait(false);
                return;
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
                    token.ThrowIfCancellationRequested();
                    if (!_ready.Writer.TryWrite(session))
                    {
                        var write = _ready.Writer.WriteAsync(session, token);
                        if (!write.IsCompleted)
                            ReadyWriterBlocked?.TrySetResult();
                        await write.ConfigureAwait(false);
                    }
                }
                catch
                {
                    await session.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
            }
        }
        catch (Exception ex)
        {
            await HandleFailureAsync(ex, token).ConfigureAwait(false);
        }
    }

    private async Task ReceiveLanesAsync(QuicConnection connection, CancellationToken token)
    {
        QuicLaneConnection session;
        try
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            attempt.CancelAfter(QuicTransport.HandshakeTimeout);
            session = await QuicLaneConnection.BindAsync(connection, client: false, attempt.Token)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException ||
            ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            // Invalid or incomplete prefaces consume only this peer's admission slot.
            Interlocked.Increment(ref _rejected);
            return;
        }
        Interlocked.Increment(ref _accepted);
        try
        {
            await _ready.Writer.WriteAsync(session, token).ConfigureAwait(false);
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        // Bound the number of live physical connections without taking ownership
        // back from the channel or preempting a handed-off session during shutdown.
        await session.Closed.WaitAsync(token).ConfigureAwait(false);
    }

    private Task HandleFailureAsync(Exception error, CancellationToken token)
    {
        switch (error)
        {
            case OperationCanceledException or ObjectDisposedException or ChannelClosedException
                when token.IsCancellationRequested:
            case QuicException { QuicError: QuicError.ConnectionAborted or QuicError.ConnectionIdle }:
                return Task.CompletedTask;
            case AuthenticationException:
            case QuicException { QuicError: not (QuicError.InternalError or QuicError.CallbackError or QuicError.AlpnInUse) }:
                Interlocked.Increment(ref _rejected);
                return Task.CompletedTask;
            default:
                _ready.Writer.TryComplete(error);
                return _stop.CancelAsync();
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeGate)
            return new ValueTask(_shutdown ??= StopAsync());
    }

    private async Task StopAsync()
    {
        try
        {
            try
            {
                await _stop.CancelAsync().ConfigureAwait(false);
            }
            finally
            {
                _ready.Writer.TryComplete();
                await _listener.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            try
            {
                await _acceptLoop.ConfigureAwait(false);
            }
            finally
            {
                // No worker can publish a session after the join, even when it faulted.
                _stop.Dispose();
                var unclaimed = new List<Task>();
                while (_ready.Reader.TryRead(out var session))
                    unclaimed.Add(session.DisposeAsync().AsTask());
                await Task.WhenAll(unclaimed).ConfigureAwait(false);
            }
        }
    }
}
