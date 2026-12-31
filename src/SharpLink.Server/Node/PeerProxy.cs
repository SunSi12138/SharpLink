using System.Runtime.CompilerServices;

namespace SharpLink;

/// <summary>A transport failure with the known delivery state of the attempt.</summary>
public sealed class RpcDeliveryException : SharpLinkException
{
    internal RpcDeliveryException(bool unknown, Exception? cause = null)
        : base(SharpLinkErrorCode.Unavailable, unknown ? "The peer may have executed this request." :
            "The request did not reach the transport.", cause) => OutcomeUnknown = unknown;

    /// <summary>True when a partial write or missing response prevents determining remote execution.</summary>
    public bool OutcomeUnknown { get; }
}

/// <summary>Provides active sessions and identity based targets on one node.</summary>
public sealed class PeerDirectory
{
    private readonly SharpLinkNode _node;
    internal PeerDirectory(SharpLinkNode node) => _node = node;
    /// <summary>Gets an instantaneous snapshot of eligible sessions.</summary>
    public IReadOnlyList<PeerSession> Sessions => _node.Snapshot();
    /// <summary>Creates a logical target restricted to the exact subject and tenant.</summary>
    public PeerEndpoint GetEndpoint(string peerId, string? tenantId = null, string? requiredScope = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(peerId);
        return new(_node, peerId, tenantId, requiredScope);
    }
}

/// <summary>Selects among eligible sessions of an authenticated peer.</summary>
public sealed partial class PeerEndpoint : IPeerEndpoint
{
    private readonly SharpLinkNode _node;
    internal PeerEndpoint(SharpLinkNode node, string peerId, string? tenantId, string? requiredScope)
        => (_node, PeerId, TenantId, RequiredScope) = (node, peerId, tenantId, requiredScope);
    /// <summary>Gets the authenticated remote subject.</summary>
    public string PeerId { get; }
    /// <summary>Gets the exact required tenant.</summary>
    public string? TenantId { get; }
    /// <summary>Gets the scope required for selection.</summary>
    public string? RequiredScope { get; }
    internal PeerSession[] Snapshot() => _node.Snapshot().Where(s => s.PeerId == PeerId &&
        s.Authentication?.TenantId == TenantId && (RequiredScope == null || s.Authentication?.HasScope(RequiredScope) == true)).ToArray();

    /// <summary>Selects an eligible session if available.</summary>
    public bool TryGetSession(out IPeerSession? session)
    {
        session = Snapshot().FirstOrDefault();
        return session != null;
    }

    /// <summary>Creates the default generated proxy without sending a request.</summary>
    public T GetProxy<T>() where T : IService => CreateProxy<T>().Service;
    /// <summary>Creates a generated proxy and a handle for explicit preparation.</summary>
    public RpcProxy<T> CreateProxy<T>(RpcProxyOptions? options = null) where T : IService
        => PeerChannel.Create<T>(_node, Snapshot, options);
    /// <summary>Creates a channel bound to the supplied schema owner and method signatures.</summary>
    public IRpcContractChannel CreateSchemaChannel(SharpLinkSchemaEntry entry, IReadOnlyList<SharpLinkGeneratedMethodDescriptor> methods)
        => new PeerChannel(_node, Snapshot, new(entry.ContractId, entry.AssemblyHash, methods.ToArray()), null);
}

public sealed partial class PeerSession
{
    private PeerSession[] Snapshot() => IsActive ? [this] : [];
    /// <summary>Creates the default generated proxy without sending a request.</summary>
    public T GetProxy<T>() where T : IService => CreateProxy<T>().Service;
    /// <summary>Creates a generated proxy and a handle for explicit preparation.</summary>
    public RpcProxy<T> CreateProxy<T>(RpcProxyOptions? options = null) where T : IService
    {
        if (options is { WaitForReconnect: true } or { BalancePreparedEndpoints: true } or { AutoPrepareNewConnections: true })
            throw new ArgumentException("A fixed session does not accept pool or reconnect options.", nameof(options));
        return PeerChannel.Create<T>(_node, Snapshot, options);
    }

    /// <summary>Creates a channel bound to the supplied schema owner and method signatures.</summary>
    public IRpcContractChannel CreateSchemaChannel(SharpLinkSchemaEntry entry, IReadOnlyList<SharpLinkGeneratedMethodDescriptor> methods)
        => new PeerChannel(_node, Snapshot, new(entry.ContractId, entry.AssemblyHash, methods.ToArray()), null);

