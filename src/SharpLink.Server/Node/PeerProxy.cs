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
            throw new SharpLinkException(SharpLinkErrorCode.AuthorizationDenied, "The method is outside the permitted view.");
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
            try { return (call, _writer.Send(new(PeerOp.Request, _origin, id, payload), call.Token, deadline)); }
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

    private Exception Classify(Exception error, PeerCall call, Task flush, RpcMethodDescriptor method, CancellationToken token)
    {
        if (error is OperationCanceledException && !token.IsCancellationRequested)
        {
            if (call.Result.Task.Exception?.InnerException is { } failure) error = failure;
            else if (call.TimedOut) error = Deadline();
            else if (_closed.IsCancellationRequested) error = new RpcDeliveryException(!flush.IsCanceled, error);
        }
        if (error is SharpLinkException { Code: SharpLinkErrorCode.RouteRetired }) Forget(method.ContractId);
        return error;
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
        Exception? failure = null;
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
        catch (Exception error)
        {
            failure = Classify(error, call, flush, method, token);
            if (ReferenceEquals(error, failure)) throw;
            throw failure;
        }
        finally { attempt?.Complete(failure); _ = FinishAsync(call, flush, producer, completed); }
    }

    internal async IAsyncEnumerable<T> StreamAsync<T>(BoundRoutes routes, RpcMethodDescriptor method,
        byte[] request, SharpLinkMetadata? metadata, IRpcClientStreamWriter? streams, IRpcCodec<T> codec,
        RpcDeadline deadline, IOutputLifetime owner, [EnumeratorCancellation] CancellationToken token)
    {
        var attempt = NodeTelemetry.Begin(false, method, TransportRole, attempt: true);
        PeerCall call;
        Task flush;
        try { (call, flush) = OpenCall(routes, method, request, metadata, deadline, token); }
        catch (Exception error) { attempt?.Complete(error); throw; }
        attempt?.Submitted();
        var producer = Task.CompletedTask;
        bool completed = false;
        Exception? failure = null;
        try
        {
            using var watch = owner.Observe(call.Token,
                () => Classify(new OperationCanceledException(call.Token), call, flush, method, token));
            await using var reader = call.ReadStream(0, codec, method.ResponseNullable, token).GetAsyncEnumerator(token);
            var started = false;
            while (true)
            {
                try
                {
                    if (!started)
                    {
                        await flush.WaitAsync(call.Token).ConfigureAwait(false);
                        producer = UploadAsync(call, streams);
                        started = true;
                    }
                    if (!await reader.MoveNextAsync().ConfigureAwait(false))
                    {
                        var result = await call.AwaitResultAsync().ConfigureAwait(false);
                        completed = true;
                        _ = PeerFrame.ReadResult(result, out var trailers);
                        metadata?.Observation?.RecordTrailers(trailers);
                        break;
                    }
                }
                catch (Exception error)
                {
                    failure = Classify(error, call, flush, method, token);
                    if (ReferenceEquals(error, failure)) throw;
                    throw failure;
                }
                yield return reader.Current;
            }
        }
        finally
        {
            failure ??= owner.Failure;
            attempt?.Complete(failure, abandoned: failure == null && !completed);
            _ = FinishAsync(call, flush, producer, completed);
        }
    }
}

internal sealed partial class PeerChannel(SharpLinkNode node, Func<PeerSession[]> snapshot, ContractView contract,
    RpcProxyOptions? options) : IRpcContractChannel
{
    private SharpLinkNode Node => node;
    private ModuleAssets? _module;
    private RpcTarget? _target;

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

    internal static RpcProxy<T> Create<T>(SharpLinkNode node, Func<PeerSession[]> snapshot, RpcProxyOptions? options, RpcTarget? target = null)
        where T : IService
    {
        if (options is { AutoPrepareNewConnections: true, BalancePreparedEndpoints: false } or
            { RequireExplicitPreparation: true, WaitForReconnect: true })
            throw new ArgumentException("Incompatible proxy preparation options.", nameof(options));
        var (contract, provider) = node.ResolveContract(typeof(T), out var assets);
        try
        {
            var channel = new PeerChannel(node, snapshot, new(contract.ContractId, default, contract.Methods), options)
            {
                _module = assets,
                _target = target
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
        if (!Qualifies(prepared)) throw PeerSession.Unavailable();
        Volatile.Write(ref _routes, prepared);
        if (options?.AutoPrepareNewConnections == true && Interlocked.Exchange(ref _watching, 1) == 0)
        {
            node.Watch(this);
            if (snapshot().Any(peer => !eligible.Contains(peer))) Refresh();
        }

        async Task<BoundRoutes> PrepareOne(PeerSession session) => await session.Bind(contract).ConfigureAwait(false);
    }

    private async ValueTask<BoundRoutes> ChooseAsync(RpcDeadline deadline, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var current = snapshot();
            var ready = Volatile.Read(ref _routes).Where(x => !x.Retired && current.Contains(x.Session)).ToArray();
            if (Qualifies(ready))
            {
                if (options is { BalancePreparedEndpoints: false }) return ready[0];
                return ready[(uint)Interlocked.Increment(ref _cursor) % (uint)ready.Length];
            }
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

    private async IAsyncEnumerable<T> StreamAsync<T>(RpcMethodDescriptor method, RpcDeadline deadline, byte[] request,
        IRpcCodec<T> codec, IRpcClientStreamWriter? streams, SharpLinkMetadata? metadata, NodeTelemetry.Scope? trace, IOutputLifetime owner,
        [EnumeratorCancellation] CancellationToken token)
    {
        var routes = await ChooseAsync(deadline, token).ConfigureAwait(false);
        trace?.Select(routes.Session.TransportRole);
        await foreach (var item in routes.Session.StreamAsync(routes, method, request, metadata, PinUpload(streams), codec, deadline, owner, token)
            .ConfigureAwait(false)) yield return item;
    }
}
