namespace SharpLink.Server;

/// <summary>Provides typed, identity-bound callbacks on a listener's peer registry.</summary>
public static class SharpLinkPeerEndpointExtensions
{
    /// <summary>
    /// Drains one built-in listener session, including its reverse calls and the dialer's
    /// outstanding requests. Forces disconnection if the dialer has not retired the
    /// physical connection within the specified grace period.
    /// </summary>
    /// <remarks>
    /// The first bounded stop sets the deadline. Zero requests immediate disconnection.
    /// After initiation, cancellation only stops this caller waiting. Other sessions
    /// and the listener remain available.
    /// </remarks>
    public static ValueTask StopPeerGracefullyAsync(this IPeerSession peer, TimeSpan gracefulTimeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(peer);
        ArgumentOutOfRangeException.ThrowIfLessThan(gracefulTimeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(gracefulTimeout, TimeSpan.FromMilliseconds(uint.MaxValue - 1));
        return peer is SharpLinkServer.ListenerPeer listener
            ? listener.StopWithGraceAsync(gracefulTimeout, cancellationToken)
            : throw new NotSupportedException("This session does not support bounded peer shutdown.");
    }

    /// <summary>
    /// Gets a reusable endpoint for an exact authenticated subject and tenant.
    /// A null tenant matches only credentials without a tenant. If specified, the
    /// scope must also be present on each connection selected for a call.
    /// </summary>
    /// <remarks>
    /// Identity and scope comparisons are ordinal. No active connection is required
    /// until invocation. Reuse the endpoint or proxy to preserve its round-robin cursor.
    /// </remarks>
    public static IPeerEndpoint GetEndpoint(this ISharpLinkPeerRegistry registry, string peerId,
        string? tenantId = null, string? requiredScope = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentException.ThrowIfNullOrWhiteSpace(peerId);
        if (tenantId is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        if (requiredScope is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(requiredScope);
        return registry is SharpLinkServer.ListenerPeerRegistry listener
            ? listener.GetEndpoint(peerId, tenantId, requiredScope)
            : throw new NotSupportedException("This registry does not expose authenticated peer endpoints.");
    }
}

internal sealed partial class SharpLinkServer
{
    internal sealed class ListenerPeerRegistry : SharpLinkPeerRegistry
    {
        private WeakReference<SharpLinkServer>? _listener;

        internal void Attach(SharpLinkServer server) => _listener = new(server);

        internal IPeerEndpoint GetEndpoint(string peerId, string? tenantId, string? scope)
            => new Endpoint(this, peerId, tenantId, scope);

        internal SharpLinkServer Listener =>
            _listener is not null && _listener.TryGetTarget(out var listener)
                ? listener : throw NoSession();
    }

    private static SharpLinkException NoSession() =>
        new(SharpLinkErrorCode.Unavailable, "The peer endpoint has no eligible session.");

    private sealed class Endpoint : IPeerEndpoint
    {
        private readonly ListenerPeerRegistry _registry;
        private readonly Predicate<IPeerSession> _eligible;
        private string? _previous;

        internal Endpoint(ListenerPeerRegistry registry, string peerId, string? tenantId, string? scope)
        {
            _registry = registry;
            PeerId = peerId;
            TenantId = tenantId;
            RequiredScope = scope;
            _eligible = candidate => candidate is ListenerPeer peer && peer.Matches(PeerId, TenantId, RequiredScope);
        }

        public string PeerId { get; }
        public string? TenantId { get; }
        public string? RequiredScope { get; }

        public bool TryGetSession(out IPeerSession? session)
            => _registry.TrySelect(PeerId, _eligible, ref _previous, out session);

        public TContract GetProxy<TContract>() where TContract : IService
        {
            var listener = _registry.Listener;
            // Use the listener's static catalog and codec lifetime. The generated
            // proxy can outlive any particular reverse client and its codec catalog.
            foreach (var manifest in listener._staticManifests)
                foreach (var contract in manifest.Contracts)
                    if (contract.ContractType == typeof(TContract))
                        return (TContract)contract.ProxyFactory(new Channel<TContract>(this, listener._runtimeContext),
                            RpcGeneratedCodecResolver.GetProvider(listener._runtimeContext, typeof(TContract).Assembly));
            throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition,
                "The listener has no static generated proxy for this contract.");
        }
    }

    // Selection occurs at the generated proxy's logical call boundary. The chosen
    // client owns binding, cancellation, deadlines, producer leases and enumeration.
    // A failed call is never submitted to another physical session here.
    private sealed class Channel<TContract>(Endpoint endpoint, IRpcRuntimeContext runtime) : IRpcContractChannel
        where TContract : IService
    {
        public IRpcRuntimeContext RuntimeContext => runtime;

        private IRpcContractChannel Select(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!endpoint.TryGetSession(out var session) || session is not ListenerPeer peer)
                throw NoSession();
            return peer.GetEndpointChannel<TContract>();
        }

        public ValueTask PrepareAsync(TimeSpan timeout, CancellationToken ct = default)
            => Select(ct).PrepareAsync(timeout, ct);

        public ValueTask<TResponse> InvokeUnaryAsync<TRequest, TResponse>(
            RpcMethodDescriptor method, in TRequest request, IRpcCodec<TRequest> requestCodec,
            IRpcCodec<TResponse> responseCodec, SharpLinkMetadata? metadata, CancellationToken ct = default,
            SharpLinkParentDeadline parentDeadline = default)
            => Select(ct).InvokeUnaryAsync(method, in request, requestCodec, responseCodec, metadata, ct, parentDeadline);

        public ValueTask<TResponse> InvokeChildUnaryAsync<TRequest, TResponse>(
            RpcMethodDescriptor method, in TRequest request, IRpcCodec<TRequest> requestCodec,
            IRpcCodec<TResponse> responseCodec, in SharpLinkCallContextValue parent,
            SharpLinkMetadata? metadata = null, CancellationToken ct = default)
            => Select(ct).InvokeChildUnaryAsync(method, in request, requestCodec, responseCodec, in parent, metadata, ct);

        public ValueTask InvokeOneWayAsync<TRequest, TStreams>(RpcMethodDescriptor method,
            in TRequest request, IRpcCodec<TRequest> requestCodec, in TStreams streams, SharpLinkMetadata? metadata,
            CancellationToken ct = default, SharpLinkParentDeadline parentDeadline = default)
            where TStreams : struct, IRpcClientStreamWriter
            => Select(ct).InvokeOneWayAsync(method, in request, requestCodec, in streams, metadata, ct, parentDeadline);

        public ValueTask<TResponse> InvokeClientStreamingAsync<TRequest, TResponse, TStreams>(
            RpcMethodDescriptor method, in TRequest request, IRpcCodec<TRequest> requestCodec,
            IRpcCodec<TResponse> responseCodec, in TStreams streams, SharpLinkMetadata? metadata,
            CancellationToken ct = default, SharpLinkParentDeadline parentDeadline = default)
            where TStreams : struct, IRpcClientStreamWriter
            => Select(ct).InvokeClientStreamingAsync(method, in request, requestCodec, responseCodec,
                in streams, metadata, ct, parentDeadline);

        public IAsyncEnumerable<TResponse> InvokeServerStreamingAsync<TRequest, TResponse>(
            RpcMethodDescriptor method, in TRequest request, IRpcCodec<TRequest> requestCodec,
            IRpcCodec<TResponse> responseCodec, SharpLinkMetadata? metadata, CancellationToken ct = default,
            SharpLinkParentDeadline parentDeadline = default)
            => Select(ct).InvokeServerStreamingAsync(method, in request, requestCodec, responseCodec,
                metadata, ct, parentDeadline);

        public IAsyncEnumerable<TResponse> InvokeDuplexStreamingAsync<TRequest, TResponse, TStreams>(
            RpcMethodDescriptor method, in TRequest request, IRpcCodec<TRequest> requestCodec,
            IRpcCodec<TResponse> responseCodec, in TStreams streams, SharpLinkMetadata? metadata,
            CancellationToken ct = default, SharpLinkParentDeadline parentDeadline = default)
            where TStreams : struct, IRpcClientStreamWriter
            => Select(ct).InvokeDuplexStreamingAsync(method, in request, requestCodec, responseCodec,
                in streams, metadata, ct, parentDeadline);
    }
}
