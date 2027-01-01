namespace SharpLink.Transport.Quic;

/// <summary>One bidirectional stream per session on a bounded pool of TLS-authenticated QUIC connections.</summary>
public sealed class QuicClientTransportFactory : IClientTransportFactory
{
    private sealed class Slot(QuicClientConnectionOptions options)
    {
        internal readonly QuicClientConnectionOptions Options = options;
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal SharedConnection? Current;
        internal int Pending;
        internal int Load => Pending + (Current?.SessionCount ?? 0);
    }

    private readonly Slot[] _slots;
    private readonly SemaphoreSlim _capacity;
    private readonly QuicTransportOptions _options;
    private readonly Lock _admission = new();
    private readonly CancellationTokenSource _stop = new();
    private int _dialing;
    private TaskCompletionSource? _drained;
    private Task? _shutdown;
    private int _connections;
    private int _streams;

    internal int AvailableSessions => _capacity.CurrentCount;
    internal CancellationToken Stopping => _stop.Token;

    /// <summary>Total physical connections established by this pool.</summary>
    public int ConnectionsOpened => Volatile.Read(ref _connections);
    /// <summary>Total session streams handed to callers.</summary>
    public int StreamsOpened => Volatile.Read(ref _streams);

    /// <summary>Creates a bounded, lazy pool with TLS certificate and hostname verification.</summary>
    public QuicClientTransportFactory(IPEndPoint endpoint, string targetHost, QuicTransportOptions? options = null)
    {
        _options = options ?? new();
        _options.Validate();
        var physicalConnections = _options.DialConnections;
        var privateRoot = _options.PrivateRoot;
        var capacity = checked(physicalConnections * _options.SessionsPerConnection);
        _capacity = new SemaphoreSlim(capacity, capacity);
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentOutOfRangeException.ThrowIfZero(endpoint.Port);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetHost);
        if (!QuicConnection.IsSupported)
            throw new PlatformNotSupportedException("QUIC requires MsQuic and TLS 1.3.");

        _slots = new Slot[physicalConnections];
        for (var i = 0; i < _slots.Length; i++)
            _slots[i] = new Slot(CreateOptions());

        QuicClientConnectionOptions CreateOptions() => new()
        {
            RemoteEndPoint = new IPEndPoint(endpoint.Address, endpoint.Port),
            DefaultCloseErrorCode = 0,
            DefaultStreamErrorCode = QuicTransport.StreamError,
            MaxInboundBidirectionalStreams = 0,
            MaxInboundUnidirectionalStreams = 0,
            HandshakeTimeout = _options.OpenTimeout,
            IdleTimeout = _options.IdleTimeout,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                TargetHost = targetHost,
                ApplicationProtocols = [QuicTransport.Protocol],
                CertificateChainPolicy = privateRoot is null ? null : new X509ChainPolicy
                {
                    TrustMode = X509ChainTrustMode.CustomRootTrust,
                    CustomTrustStore = { privateRoot },
                    RevocationMode = X509RevocationMode.NoCheck,
                    DisableCertificateDownloads = true
                }
            }
        };
    }

    /// <inheritdoc />
    public async ValueTask<ITransportConnection> ConnectAsync(CancellationToken cancellationToken = default)
    {
        Slot? slot = null;
        lock (_admission)
        {
            ObjectDisposedException.ThrowIf(_shutdown is not null, this);
            cancellationToken.ThrowIfCancellationRequested();
            if (_dialing >= _options.PendingSessions)
                throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "QUIC pending dial budget exhausted.");
            _dialing++;
        }

        var attached = false;
        var reserved = false;
        try
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Stopping);
            attempt.CancelAfter(_options.OpenTimeout);
            var token = attempt.Token;
            await _capacity.WaitAsync(token).ConfigureAwait(false);
            reserved = true;
            lock (_admission)
            {
                // Pending opens count immediately, so simultaneous opens cannot all select slot zero.
                slot = _slots[0];
                for (var i = 1; i < _slots.Length; i++)
                    if (_slots[i].Load < slot.Load)
                        slot = _slots[i];
                slot.Pending++;
            }
            await slot.Gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                ThrowIfCancelled(cancellationToken, token);
                var current = slot.Current;
                if (current is null)
                {
                    var connection = await QuicConnection.ConnectAsync(slot.Options, token).ConfigureAwait(false);
                    current = new SharedConnection(connection);
                    lock (_admission)
                        slot.Current = current;
                    Interlocked.Increment(ref _connections);
                }
                QuicTransport.Verify(current.Connection);
                ThrowIfCancelled(cancellationToken, token);
                var stream = await current.Connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, token)
                    .ConfigureAwait(false);
                try
                {
                    lock (_admission)
                    {
                        ThrowIfCancelled(cancellationToken, token);
                        var session = current.Attach(stream, _capacity);
                        slot.Pending--;
                        attached = true;
                        Interlocked.Increment(ref _streams);
                        return session;
                    }
                }
                catch
                {
                    await stream.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
            }
            catch (Exception error) when (error is QuicException { QuicError: not QuicError.StreamAborted }
                or AuthenticationException)
            {
                // Only future attempts can replace a failed connection. Never replay a failed session.
                await RetireAsync(slot).ConfigureAwait(false);
                throw;
            }
            finally
            {
                slot.Gate.Release();
            }
        }
        finally
        {
            lock (_admission)
            {
                if (!attached && slot is not null) slot.Pending--;
                if (!attached && reserved) _capacity.Release();
                if (--_dialing == 0)
                    _drained?.TrySetResult();
            }
        }
    }

    // CancelAsync publishes cancellation before linked callbacks run. Check both sources
    // before each native open and again under the admission lock before handing off a stream.
    private void ThrowIfCancelled(CancellationToken caller, CancellationToken attempt)
    {
        Stopping.ThrowIfCancellationRequested();
        caller.ThrowIfCancellationRequested();
        attempt.ThrowIfCancellationRequested();
    }

    private async ValueTask RetireAsync(Slot slot)
    {
        SharedConnection? old;
        lock (_admission)
        {
            old = slot.Current;
            slot.Current = null;
        }
        if (old is not null)
            await old.DisposeAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        lock (_admission)
        {
            if (_shutdown is null)
            {
                if (_dialing != 0)
                    _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _shutdown = StopAsync();
            }
            return new ValueTask(_shutdown);
        }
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
                // Wait for all gate users, including cancelled waiters, before releasing dependencies.
                if (_drained is not null)
                    await _drained.Task.ConfigureAwait(false);
                await Task.WhenAll(_slots.Select(slot => RetireAsync(slot).AsTask())).ConfigureAwait(false);
            }
        }
        finally
        {
            _stop.Dispose();
            foreach (var slot in _slots)
                slot.Gate.Dispose();
        }
    }
}
