using System.Runtime.CompilerServices;

namespace SharpLink;

// A one-time projection cannot track independently advancing clocks.
// Retain the original budget for this call, never the session or its credentials.
internal sealed class ForeignParentDeadline(SharpLinkParentDeadline parent) : IRpcDeadlineSource
{
    private readonly SharpLinkParentDeadline _parent = parent;
    public RpcDeadlineOrigin? Origin { get; } = parent.Deadline.Origin;

    // The writer and retry loop each receive a copy of the local deadline.
    // Publish only earlier limits. A saved interceptor context can concurrently
    // supply this call as an ancestor, but its children have their own slot.
    private sealed class Cutoff(RpcDeadline deadline)
    {
        internal readonly RpcDeadline Deadline = deadline;
    }
    private volatile Cutoff? _cutoff;
    internal RpcDeadline Current(in RpcDeadline original) => _cutoff?.Deadline ?? original;

    internal bool Refresh(ref RpcDeadline local, TimeProvider clock)
    {
        // Anchor before sampling foreign clocks so a slow callback spends
        // local time too. An interceptor can pass its own projection onward.
        var now = clock.GetTimestamp();
        var frequency = clock.TimestampFrequency;
        var limit = local.GetRemainingAt(now, frequency);
        if (_cutoff is { } saved && saved.Deadline.IsEarlierOrEqual(local, now)) local = saved.Deadline;
        var projected = local.GetRemainingAt(now, frequency);
        var budget = projected;
        for (ForeignParentDeadline? source = this; source != null;
             source = source._parent.Deadline.Source as ForeignParentDeadline)
        {
            var parent = source._parent.Deadline;
            if (parent.Source is ForeignParentDeadline ancestor) parent = ancestor.Current(parent);
            var remaining = ReferenceEquals(source._parent.Clock, clock)
                ? parent.GetRemainingAt(now, frequency) : parent.GetRemaining(source._parent.Clock!);
            if (remaining < budget) budget = remaining;
        }
        // Record even a zero budget before reporting expiry. Retry arbitration
        // distinguishes this deadline from a replacement binding's timeout.
        if (budget < projected)
        {
            local = RpcDeadline.Create(budget, now, frequency) with { Source = this };
            _cutoff = new(local);
        }
        if (local.IsExpired(clock)) throw PeerSession.Deadline();
        return budget < limit;
    }
}

