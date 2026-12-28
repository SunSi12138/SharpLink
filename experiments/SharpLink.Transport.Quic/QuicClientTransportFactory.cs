namespace SharpLink.Transport.Quic;

/// <summary>One TLS-authenticated QUIC connection with a bidirectional stream per SharpLink session.</summary>
public sealed class QuicClientTransportFactory : IClientTransportFactory
{
    private readonly QuicClientConnectionOptions _options;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _disposeGate = new();
    private Task? _shutdown;
    private SharedConnection? _current;
    private int _connections;
    private int _streams;

    public int ConnectionsOpened => Volatile.Read(ref _connections);
    public int StreamsOpened => Volatile.Read(ref _streams);

    /// <param name="endpoint">The UDP peer.</param>
    /// <param name="targetHost">Expected certificate name and TLS SNI.</param>
    /// <param name="privateRoot">Optional exclusive private trust anchor. Keep alive until the factory closes.</param>
    /// <param name="initialWindows">Optional receive limits for controlled flow-control measurements.</param>
    public QuicClientTransportFactory(IPEndPoint endpoint, string targetHost, X509Certificate2? privateRoot = null,
        QuicReceiveWindowSizes? initialWindows = null)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentOutOfRangeException.ThrowIfZero(endpoint.Port);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetHost);
        if (!QuicConnection.IsSupported)
            throw new PlatformNotSupportedException("QUIC requires MsQuic and TLS 1.3.");

        _options = new QuicClientConnectionOptions
        {
            RemoteEndPoint = new IPEndPoint(endpoint.Address, endpoint.Port),
            DefaultCloseErrorCode = 0,
            DefaultStreamErrorCode = QuicTransport.StreamError,
            InitialReceiveWindowSizes = initialWindows ?? new(),
            MaxInboundBidirectionalStreams = 0,
            MaxInboundUnidirectionalStreams = 0,
            HandshakeTimeout = QuicTransport.HandshakeTimeout,
            IdleTimeout = QuicTransport.IdleTimeout,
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

    public async ValueTask<ITransportConnection> ConnectAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_stop.IsCancellationRequested, this);
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        attempt.CancelAfter(QuicTransport.HandshakeTimeout);
        var token = attempt.Token;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            if (_current is null)
            {
                _current = new SharedConnection(await QuicConnection.ConnectAsync(_options, token).ConfigureAwait(false));
                Interlocked.Increment(ref _connections);
            }
            try
            {
                QuicTransport.Verify(_current.Connection);
                var stream = await _current.Connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, token)
                    .ConfigureAwait(false);
                var session = await _current.AttachAsync(stream).ConfigureAwait(false);
                Interlocked.Increment(ref _streams);
                return session;
            }
            catch (Exception error) when (error is QuicException { QuicError: not QuicError.StreamAborted }
                or AuthenticationException)
            {
                // Retire this connection for future dials. Never replay a failed session.
                await RetireAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async ValueTask RetireAsync()
    {
        var old = _current;
        _current = null;
        if (old is not null)
            await old.DisposeAsync().ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeGate)
            return new ValueTask(_shutdown ??= StopAsync());
    }

    private async Task StopAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await RetireAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }
}
