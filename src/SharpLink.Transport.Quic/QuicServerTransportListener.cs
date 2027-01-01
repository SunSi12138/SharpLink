using System.Threading.Channels;

namespace SharpLink.Transport.Quic;

/// <summary>Accepts independent SharpLink sessions over bounded, multiplexed QUIC connections.</summary>
public sealed class QuicServerTransportListener : IServerTransportListener
{
    private readonly Channel<ITransportConnection> _ready;
    private readonly SemaphoreSlim _pending;
    private readonly QuicListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _disposeGate = new();
    private readonly Task _acceptLoop;
    private Task? _shutdown;
    private int _accepted;
    private int _rejected;

    // A full handoff queue must be observable without guessing when UDP packets arrive.
    internal ChannelWriter<SharedConnection>? ReadyWriterBlocked { private get; set; }
    internal int AvailablePendingSessions => _pending.CurrentCount;
    internal ValueTask<bool> WaitForReadyAsync(CancellationToken token) => _ready.Reader.WaitToReadAsync(token);

    private QuicServerTransportListener(QuicListener listener, QuicTransportOptions options)
    {
        _listener = listener;
        _ready = Channel.CreateBounded<ITransportConnection>(options.PendingSessions);
        _pending = new SemaphoreSlim(options.PendingSessions, options.PendingSessions);
        LocalEndPoint = listener.LocalEndPoint;
        _acceptLoop = AcceptConnectionsAsync(options.ListenConnections, _stop.Token);
    }

    /// <inheritdoc />
    public EndPoint LocalEndPoint { get; }
    /// <summary>Total physical connections admitted to the stream accept loop.</summary>
    public int ConnectionsAccepted => Volatile.Read(ref _accepted);
    /// <summary>Total rejected physical connections, including TLS negotiation failures.</summary>
    public int ConnectionsRejected => Volatile.Read(ref _rejected);

    /// <summary>Binds a UDP endpoint. The caller retains the certificate for the listener lifetime.</summary>
    public static async ValueTask<QuicServerTransportListener> ListenAsync(
        IPEndPoint endpoint, X509Certificate2 certificate, CancellationToken cancellationToken = default,
        QuicTransportOptions? options = null)
    {
        options ??= new();
        options.Validate();
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(certificate);
        if (!certificate.HasPrivateKey)
            throw new ArgumentException("A TLS server certificate with a private key is required.", nameof(certificate));
        if (!QuicListener.IsSupported)
            throw new PlatformNotSupportedException("QUIC requires MsQuic and TLS 1.3.");

        var protocol = QuicTransport.Protocol;
        var listener = await QuicListener.ListenAsync(new QuicListenerOptions
        {
            ListenEndPoint = endpoint,
            ListenBacklog = options.ListenConnections,
            ApplicationProtocols = [protocol],
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new QuicServerConnectionOptions
            {
                DefaultCloseErrorCode = 0,
                DefaultStreamErrorCode = QuicTransport.StreamError,
                MaxInboundBidirectionalStreams = options.SessionsPerConnection,
                MaxInboundUnidirectionalStreams = 0,
                HandshakeTimeout = options.OpenTimeout,
                IdleTimeout = options.IdleTimeout,
                ServerAuthenticationOptions = new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    ApplicationProtocols = [protocol]
                }
            })
        }, cancellationToken).ConfigureAwait(false);
        return new QuicServerTransportListener(listener, options);
    }

    /// <inheritdoc />
    public async ValueTask<ITransportConnection> AcceptAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _shutdown) is not null, this);
        try
        {
            var session = await _ready.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            _pending.Release();
            return session;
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
            await using var shared = new SharedConnection(connection);
            QuicTransport.Verify(connection);
            Interlocked.Increment(ref _accepted);
            while (!token.IsCancellationRequested)
            {
                var stream = await connection.AcceptInboundStreamAsync(token).ConfigureAwait(false);
                await QueueAsync(shared, stream, token).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            await HandleFailureAsync(ex, token).ConfigureAwait(false);
        }
    }

    // An idle parent cannot reserve a slot. Once a native stream arrives, reserve
    // before attaching it so blocked parents hold no extra sessions or leases.
    private async ValueTask QueueAsync(SharedConnection parent, QuicStream stream, CancellationToken token)
    {
        QuicSessionConnection? session = null;
        var reserved = false;
        try
        {
            var admission = _pending.WaitAsync(token);
            if (!admission.IsCompleted)
                ReadyWriterBlocked?.TryWrite(parent);
            await admission.ConfigureAwait(false);
            reserved = true;
            token.ThrowIfCancellationRequested();
            session = parent.Attach(stream);
            // Each reservation owns a channel slot until AcceptAsync or shutdown takes it.
            if (!_ready.Writer.TryWrite(session))
                throw new ChannelClosedException();
        }
        catch
        {
            try
            {
                if (session is null)
                    await stream.DisposeAsync().ConfigureAwait(false);
                else
                    await session.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                if (reserved) _pending.Release();
            }
            throw;
        }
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

    /// <inheritdoc />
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
                    unclaimed.Add(DiscardAsync(session));
                await Task.WhenAll(unclaimed).ConfigureAwait(false);
            }
        }
    }

    private async Task DiscardAsync(ITransportConnection session)
    {
        try { await session.DisposeAsync().ConfigureAwait(false); }
        finally { _pending.Release(); }
    }
}