internal sealed partial class PeerChannel(SharpLinkNode node, Func<PeerSession[]> snapshot, ContractView contract,
    RpcProxyOptions? options) : IRpcContractChannel
{
    private SharpLinkNode Node => node;
    private ModuleAssets? _module;
    private RpcTarget? _target;
    private NodeHealthProbe? _probe;

    private sealed class ModuleUpload(IRpcClientStreamWriter streams, ModuleAssets assets) : IRpcClientStreamWriter
    {
        public async ValueTask WriteAsync(IRpcClientStreamSink sink, long requestId, CancellationToken cancellationToken)
        {
            using var lease = assets.Retain();
            await streams.WriteAsync(sink, requestId, cancellationToken).ConfigureAwait(false);
        }
    }

    private IRpcClientStreamWriter? PinUpload(IRpcClientStreamWriter? streams)
        => streams == null || _module == null ? streams : new ModuleUpload(streams, _module);

    private BoundRoutes[] _routes = [];
    private int _cursor;
    private readonly Lock _preparation = new();
    private long _preparingRevision, _publishedRevision;
    private readonly PeerSession? _fixedSession = snapshot.Target as PeerSession;
    internal bool IsFixed => _fixedSession != null;
    /// <summary>Gets the runtime shared by every endpoint and direction.</summary>
    public IRpcRuntimeContext RuntimeContext => node.RuntimeContext;

    internal static RpcProxy<T> Create<T>(SharpLinkNode node, Func<PeerSession[]> snapshot, RpcProxyOptions? options,
        RpcTarget? target = null, RpcGenerationSelection? selection = null, NodeHealthProbe? probe = null)
        where T : IService
    {
        if (options is { AutoPrepareNewConnections: true, BalancePreparedEndpoints: false } or
            { RequireExplicitPreparation: true, WaitForReconnect: true })
            throw new ArgumentException("Incompatible proxy preparation options.", nameof(options));
        var (contract, provider) = node.ResolveContract(typeof(T), out var assets);
        try
        {
            var view = selection == null ? new ContractView(contract.ContractId, default, contract.Methods) :
                new RoutedContractView(contract.ContractId, default, contract.Methods, selection);
            var channel = new PeerChannel(node, snapshot, view, options)
            {
                _module = assets,
                _target = target,
                _probe = probe
            };
            return new((T)contract.ProxyFactory(channel, provider), channel);
        }
        finally { assets?.Release(); }
    }

    public async ValueTask PrepareAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        cancellationToken.ThrowIfCancellationRequested();
        await PrepareForAsync(RpcDeadline.Create(timeout, node.Clock), cancellationToken, null).ConfigureAwait(false);
    }

    private async ValueTask PrepareForAsync(RpcDeadline deadline, CancellationToken cancellationToken, long? requiredMethod)
    {
        using var module = node.PinModule(_module);
        var revision = Interlocked.Increment(ref _preparingRevision);
        var eligible = Eligible(deadline.Origin);
        // Sampling eligibility can itself consume part or all of the original
        // budget. Never restart the clock when switching from selection to binding.
        cancellationToken.ThrowIfCancellationRequested();
        if (deadline.Source is ForeignParentDeadline initial) initial.Refresh(ref deadline, node.Clock);
        if (deadline.IsExpired(node.Clock)) throw PeerSession.Deadline();
        if (eligible.Length == 0) throw PeerSession.Unavailable();
        var pending = eligible.Select(peer => PrepareOne(peer)).ToArray();
        // A cancelled observer must not cancel shared binds or leave later failures unobserved.
        foreach (var bind in pending)
            if (!bind.IsCompletedSuccessfully) _ = bind.ContinueWith(static t => { _ = t.Exception; },
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        var remaining = pending.ToList();
        while (true)
        {
            if (deadline.Source is ForeignParentDeadline waiting) waiting.Refresh(ref deadline, node.Clock);
            var wait = deadline.GetRemaining(node.Clock);
            if (wait <= TimeSpan.Zero) throw PeerSession.Deadline();
            try { await Task.WhenAny(remaining).WaitAsync(wait, node.Clock, cancellationToken).ConfigureAwait(false); }
            catch (TimeoutException) { throw PeerSession.Deadline(); }
            cancellationToken.ThrowIfCancellationRequested();
            remaining.RemoveAll(t => t.IsCompleted);
            if (Publish(deadline, cancellationToken))
            {
                if (remaining.Count != 0) _ = ExtendAsync();
                break;
            }
            if (remaining.Count == 0)
            {
                if (pending.All(t => !t.IsCompletedSuccessfully))
                    await pending[0].ConfigureAwait(false);
                if (requiredMethod is { } method && pending.Any(t => t.IsCompletedSuccessfully && !t.Result.Retired) &&
                    !pending.Any(t => t.IsCompletedSuccessfully && !t.Result.Retired && t.Result.Routes.ContainsKey(method)))
                    throw DeniedMethod();
                throw PeerSession.Unavailable();
            }
        }
        if (options?.AutoPrepareNewConnections == true && Interlocked.Exchange(ref _watching, 1) == 0)
        {
            node.Watch(this);
            if (snapshot().Any(peer => !eligible.Contains(peer))) Refresh();
        }

        bool Publish(RpcDeadline observer = default, CancellationToken token = default)
        {
            var current = snapshot();
            var prepared = pending.Where(t => t.IsCompletedSuccessfully).Select(t => t.Result)
                .Where(r => !r.Retired && current.Contains(r.Session)).ToArray();
            // Keep other methods' grants for subsequent calls, but an on-demand
            // preparation can return only when the requested method is ready.
            var qualifies = Qualifies(requiredMethod is { } id
                ? prepared.Where(r => r.Routes.ContainsKey(id)).ToArray() : prepared);
            // Revalidation can run an application clock. Until the first
            // publication the observer still owns its deadline and cancellation.
            if (observer.Source is ForeignParentDeadline parent) parent.Refresh(ref observer, node.Clock);
            if (observer.IsExpired(node.Clock)) throw PeerSession.Deadline();
            token.ThrowIfCancellationRequested();
            if (!qualifies) return false;
            lock (_preparation)
            {
                if (_publishedRevision <= revision)
                {
                    _publishedRevision = revision;
                    Volatile.Write(ref _routes, prepared);
                }
            }
            return true;
        }

        // Do not delay a sufficient cohort for a slow endpoint. Late successful
        // bindings may join this same snapshot until a newer one is published.
        async Task ExtendAsync()
        {
            try
            {
                while (remaining.Count != 0)
                {
                    await Task.WhenAny(remaining).ConfigureAwait(false);
                    remaining.RemoveAll(t => t.IsCompleted);
                    Publish();
                }
            }
            catch (Exception error) { System.Diagnostics.Trace.TraceWarning("Binding refresh failed: {0}", error.GetType().Name); }
        }

        async Task<BoundRoutes> PrepareOne(PeerSession session)
        {
            try { return await session.Bind(contract).ConfigureAwait(false); }
            catch (Exception error) { System.Diagnostics.Trace.TraceInformation("Binding failed: {0}", error.GetType().Name); throw; }
        }
    }

    private PeerSession[] Eligible(RpcDeadlineOrigin? origin)
    {
        var current = snapshot();
        if (origin == null || current.Length == 0) return current;
        origin.CheckExpiry();
        // The snapshot may be owned by a shared proxy. Filter only this
        // invocation and leave its other callers' session arrays intact.
        var count = 0;
        var eligible = current;
        for (int index = 0; index < current.Length; ++index)
        {
            if (!current[index].AcceptsParent(origin)) continue;
            if (count != index)
            {
                if (eligible == current) eligible = (PeerSession[])current.Clone();
                eligible[count] = current[index];
            }
            ++count;
        }
        if (count == 0) throw RpcDeadlineOrigin.Denied();
        return count == current.Length ? current : eligible[..count];
    }

    private static SharpLinkException DeniedMethod()
        => new(SharpLinkErrorCode.AuthorizationDenied, "The method is outside the permitted view.");

    internal ValueTask<RouteSelection> ChooseAsync(long method, ref RpcDeadline deadline, CancellationToken token,
        bool submitted = false)
    {
        token.ThrowIfCancellationRequested();
        if (deadline.Source is ForeignParentDeadline parent) parent.Refresh(ref deadline, node.Clock);
        if (_fixedSession != null && Volatile.Read(ref _routes) is [{ Retired: false } single] published &&
            _fixedSession.IsActive)
        {
            if (deadline.Origin is { } origin)
            {
                origin.CheckExpiry();
                if (!_fixedSession.AcceptsParent(origin)) throw RpcDeadlineOrigin.Denied();
            }
            if (!single.Routes.ContainsKey(method)) throw DeniedMethod();
            return new(new RouteSelection(single, null, published));
        }
        return ChooseFromPoolAsync(method, deadline, token, submitted);
    }

    // Published cohorts are immutable. Reuse the original array when every
    // route qualifies. Only a partial grant or retirement needs a subset.
    private static BoundRoutes[] ReadyRoutes(BoundRoutes[] published, PeerSession[] current, long method, out int active)
    {
        active = 0;
        int count = 0;
        var ready = published;
        for (int i = 0; i < published.Length; i++)
        {
            var route = published[i];
            if (route.Retired || !current.Contains(route.Session)) continue;
            ++active;
            if (!route.Routes.ContainsKey(method)) continue;
            if (count != i)
            {
                if (ready == published) ready = (BoundRoutes[])published.Clone();
                ready[count] = route;
            }
            ++count;
        }
        return count == published.Length ? published : ready[..count];
    }

    private async ValueTask<RouteSelection> ChooseFromPoolAsync(long method, RpcDeadline deadline, CancellationToken token,
        bool submitted)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var published = Volatile.Read(ref _routes);
            var current = Eligible(deadline.Origin);
            if (deadline.Source is ForeignParentDeadline parent) parent.Refresh(ref deadline, node.Clock);
            var ready = ReadyRoutes(published, current, method, out var active);
            if (Qualifies(ready))
            {
                var selected = options is { BalancePreparedEndpoints: false }
                    ? ready[0] : ready[(uint)Interlocked.Increment(ref _cursor) % (uint)ready.Length];
                return new(selected, _target, ready);
            }
            if (active != 0 && (active == current.Length || options?.RequireExplicitPreparation == true))
            {
                if (ready.Length == 0) throw DeniedMethod();
                if (active == current.Length) throw PeerSession.Unavailable();
            }
            // A strict identity proxy also needs preparation after losing its last
            // session. Preserve the delivery outcome of an already submitted call.
            if (options?.RequireExplicitPreparation == true &&
                (current.Length != 0 || !submitted && snapshot.Target is PeerEndpoint && node.State == NodeState.Running))
                throw new SharpLinkException(SharpLinkErrorCode.NotPrepared, "Prepare this proxy before calling it.");
            // Retry policy permits a fresh selection after backoff, not a new
            // reconnect wait once any attempt of this logical call was sent.
            if (current.Length == 0 && (submitted || options?.WaitForReconnect != true)) throw PeerSession.Unavailable();
            if (current.Length == 0)
            {
                // Subscribe before the second snapshot to avoid missing a reconnect.
                var changed = node.ConnectionChanges(_target);
                var connected = snapshot().Length != 0;
                var remaining = deadline.GetRemaining(node.Clock);
                if (remaining <= TimeSpan.Zero) throw PeerSession.Deadline();
                if (connected) continue;
                try { await changed.WaitAsync(remaining, node.Clock, token).ConfigureAwait(false); }
                catch (TimeoutException) { throw PeerSession.Deadline(); }
            }
            else await PrepareForAsync(deadline, token, method).ConfigureAwait(false);
        }
    }

    private RpcDeadline Budget(RpcMethodDescriptor method, SharpLinkParentDeadline parent)
    {
        if (method.ContractId != contract.Id) throw new ArgumentException("Wrong contract.", nameof(method));
        var budget = node.Limits.CallTimeout;
        if (method.MethodTimeout is { } timeout && timeout > TimeSpan.Zero && timeout < budget) budget = timeout;
        if (budget <= TimeSpan.Zero) throw PeerSession.Deadline();
        var clock = node.Clock;
        if (parent.Clock is not { } source || !parent.Deadline.HasValue)
        {
            var local = RpcDeadline.Create(budget, clock);
            return _probe?.Limit(local) ?? local;
        }

        // Keep an earlier shared-clock boundary exactly, even between TimeSpan ticks.
        // For distinct clocks, charge the child for time spent sampling the parent.
        var started = clock.GetTimestamp();
        var frequency = clock.TimestampFrequency;
        var shared = ReferenceEquals(source, clock);
        var remaining = shared ? parent.Deadline.GetRemainingAt(started, frequency)
            : parent.Deadline.GetRemaining(source);
        if (remaining <= TimeSpan.Zero) throw PeerSession.Deadline();
        var deadline = shared && remaining <= budget ? parent.Deadline
            : RpcDeadline.Create(remaining < budget ? remaining : budget, started, frequency);
        if (deadline.IsExpired(clock)) throw PeerSession.Deadline();
        return (_probe?.Limit(deadline) ?? deadline) with
        {
            Source = shared && parent.Deadline.Source is not ForeignParentDeadline
                ? parent.Deadline.Source : new ForeignParentDeadline(parent)
        };
    }

    private PeerRequest Serialize<T>(IRpcCodec<T> codec, in T request, bool allowRetention = false,
        InterceptorBudget? interceptor = null)
    {
        var pool = RuntimeContext.Buffers;
        var writer = pool.Rent(node.Limits.MaxPayloadBytes);
        PeerPayload? owner = null;
        try
        {
            codec.Serialize(request, writer);
            if (allowRetention && PeerPayload.ShouldRetain(writer))
            {
                owner = new(pool, writer);
                return new([], false, owner, _probe != null, interceptor);
            }
            var bytes = GC.AllocateUninitializedArray<byte>(checked(PeerRequest.Prefix + writer.WrittenCount));
            bytes.AsSpan(0, PeerRequest.Prefix).Clear();
            writer.WrittenSpan.CopyTo(bytes.AsSpan(PeerRequest.Prefix));
            return new(bytes, Probe: _probe != null, Interceptor: interceptor);
        }
        finally { if (owner == null) pool.Return(writer); }
    }

    public ValueTask<TResponse> InvokeUnaryAsync<TRequest, TResponse>(RpcMethodDescriptor method, in TRequest request,
        IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec, SharpLinkMetadata? metadata,
        CancellationToken cancellationToken = default, SharpLinkParentDeadline parentDeadline = default)
        => ScalarAsync(method, Budget(method, parentDeadline), request, requestCodec, responseCodec, default(RpcNoClientStreams),
            metadata ?? options?.Metadata, cancellationToken);

    public ValueTask<TResponse> InvokeChildUnaryAsync<TRequest, TResponse>(RpcMethodDescriptor method, in TRequest request,
        IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec, in SharpLinkCallContextValue parent,
        SharpLinkMetadata? metadata = null, CancellationToken cancellationToken = default)
        => InvokeUnaryAsync(method, request, requestCodec, responseCodec, metadata, cancellationToken, parent.ParentDeadline);

    public ValueTask<TResponse> InvokeClientStreamingAsync<TRequest, TResponse, TStreams>(RpcMethodDescriptor method,
        in TRequest request, IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec, in TStreams streams,
        SharpLinkMetadata? metadata, CancellationToken cancellationToken = default, SharpLinkParentDeadline parentDeadline = default)
        where TStreams : struct, IRpcClientStreamWriter
        => ScalarAsync(method, Budget(method, parentDeadline), request, requestCodec, responseCodec, streams,
            metadata ?? options?.Metadata, cancellationToken);

    public ValueTask InvokeOneWayAsync<TRequest, TStreams>(RpcMethodDescriptor method, in TRequest request,
        IRpcCodec<TRequest> requestCodec, in TStreams streams, SharpLinkMetadata? metadata,
        CancellationToken cancellationToken = default, SharpLinkParentDeadline parentDeadline = default)
        where TStreams : struct, IRpcClientStreamWriter
        => RpcGeneratedUnaryInterceptors.WriteCompletionAsync(ScalarAsync<TRequest, SharpLinkNoResponse, TStreams>(
            method, Budget(method, parentDeadline), request, requestCodec, null, streams, metadata ?? options?.Metadata, cancellationToken));

    private async ValueTask NotifyAsync(RpcMethodDescriptor method, RpcDeadline deadline, PeerRequest request,
        IRpcClientStreamWriter streams, SharpLinkMetadata? metadata, CancellationToken token, NodeTelemetry.Scope? trace)
    {
        await PeerSession.InvokeAsync<SharpLinkNoResponse>(this, method, deadline, request, null,
            PinUpload(streams), metadata, token, trace).ConfigureAwait(false);
    }

    private ValueTask<T> InvokeAsync<T>(RpcMethodDescriptor method, RpcDeadline deadline, PeerRequest request,
        IRpcCodec<T> codec, IRpcClientStreamWriter? streams, SharpLinkMetadata? metadata, CancellationToken token, NodeTelemetry.Scope? trace)
        => PeerSession.InvokeAsync(this, method, deadline, request, codec, PinUpload(streams), metadata, token, trace,
            method.IsIdempotent && method.Kind == RpcMethodKind.Unary ? node.Limits.MaxIdempotentAttempts : 1);

    public IAsyncEnumerable<TResponse> InvokeServerStreamingAsync<TRequest, TResponse>(RpcMethodDescriptor method,
        in TRequest request, IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec,
        SharpLinkMetadata? metadata, CancellationToken cancellationToken = default, SharpLinkParentDeadline parentDeadline = default)
        => CreateOutput(method, Budget(method, parentDeadline), request, requestCodec, responseCodec, default(RpcNoClientStreams),
            metadata ?? options?.Metadata, cancellationToken);

    public IAsyncEnumerable<TResponse> InvokeDuplexStreamingAsync<TRequest, TResponse, TStreams>(RpcMethodDescriptor method,
        in TRequest request, IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec, in TStreams streams,
        SharpLinkMetadata? metadata, CancellationToken cancellationToken = default, SharpLinkParentDeadline parentDeadline = default)
        where TStreams : struct, IRpcClientStreamWriter
        => CreateOutput(method, Budget(method, parentDeadline), request, requestCodec, responseCodec, streams,
            metadata ?? options?.Metadata, cancellationToken);

    private IAsyncEnumerable<TResponse> CreateOutput<TRequest, TResponse, TStreams>(RpcMethodDescriptor method,
        RpcDeadline deadline, TRequest request, IRpcCodec<TRequest> codec, IRpcCodec<TResponse> response, TStreams streams,
        SharpLinkMetadata? metadata, CancellationToken token) where TStreams : struct, IRpcClientStreamWriter
        => new PeerOutput<TResponse>(owner => OutputAsync(method, deadline, request, codec, response, streams, metadata, owner, token));

    private async IAsyncEnumerable<T> StreamAsync<T>(RpcMethodDescriptor method, RpcDeadline deadline, PeerRequest request,
        IRpcCodec<T> codec, IRpcClientStreamWriter? streams, SharpLinkMetadata? metadata, NodeTelemetry.Scope? trace, IOutputLifetime owner,
        [EnumeratorCancellation] CancellationToken token)
    {
        IAsyncEnumerable<T> output;
        try
        {
            output = await OpenOutputAsync(method, deadline, request, codec, streams, metadata,
                trace, owner, token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // A wrapper can replace this failure before an attempt exists.
            trace?.Failure?.NextFailed(error);
            throw;
        }
        await foreach (var item in output.ConfigureAwait(false)) yield return item;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<IAsyncEnumerable<T>> OpenOutputAsync<T>(RpcMethodDescriptor method, RpcDeadline deadline,
        PeerRequest request, IRpcCodec<T> codec, IRpcClientStreamWriter? streams, SharpLinkMetadata? metadata,
        NodeTelemetry.Scope? trace, IOutputLifetime owner, CancellationToken token)
    {
        trace?.Failure?.Stage(RpcFailureStage.Prepare);
        var routes = await ChooseAsync(method.MethodId, ref deadline, token).ConfigureAwait(false);
        trace?.Select(routes.Session.TransportRole);
        return routes.Session.StreamAsync(routes, method, request, metadata, PinUpload(streams), codec, deadline, owner, trace, token);
    }
}
