using SharpLink.Client;

namespace SharpLink.Server;

internal sealed class ListenerPeerOptions
{
    internal SharpLinkServer.ListenerPeerRegistry Registry { get; } = new();
    internal PeerInboundConcurrency? InboundConcurrency { get; set; }
    internal PeerDeadlinePropagation? Deadlines { get; set; }
    internal SharpLinkRetryOptions? Retry { get; set; }
    internal List<SharpLinkInterceptorRegistration>? Interceptors { get; set; }
    internal ISharpLinkClientAuthenticator? Authenticator { get; set; }
    internal Func<IPeerSession, ValueTask>? Connected { get; set; }
}

public sealed partial class SharpLinkServerBuilder
{
    private ListenerPeerOptions? _peerOptions;
    private bool _propagatePeerDeadlines = true;

    /// <summary>Exposes a caller-owned singleton and limits this listener to explicit service registrations.</summary>
    /// <remarks>If this contract is excluded, call <c>EnableService&lt;TContract&gt;()</c> before building.</remarks>
    public SharpLinkServerBuilder AddService<TContract>(TContract instance) where TContract : class, IService
    {
        ArgumentNullException.ThrowIfNull(instance);
        return DisableAutomaticServiceRegistration().ReplaceService(instance);
    }

    /// <summary>
    /// Negotiates reverse RPC and enables the listener's peer registry. Only explicitly
    /// registered, replaced or enabled services can be invoked on this listener.
    /// </summary>
    public SharpLinkServerBuilder EnablePeerRpc()
    {
        Configure(() => ConfigurePeer());
        return this;
    }

    /// <summary>
    /// Controls whether callbacks to the requesting peer inherit the active handler's
    /// remaining deadline. Enabled by default. Authenticated connections share a deadline
    /// only for the same subject and tenant. Anonymous calls stay within their session.
    /// This setting alone does not enable Peer RPC or change service registration.
    /// </summary>
    public SharpLinkServerBuilder UsePeerDeadlinePropagation(bool enabled)
    {
        Configure(() => _propagatePeerDeadlines = enabled);
        return this;
    }

    /// <summary>
    /// Enables Peer RPC and built-in retries for explicitly idempotent reverse unary calls.
    /// Retries are disabled by default. Each logical call keeps its selected session and deadline.
    /// Forward calls retain the dialer's own policy.
    /// </summary>
    /// <param name="configure">Optional changes to the current settings. Validated values are copied
    /// before this method returns. The attempt limit includes the initial request.</param>
    /// <remarks>
    /// Attempts share the original deadline and physical session. A retry never reconnects
    /// or selects another peer. OneWay and streaming calls are never replayed.
    /// </remarks>
    public SharpLinkServerBuilder UsePeerRetry(Action<SharpLinkRetryOptions>? configure = null)
    {
        Configure(() =>
        {
            var retry = _peerOptions?.Retry?.CloneValidated() ?? new SharpLinkRetryOptions();
            configure?.Invoke(retry);
            EnsureMutable();
            var snapshot = retry.CloneValidated();
            ConfigurePeer().Retry = snapshot;
        });
        return this;
    }

    /// <summary>Enables Peer RPC and adds an interceptor to outbound reverse calls only.</summary>
    public SharpLinkServerBuilder AddPeerInterceptor(ISharpLinkInterceptor interceptor)
        => AddPeerInterceptor(SharpLinkInterceptorRegistration.Around(interceptor));

    /// <summary>Adds a typed or open registration to the outbound reverse client pipeline only.</summary>
    public SharpLinkServerBuilder AddPeerInterceptor(SharpLinkInterceptorRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        Configure(() => (ConfigurePeer().Interceptors ??= []).Add(registration));
        return this;
    }

    /// <summary>Enables Peer RPC and invokes the callback after registering a peer if it is still active.</summary>
    /// <param name="callback">Return a <see cref="ValueTask"/> representing the entire notification.
    /// For synchronous work, return <see cref="ValueTask.CompletedTask"/>.</param>
    /// <remarks>
    /// An unhandled callback exception disconnects the peer. Disconnecting releases the
    /// peer's resources even if the callback is still running.
    /// </remarks>
    public SharpLinkServerBuilder OnPeerConnected(Func<IPeerSession, ValueTask> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        Configure(() => ConfigurePeer().Connected = callback);
        return this;
    }