    private (PeerCall Call, Task Flush) OpenCall(BoundRoutes routes, RpcMethodDescriptor method, byte[] request,
        SharpLinkMetadata? metadata, RpcDeadline deadline, CancellationToken token)
    {
        var policy = CapturePolicy(false);
        var encoded = EncodeBusiness(request, false, policy, token);
        var remaining = deadline.GetRemaining(_node.Clock);
        if (remaining == TimeSpan.Zero) throw Deadline();
        if (!routes.Routes.TryGetValue(method.MethodId, out var route))
            throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "The method is outside the prepared contract.");
        var payload = PeerFrame.Encode(w =>
        {
            w.Write(route);
            w.Write(remaining.Ticks);
            PeerFrame.WriteMetadata(w, metadata);
            w.Write(encoded.Span);
        });
        lock (_send)
        {
            token.ThrowIfCancellationRequested();
            EnsureBusinessAllowed(method.ContractId);
            if (!IsActive || routes.Retired || _sent == long.MaxValue) throw Unavailable();
            if (_outgoing.Count >= _node.Limits.MaxCalls)
                throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "Pending call capacity exhausted.");
            var id = ++_sent;
            var call = new PeerCall(this, _origin, id, method, remaining, token, policy);
            _outgoing[id] = call;
            try { return (call, _writer.Send(new(PeerOp.Request, _origin, id, payload), call.Token)); }
            catch { _outgoing.TryRemove(id, out _); call.Finish(); throw; }
        }
    }

    private async Task UploadAsync(PeerCall call, IRpcClientStreamWriter? streams)
    {
        if (streams == null) return;
        try
        {
            using var tail = _node.HoldProducer();
            await streams.WriteAsync(call, call.Id, call.Token).ConfigureAwait(false);
        }
        catch (Exception error) { call.Fail(error); throw; }
    }

    private async Task FinishAsync(PeerCall call, Task flush, Task producer, bool completed)
    {
        call.Cancel();
        if (!completed)
        {
            // The control lane can overtake data. Withdraw unsent work, or
            // wait for the submitted request before enqueuing its cancellation.
            try { await flush.ConfigureAwait(false); }
            catch (Exception) { /* A failed or withdrawn write needs no Cancel. */ }
            if (flush.IsCompletedSuccessfully && !_closed.IsCancellationRequested)
                ControlSend(new(PeerOp.Cancel, _origin, call.Id, []));
        }
        try { await producer.ConfigureAwait(false); }
        catch (Exception) { /* The logical completion already selected its result. */ }
        _outgoing.TryRemove(call.Id, out _);
        call.Finish();
    }

    internal async ValueTask<ReadOnlyMemory<byte>> InvokeAsync(BoundRoutes routes, RpcMethodDescriptor method,
        byte[] request, SharpLinkMetadata? metadata, IRpcClientStreamWriter? streams, RpcDeadline deadline, CancellationToken token)
    {
        var attempt = NodeTelemetry.Begin(false, method, TransportRole, attempt: true);
        PeerCall call;
        Task flush;
        try { (call, flush) = OpenCall(routes, method, request, metadata, deadline, token); }
        catch (Exception error) { attempt?.Complete(error); throw; }
        attempt?.Submitted();
        var producer = Task.CompletedTask;
        bool completed = false;
        try
        {
            await flush.WaitAsync(call.Token).ConfigureAwait(false);
            producer = UploadAsync(call, streams);
            if (method.Kind == RpcMethodKind.OneWay)
            {
                await producer.WaitAsync(call.Token).ConfigureAwait(false);
                completed = true;
                return default;
            }
            var bytes = await call.AwaitResultAsync().ConfigureAwait(false);
            completed = true;
            var response = PeerFrame.ReadResult(bytes, out var headers);
            metadata?.Observation?.RecordHeaders(headers);
            return DecodeBusiness(response, CancellationToken.None);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && call.TimedOut) { throw Deadline(); }
        catch (OperationCanceledException error) when (_closed.IsCancellationRequested && !token.IsCancellationRequested)
        { throw new RpcDeliveryException(!flush.IsCanceled, error); }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.RouteRetired)
        {
            Forget(method.ContractId);
            throw;
        }
        finally { attempt?.Complete(abandoned: !completed); _ = FinishAsync(call, flush, producer, completed); }
    }

    internal async IAsyncEnumerable<T> StreamAsync<T>(BoundRoutes routes, RpcMethodDescriptor method,
        byte[] request, SharpLinkMetadata? metadata, IRpcClientStreamWriter? streams, IRpcCodec<T> codec,
        RpcDeadline deadline, [EnumeratorCancellation] CancellationToken token)
    {
        var attempt = NodeTelemetry.Begin(false, method, TransportRole, attempt: true);
        PeerCall call;
        Task flush;
        try { (call, flush) = OpenCall(routes, method, request, metadata, deadline, token); }
        catch (Exception error) { attempt?.Complete(error); throw; }
        attempt?.Submitted();
        var producer = Task.CompletedTask;
        bool completed = false;
        try
        {
            await flush.WaitAsync(call.Token).ConfigureAwait(false);
            producer = UploadAsync(call, streams);
            await foreach (var item in call.ReadStream(0, codec, method.ResponseNullable, token).ConfigureAwait(false))
                yield return item;
            var result = await call.Result.Task.WaitAsync(call.Token).ConfigureAwait(false);
            completed = true;
            _ = PeerFrame.ReadResult(result, out var trailers);
            metadata?.Observation?.RecordTrailers(trailers);
        }
        finally { attempt?.Complete(abandoned: !completed); _ = FinishAsync(call, flush, producer, completed); }
    }
}

