using System.Diagnostics;

namespace SharpLink.Transport.Quic;

/// <summary>One bidirectional stream per session on a bounded pool of TLS-authenticated QUIC connections.</summary>
public sealed class QuicClientTransportFactory : IClientTransportFactory
{
    private sealed class Slot(QuicClientConnectionOptions options)
    {
        internal readonly QuicClientConnectionOptions Options = options;
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal SharedConnection? Current;
        internal Opening? LastOpening;
        internal int Pending;
        internal int Load => Pending + (Current?.SessionCount ?? 0);
    }

    private readonly Slot[] _slots;
    private readonly bool _lanes;
    private readonly Lock _admission = new();
    private readonly CancellationTokenSource _stop = new();
    private int _dialing;
    private TaskCompletionSource? _drained;
    private Task? _shutdown;
    private int _connections;
    private int _streams;

    internal CancellationToken Stopping => _stop.Token;

    // Read after the initial dials complete. The initiating processor can
    // differ from the native worker servicing the connection.
    internal readonly record struct Opening(int Processor, long Started, long Finished);
    internal Opening?[] Openings => _slots.Select(slot => slot.LastOpening).ToArray();

    public int ConnectionsOpened => Volatile.Read(ref _connections);
    public int StreamsOpened => Volatile.Read(ref _streams);

    /// <param name="endpoint">The UDP peer.</param>
    /// <param name="targetHost">Expected certificate name and TLS SNI.</param>
    /// <param name="privateRoot">Optional exclusive private trust anchor. Keep alive until the factory closes.</param>
    /// <param name="initialWindows">Optional receive limits for controlled flow-control measurements.</param>
    /// <param name="physicalConnections">Maximum concurrent connection slots (1–16), opened on demand.</param>
    public QuicClientTransportFactory(IPEndPoint endpoint, string targetHost, X509Certificate2? privateRoot = null,
        QuicReceiveWindowSizes? initialWindows = null, int physicalConnections = 1)
        : this(endpoint, targetHost, privateRoot, initialWindows, physicalConnections, lanes: false) { }

    /// <summary>Opt in to one dedicated physical connection with four streams per session.</summary>
    /// <remarks>The dial slots bound concurrent handshakes. The SharpLink pool bounds active sessions.</remarks>
    public static QuicClientTransportFactory CreateLanes(IPEndPoint endpoint, string targetHost,
        X509Certificate2? privateRoot = null, QuicReceiveWindowSizes? initialWindows = null, int dialSlots = 1)
        => new(endpoint, targetHost, privateRoot, initialWindows, dialSlots, lanes: true);

    private QuicClientTransportFactory(IPEndPoint endpoint, string targetHost, X509Certificate2? privateRoot,
        QuicReceiveWindowSizes? initialWindows, int physicalConnections, bool lanes)
    {
        _lanes = lanes;
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentOutOfRangeException.ThrowIfZero(endpoint.Port);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetHost);
        if (physicalConnections is < 1 or > 16)
            throw new ArgumentOutOfRangeException(nameof(physicalConnections));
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
            InitialReceiveWindowSizes = initialWindows ?? new(),
            MaxInboundBidirectionalStreams = 0,
            MaxInboundUnidirectionalStreams = 0,
            HandshakeTimeout = QuicTransport.HandshakeTimeout,
            IdleTimeout = QuicTransport.IdleTimeout,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                TargetHost = targetHost,
                ApplicationProtocols = [lanes ? QuicLaneConnection.Protocol : QuicTransport.Protocol],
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
        Slot slot;
        lock (_admission)
        {
            ObjectDisposedException.ThrowIf(_shutdown is not null, this);
            cancellationToken.ThrowIfCancellationRequested();
            // Include queued dials so concurrent callers spread out before any handshake completes.
            slot = _slots[0];
            for (var i = 1; i < _slots.Length; i++)
                if (_slots[i].Load < slot.Load)
                    slot = _slots[i];
            slot.Pending++;
            _dialing++;
        }

        var attached = false;
        try
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Stopping);
            attempt.CancelAfter(QuicTransport.HandshakeTimeout);
            var token = attempt.Token;
            await slot.Gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                ThrowIfCancelled(cancellationToken, token);
                var current = slot.Current;
                if (current is null)
                {
                    var processor = Thread.GetCurrentProcessorId();
                    var started = Stopwatch.GetTimestamp();
                    var connection = await QuicConnection.ConnectAsync(slot.Options, token).ConfigureAwait(false);
                    var finished = Stopwatch.GetTimestamp();
                    slot.LastOpening = new Opening(processor, started, finished);
                    if (_lanes)
                    {
                        var bound = await QuicLaneConnection.BindAsync(connection, client: true, token)
                            .ConfigureAwait(false);
                        try
                        {
                            lock (_admission)
                            {
                                ThrowIfCancelled(cancellationToken, token);
                                slot.Pending--;
                                attached = true;
                                Interlocked.Increment(ref _connections);
                                Interlocked.Add(ref _streams, QuicLaneStream.LaneCount);
                                return bound;
                            }
                        }
                        catch
                        {
                            await bound.DisposeAsync().ConfigureAwait(false);
                            throw;
                        }
                    }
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
                        var session = current.Attach(stream);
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
                if (!attached)
                    slot.Pending--;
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