    /// <summary>Supplies this listener's own credentials for the reverse handshake.</summary>
    public SharpLinkServerBuilder UsePeerAuthenticator(ISharpLinkClientAuthenticator authenticator)
    {
        ArgumentNullException.ThrowIfNull(authenticator);
        Configure(() => ConfigurePeer().Authenticator = authenticator);
        return this;
    }

    private ListenerPeerOptions ConfigurePeer()
    {
        _automaticServiceRegistration = false;
        return _peerOptions ??= new ListenerPeerOptions();
    }
}

internal sealed partial class ServerConnectionState
{
    internal IPeerSession? PeerSession
    {
        get => Volatile.Read(ref _peerSession);
        set => Volatile.Write(ref _peerSession, value);
    }
    private IPeerSession? _peerSession;
}

internal sealed partial class SharpLinkServer
{
    internal PeerEndpointPlan<ListenerPeerOptions>? PeerPlan { get; init; }
    internal ListenerPeerOptions? PeerOptions => PeerPlan?.Options;
    public ISharpLinkPeerRegistry Peers => PeerOptions?.Registry
        ?? throw new NotSupportedException("Enable Peer RPC on the server builder first.");

    private async Task RunPeerAsync(
        ServerConnectionState connection, PeerEndpointPlan<ListenerPeerOptions> plan, ReversePeerTransport reverse)
    {
        var options = plan.Options;
        var session = connection.Session;
        if (options.Deadlines is { } deadlines)
            session.PeerDeadlines = deadlines.ForPeer(connection.AuthenticationContext);
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(
            session.LifetimeToken, connection.ConnectionToken);
        var ct = lifetime.Token;
        try
        {
            reverse.RequestCredentialExpiresAt = connection.AuthenticationContext?.ExpiresAt;
            var builder = SharpLinkClientBuilder.Create()
                .UseTransport(new ReverseFactory(reverse))
                .UseGeneratedManifestSource(plan.Manifests)
                .UseLoggerFactory(plan.LoggerFactory)
                .UseTimeProvider(_runtimeContext.TimeProvider)
                .UseRequestTimeout()
                .UseRuntime(_runtimeContext.ConfigurePeerRuntime)
                .UseProtocol(reverse.ConfigureProtocol);
            if (options.Retry is { } retry)
                builder.UseRetry(target =>
                {
                    target.MaxAttempts = retry.MaxAttempts;
                    target.InitialBackoff = retry.InitialBackoff;
                    target.MaxBackoff = retry.MaxBackoff;
                    target.JitterRatio = retry.JitterRatio;
                });
            if (options.Authenticator is not null)
                builder.UseAuthenticator(options.Authenticator);
            if (options.Interceptors is { } registrations)
            {
                foreach (var registration in registrations)
                    builder.AddInterceptor(registration);
            }
            await using var client = (SharpLinkClient)builder.Build();
            client.PeerDeadlines = session.PeerDeadlines;
            client.TelemetryTransportRole = session.TransportRole;
            reverse.BindRetirement(connection.DrainUnpublishedPeerAsync);
            await client.ConnectAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (connection.LifecycleState != ServerConnectionLifecycleState.Ready)
            {
                await PreserveForwardDrainAsync(connection, ct).ConfigureAwait(false);
                return;
            }

            var peer = new ListenerPeer(connection, client);
            connection.PeerSession = peer;
            try
            {
                try { options.Registry.Register(peer); }
                catch (InvalidOperationException) when (peer.State != PeerSessionState.Active)
                {
                    // A listener shutdown already owns the physical drain. If only
                    // the reverse reader sealed admission, we still owe the dialer
                    // the normal GoAway reply, even though no peer was published.
                    if (connection.LifecycleState != ServerConnectionLifecycleState.Ready ||
                        client.ReversePeerState != ClientConnectionState.Draining)
                    {
                        await PreserveForwardDrainAsync(connection, ct).ConfigureAwait(false);
                        return;
                    }
                }

                TrackFrameworkTask(RespondToPeerRetirementAsync(reverse, peer, ct), "PeerRetirement");
                if (options.Connected is { } connected)
                {
                    var notification = InvokeConnectedAsync(connected, peer, ct);
                    try { await notification.WaitAsync(ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        // A callback may itself be awaiting StopAsync. Observe any eventual fault
                        // without making framework shutdown wait for application-owned work.
                        _ = ObserveDetachedTaskAsync(notification);
                        return;
                    }
                }
                await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            }
            finally
            {
                peer.Detach();
                options.Registry.Unregister(peer);
                connection.PeerSession = null;
            }
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        catch (Exception error)
        {
            session.NotifyDisconnected(error);
            throw;
        }
        finally
        {
            await reverse.DisposeAsync().ConfigureAwait(false);
        }
    }

    // Disposing the reverse client closes its physical transport too. If Stop won
    // the handshake race, keep the logical client alive without publishing a peer.
    // The physical owner cancels lifetime after flushing accepted replies, on
    // disconnect or at the end of the shutdown grace period.
    private static Task PreserveForwardDrainAsync(ServerConnectionState connection, CancellationToken lifetime)
        => connection.LifecycleState == ServerConnectionLifecycleState.Draining
            ? Task.Delay(Timeout.InfiniteTimeSpan, lifetime)
            : Task.CompletedTask;

    private static async Task InvokeConnectedAsync(
        Func<IPeerSession, ValueTask> connected, IPeerSession peer, CancellationToken ct)
    {
        // Let disconnect proceed even if the callback blocks before returning its ValueTask.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        if (!ct.IsCancellationRequested && peer.State == PeerSessionState.Active)
            await connected(peer).ConfigureAwait(false);
    }

    private static async Task ObserveDetachedTaskAsync(Task notification)
        => await notification.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    private sealed class ReverseFactory(ReversePeerTransport transport) : IClientTransportFactory
    {
        private int _claimed;

        public ValueTask<ITransportConnection> ConnectAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Interlocked.Exchange(ref _claimed, 1) != 0)
                throw new SharpLinkException(SharpLinkErrorCode.ConnectionClosed,
                    "A peer proxy cannot reconnect to a different physical session.");
            return ValueTask.FromResult<ITransportConnection>(transport);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    internal sealed class ListenerPeer(ServerConnectionState connection, SharpLinkClient client) : IRawPeerSession
    {
        // A retained callback or a cached handle must not root the connection, generated
        // service graph or reverse client after the physical session has ended.
        private sealed record Attachment(ServerConnectionState Connection, SharpLinkClient Client)
        {
            internal readonly Lock DrainGate = new();
            internal Task? Drain;
            internal Task? Stop;
            internal ConcurrentDictionary<Type, IRpcContractChannel>? EndpointChannels;
        }
        private Attachment? _attachment = new(connection, client);
        internal void Detach() => Interlocked.Exchange(ref _attachment, null);

        public string SessionId { get; } = connection.Session.Id;
        public string? PeerId { get; } = connection.AuthenticationContext?.Subject;
        public PeerTransportRole TransportRole => PeerTransportRole.Listener;
        public bool IsBidirectionalEnabled => true;
        public PeerSessionState State
        {
            get
            {
                var active = Volatile.Read(ref _attachment);
                var state = GetState(active);
                return state == PeerSessionState.Active && IdentityExpired(active!)
                    ? PeerSessionState.Draining : state;
            }
        }

        private static bool IdentityExpired(Attachment active)
            => active.Connection.AuthenticationContext?.ExpiresAt is { } expires &&
               expires <= active.Connection.Session.RuntimeContext.TimeProvider.GetUtcNow();

        private static PeerSessionState GetState(Attachment? attachment)
            => attachment is null || !attachment.Connection.Session.IsConnected ? PeerSessionState.Closed :
            attachment.Connection.LifecycleState switch
            {
                ServerConnectionLifecycleState.Ready => attachment.Client.ReversePeerState switch
                {
                    ClientConnectionState.Ready => PeerSessionState.Active,
                    ClientConnectionState.Draining => PeerSessionState.Draining,
                    _ => PeerSessionState.Closed
                },
                ServerConnectionLifecycleState.Draining => PeerSessionState.Draining,
                ServerConnectionLifecycleState.Handshaking => PeerSessionState.Connecting,
                _ => PeerSessionState.Closed
            };

        internal bool Matches(string peerId, string? tenantId, string? scope)
        {
            var identity = Volatile.Read(ref _attachment)?.Connection.AuthenticationContext;
            return identity is not null && identity.Subject == peerId && identity.TenantId == tenantId &&
                (scope is null || identity.HasScope(scope));
        }

        internal IRpcContractChannel GetEndpointChannel<TContract>() where TContract : IService
        {
            var active = RequireActive();
            // Cache on the detachable attachment, never on the endpoint. A replacement
            // session owns a different route table even when the identity is unchanged.
            var channels = LazyInitializer.EnsureInitialized(ref active.EndpointChannels);
            return channels.GetOrAdd(typeof(TContract), static (_, client) =>
                client.CreateContractChannel(client.GetLocalContract<TContract>()), active.Client);
        }

        public TContract GetProxy<TContract>() where TContract : IService
        {
            return ((ISharpLinkClient)RequireActive().Client).GetProxy<TContract>();
        }

        public ValueTask<ReadOnlyMemory<byte>> InvokeRawAsync(
            RpcRouteId routeId,
            ReadOnlyMemory<byte> requestPayload,
            RpcFramePriority priority = RpcFramePriority.Request,
            CancellationToken cancellationToken = default)
        {
            var active = RequireActive();
            if (priority != RpcFramePriority.Request)
                throw new ArgumentOutOfRangeException(nameof(priority), "Unary requests use the request lane.");
            return active.Client.InvokePeerRouteAsync(routeId, requestPayload, cancellationToken);
        }

        private Attachment RequireActive()
        {
            var active = Volatile.Read(ref _attachment);
            if (active is null || GetState(active) != PeerSessionState.Active)
                throw new SharpLinkException(SharpLinkErrorCode.Unavailable, "The peer is no longer accepting calls.");
            if (IdentityExpired(active))
                throw new SharpLinkException(SharpLinkErrorCode.AuthenticationExpired, "The peer identity expired.");
            return active;
        }

        internal ValueTask StopWithGraceAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var active = Volatile.Read(ref _attachment);
            if (active is null)
                return ValueTask.CompletedTask;

            Task stop;
            lock (active.DrainGate)
            {
                if (active.Stop is null)
                {
                    active.Stop = StopSessionAsync(active.Connection, timeout);
                    _ = ObserveDetachedTaskAsync(active.Stop);
                }
                stop = active.Stop;
            }
            return new ValueTask(stop.WaitAsync(cancellationToken));
        }

        private async Task StopSessionAsync(ServerConnectionState owner, TimeSpan timeout)
        {
            var session = owner.Session;
            if (timeout == TimeSpan.Zero)
            {
                session.NotifyDisconnected();
                return;
            }

            using var grace = new CancellationTokenSource(timeout, session.RuntimeContext.TimeProvider);
            try
            {
                await InitiateGoAwayAsync(cancellationToken: grace.Token).ConfigureAwait(false);
                // GoAway delivery alone does not prove that the dialer consumed
                // forward replies. The dialer retires after its last response.
                await owner.SessionTask.WaitAsync(grace.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (grace.IsCancellationRequested)
            {
                session.NotifyDisconnected();
            }
            catch (Exception error) when (session.LifetimeToken.IsCancellationRequested &&
                error is OperationCanceledException or SharpLinkException or System.IO.IOException or ObjectDisposedException)
            {
                // The opposite side closed while its acknowledgement was in flight.
            }
        }

        public async ValueTask InitiateGoAwayAsync(
            SharpLinkErrorCode reason = SharpLinkErrorCode.Unavailable,
            string? message = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!ProtocolV2PayloadCodec.IsDefinedErrorCode(reason))
                throw new ArgumentOutOfRangeException(nameof(reason));
            var active = Volatile.Read(ref _attachment);
            if (active is null)
                return;

            Task drain;
            lock (active.DrainGate)
            {
                if (active.Drain is null)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    active.Drain = DrainAsync(active, reason, message);
                    // The last waiter can leave before a transport failure becomes visible.
                    _ = ObserveDetachedTaskAsync(active.Drain);
                }
                drain = active.Drain;
            }
            // Admission cannot be reopened once marked draining. A caller may stop waiting,
            // but only termination of the physical connection can abort the committed drain.
            await drain.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        private static async Task DrainAsync(Attachment active, SharpLinkErrorCode reason, string? message)
        {
            var connection = active.Connection;
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(
                connection.Session.LifetimeToken, connection.ConnectionToken);
            connection.MarkDraining();
            try
            {
                // The dialer may retire an idle transport immediately after receiving GoAway.
                await active.Client.DrainPeerCallsAsync(lifetime.Token).ConfigureAwait(false);
                await connection.WaitForPeerOneWayAsync(lifetime.Token).ConfigureAwait(false);
                await connection.Session.SendGoAwayAsync(connection.LastAcceptedRequestId,
                    reason, message, lifetime.Token).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                if (!lifetime.IsCancellationRequested)
                    connection.Session.NotifyDisconnected(error);
                throw;
            }
        }

        public ValueTask DisposeAsync()
        {
            Volatile.Read(ref _attachment)?.Connection.Session.NotifyDisconnected();
            return ValueTask.CompletedTask;
        }
    }
}