internal sealed partial class PeerChannel(SharpLinkNode node, Func<PeerSession[]> snapshot, ContractView contract,
    RpcProxyOptions? options) : IRpcContractChannel
{
    private SharpLinkNode Node => node;
    private ModuleAssets? _module;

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
    /// <summary>Gets the runtime shared by every endpoint and direction.</summary>
    public IRpcRuntimeContext RuntimeContext => node.RuntimeContext;

    internal static RpcProxy<T> Create<T>(SharpLinkNode node, Func<PeerSession[]> snapshot, RpcProxyOptions? options)
        where T : IService
    {
        var (contract, provider) = node.ResolveContract(typeof(T), out var assets);
        try
        {
            var channel = new PeerChannel(node, snapshot, new(contract.ContractId, default, contract.Methods), options)
            {
                _module = assets
            };
            return new((T)contract.ProxyFactory(channel, provider), channel);
        }
        finally { assets?.Release(); }
    }

    public async ValueTask PrepareAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        cancellationToken.ThrowIfCancellationRequested();
        using var module = node.PinModule(_module);
        var eligible = snapshot();
        if (eligible.Length == 0) throw PeerSession.Unavailable();
        var pending = eligible.Select(peer => PrepareOne(peer)).ToArray();
        try { await Task.WhenAll(pending).WaitAsync(timeout, node.Clock, cancellationToken).ConfigureAwait(false); }
        catch (TimeoutException) { throw PeerSession.Deadline(); }
        catch (Exception) when (!cancellationToken.IsCancellationRequested && pending.Any(task => task.IsCompletedSuccessfully)) { }
        cancellationToken.ThrowIfCancellationRequested();
        var current = snapshot();
        var prepared = pending.Where(t => t.IsCompletedSuccessfully).Select(t => t.Result)
            .Where(r => !r.Retired && current.Contains(r.Session)).ToArray();
        if (prepared.Length == 0) throw PeerSession.Unavailable();
        Volatile.Write(ref _routes, prepared);

        async Task<BoundRoutes> PrepareOne(PeerSession session) => await session.Bind(contract).ConfigureAwait(false);
    }

    private async ValueTask<BoundRoutes> ChooseAsync(RpcDeadline deadline, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var current = snapshot();
            var ready = Volatile.Read(ref _routes).Where(x => !x.Retired && current.Contains(x.Session)).ToArray();
            if (ready.Length != 0) return ready[(uint)Interlocked.Increment(ref _cursor) % (uint)ready.Length];
            if (current.Length == 0 && options?.WaitForReconnect != true) throw PeerSession.Unavailable();
            if (options?.RequireExplicitPreparation == true)
                throw new SharpLinkException(SharpLinkErrorCode.NotPrepared, "Prepare this proxy before calling it.");
            var remaining = deadline.GetRemaining(node.Clock);
            if (remaining <= TimeSpan.Zero) throw PeerSession.Deadline();
            if (current.Length == 0) await Task.Delay(TimeSpan.FromMilliseconds(10), node.Clock, token).ConfigureAwait(false);
            else await PrepareAsync(remaining, token).ConfigureAwait(false);
        }
    }

    private RpcDeadline Budget(RpcMethodDescriptor method, SharpLinkParentDeadline parent)
    {
        if (method.ContractId != contract.Id) throw new ArgumentException("Wrong contract.", nameof(method));
        var budget = node.Limits.CallTimeout;
        if (method.MethodTimeout is { } timeout && timeout > TimeSpan.Zero && timeout < budget) budget = timeout;
        if (parent.Clock != null)
        {
            var remaining = parent.Deadline.GetRemaining(parent.Clock);
            if (remaining < budget) budget = remaining;
        }
        if (budget <= TimeSpan.Zero) throw PeerSession.Deadline();
        return RpcDeadline.Create(budget, node.Clock);
    }

    private byte[] Serialize<T>(IRpcCodec<T> codec, in T request)
    {
        var pool = RuntimeContext.Buffers;
        var writer = pool.Rent(node.Limits.MaxPayloadBytes);
        try { codec.Serialize(request, writer); return writer.WrittenMemory.ToArray(); }
        finally { pool.Return(writer); }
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

    private async ValueTask NotifyAsync(RpcMethodDescriptor method, RpcDeadline deadline, byte[] request,
        IRpcClientStreamWriter streams, SharpLinkMetadata? metadata, CancellationToken token, NodeTelemetry.Scope? trace)
    {
        var routes = await ChooseAsync(deadline, token).ConfigureAwait(false);
        trace?.Select(routes.Session.TransportRole);
        await routes.Session.InvokeAsync(routes, method, request, metadata, PinUpload(streams), deadline, token).ConfigureAwait(false);
    }

    private async ValueTask<T> InvokeAsync<T>(RpcMethodDescriptor method, RpcDeadline deadline, byte[] request,
        IRpcCodec<T> codec, IRpcClientStreamWriter? streams, SharpLinkMetadata? metadata, CancellationToken token, NodeTelemetry.Scope? trace)
    {
        for (int attempt = 1; ; ++attempt)
        {
            var routes = await ChooseAsync(deadline, token).ConfigureAwait(false);
            trace?.Select(routes.Session.TransportRole);
            try
            {
                var response = await routes.Session.InvokeAsync(routes, method, request, metadata, PinUpload(streams), deadline, token)
                    .ConfigureAwait(false);
                if (!method.HasResponsePayload) return default!;
                var result = codec.Deserialize(new ReadOnlySequence<byte>(response));
                if (result == null && !method.ResponseNullable)
                    throw new SharpLinkException(SharpLinkErrorCode.DataLoss, "Unexpected null response.");
                return result!;
            }
            catch (SharpLinkException e) when (method.IsIdempotent && method.Kind == RpcMethodKind.Unary &&
                attempt < node.Limits.MaxIdempotentAttempts && e.Code is SharpLinkErrorCode.ResourceExhausted or SharpLinkErrorCode.Unavailable)
            {
                var delay = TimeSpan.FromMilliseconds(10 * attempt);
                if (deadline.WouldExpireBeforeOrAt(delay, node.Clock)) throw PeerSession.Deadline();
                await Task.Delay(delay, node.Clock, token).ConfigureAwait(false);
            }
        }
    }

    public IAsyncEnumerable<TResponse> InvokeServerStreamingAsync<TRequest, TResponse>(RpcMethodDescriptor method,
        in TRequest request, IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec,
        SharpLinkMetadata? metadata, CancellationToken cancellationToken = default, SharpLinkParentDeadline parentDeadline = default)
        => OutputAsync(method, Budget(method, parentDeadline), request, requestCodec, responseCodec, default(RpcNoClientStreams),
            metadata ?? options?.Metadata, cancellationToken);

    public IAsyncEnumerable<TResponse> InvokeDuplexStreamingAsync<TRequest, TResponse, TStreams>(RpcMethodDescriptor method,
        in TRequest request, IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec, in TStreams streams,
        SharpLinkMetadata? metadata, CancellationToken cancellationToken = default, SharpLinkParentDeadline parentDeadline = default)
        where TStreams : struct, IRpcClientStreamWriter
        => OutputAsync(method, Budget(method, parentDeadline), request, requestCodec, responseCodec, streams,
            metadata ?? options?.Metadata, cancellationToken);

    private async IAsyncEnumerable<T> StreamAsync<T>(RpcMethodDescriptor method, RpcDeadline deadline, byte[] request,
        IRpcCodec<T> codec, IRpcClientStreamWriter? streams, SharpLinkMetadata? metadata, NodeTelemetry.Scope? trace, [EnumeratorCancellation] CancellationToken token)
    {
        var routes = await ChooseAsync(deadline, token).ConfigureAwait(false);
        trace?.Select(routes.Session.TransportRole);
        await foreach (var item in routes.Session.StreamAsync(routes, method, request, metadata, PinUpload(streams), codec, deadline, token)
            .ConfigureAwait(false)) yield return item;
    }
}
