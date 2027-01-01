using System.Runtime.CompilerServices;
using System.Buffers.Binary;

namespace SharpLink;

/// <summary>A transport failure with the known delivery state of the attempt.</summary>
public sealed class RpcDeliveryException : SharpLinkException
{
    internal RpcDeliveryException(bool unknown, Exception? cause = null)
        : base(SharpLinkErrorCode.Unavailable, unknown ? "The peer may have executed this request." :
            "The peer did not accept this request.", cause) => OutcomeUnknown = unknown;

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
    internal PeerSession[] Snapshot()
    {
        // The node returns a fresh array. Compact it in place without
        // caching a previous decision about tenant, scope or direction.
        var sessions = _node.Snapshot();
        int eligible = 0;
        foreach (var session in sessions)
            if (session.CanInvoke && session.PeerId == PeerId && session.Authentication?.TenantId == TenantId &&
                (RequiredScope == null || session.Authentication?.HasScope(RequiredScope) == true))
                sessions[eligible++] = session;
        return eligible == sessions.Length ? sessions : sessions[..eligible];
    }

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
    /// <summary>Creates a proxy whose bindings use the requested generation selection on every eligible session.</summary>
    public RpcProxy<T> CreateRoutedProxy<T>(RpcGenerationSelection selection, RpcProxyOptions? options = null) where T : IService
    {
        ArgumentNullException.ThrowIfNull(selection);
        return PeerChannel.Create<T>(_node, Snapshot, options, selection: selection);
    }
    /// <summary>Creates a channel bound to the supplied schema owner and method signatures.</summary>
    public IRpcContractChannel CreateSchemaChannel(SharpLinkSchemaEntry entry, IReadOnlyList<SharpLinkGeneratedMethodDescriptor> methods)
        => new PeerChannel(_node, Snapshot, new(entry.ContractId, entry.AssemblyHash, methods.ToArray()), null);
}

// The immutable business bytes are serialized once. Only the first attempt
// may use the reserved header, so a retry never mutates an in-flight frame.
internal readonly record struct PeerRequest(byte[] Buffer, bool OwnsPrefix = true, PeerPayload? Tail = null, bool Probe = false)
{
    internal const int Prefix = 18;
    // Request-only bit in the little-endian metadata count. Admission
    // still requires the publisher's opt-in and the caller's scope.
    internal const ushort ProbeFlag = 0x8000;
    internal ReadOnlyMemory<byte> Body => Tail?.Bytes ?? Buffer.AsMemory(Prefix);
}

internal readonly record struct RouteSelection(BoundRoutes Binding, RpcTarget? Target, BoundRoutes[] Cohort)
{
    internal PeerSession Session => Binding.Session;
    internal bool CanSubmit => TrySubmit(null);
    internal bool TrySubmit(IRequestSubmission? submission) => !Binding.Retired && Session.IsActive &&
        (Target == null ? submission?.TrySubmit() != false : Target.CanSubmit(Cohort, Session, submission));
}

public sealed partial class PeerSession
{
    private PeerSession[] Snapshot() => IsActive ? [this] : [];
    /// <summary>Creates the default generated proxy without sending a request.</summary>
    public T GetProxy<T>() where T : IService => CreateProxy<T>().Service;
    /// <summary>Creates a generated proxy and a handle for explicit preparation.</summary>
    public RpcProxy<T> CreateProxy<T>(RpcProxyOptions? options = null) where T : IService
        => CreateProxyCore<T>(null, options);

    /// <summary>Creates a proxy whose bindings use the requested generation selection on this session only.</summary>
    public RpcProxy<T> CreateRoutedProxy<T>(RpcGenerationSelection selection, RpcProxyOptions? options = null) where T : IService
    {
        ArgumentNullException.ThrowIfNull(selection);
        return CreateProxyCore<T>(selection, options);
    }

    private RpcProxy<T> CreateProxyCore<T>(RpcGenerationSelection? selection, RpcProxyOptions? options) where T : IService
    {
        if (options is { WaitForReconnect: true } or { BalancePreparedEndpoints: true } or { AutoPrepareNewConnections: true })
            throw new ArgumentException("A fixed session does not accept pool or reconnect options.", nameof(options));
        return PeerChannel.Create<T>(_node, Snapshot, options, selection: selection);
    }

    /// <summary>Creates a channel bound to the supplied schema owner and method signatures.</summary>
    public IRpcContractChannel CreateSchemaChannel(SharpLinkSchemaEntry entry, IReadOnlyList<SharpLinkGeneratedMethodDescriptor> methods)
        => new PeerChannel(_node, Snapshot, new(entry.ContractId, entry.AssemblyHash, methods.ToArray()), null);

    private PeerCall OpenCall(RouteSelection routes, RpcMethodDescriptor method, PeerRequest request,
        SharpLinkMetadata? metadata, RpcDeadline deadline, CancellationToken token, int? outputWidth = null)
    {
        if (!routes.Binding.Routes.TryGetValue(method.MethodId, out var route))
            throw new SharpLinkException(SharpLinkErrorCode.AuthorizationDenied, "The method is outside the permitted view.");
        var policy = CapturePolicy(false);
        var body = request.Body;
        var encoded = MayCompress(body.Length, policy)
            ? EncodeRequest(body, policy, deadline, token)
            : EncodeBusiness(body, false, policy, token);
        var remaining = deadline.GetRemaining(_node.Clock);
        if (remaining == TimeSpan.Zero) throw Deadline();
        byte[] payload;
        PeerPayload? tail = null;
        if (metadata is not { Count: > 0 })
        {
            if (request.Tail != null && _compression == null)
            {
                payload = new byte[PeerRequest.Prefix];
                tail = request.Tail;
            }
            else if (request.OwnsPrefix && _compression == null) payload = request.Buffer;
            else
            {
                payload = GC.AllocateUninitializedArray<byte>(checked(PeerRequest.Prefix + encoded.Length));
                encoded.Span.CopyTo(payload.AsSpan(PeerRequest.Prefix));
            }
            BinaryPrimitives.WriteUInt64LittleEndian(payload, route);
            // Write every prefix byte before the frame can reach the pipe.
            // The writer refreshes the ticks at submission.
            BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(8), remaining.Ticks);
            BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(16), 0);
        }
        else payload = EncodeWithMetadata(route, remaining, metadata, encoded);
        if (request.Probe) payload[PeerRequest.Prefix - 1] |= (byte)(PeerRequest.ProbeFlag >> 8);
        token.ThrowIfCancellationRequested();
        // Reserve physical capacity, but leave the wire identity unassigned
        // until the writer has checked the final route, deadline and cancellation.
        var call = new PeerCall(this, _origin, 0, method, remaining, token, policy);
        var reserved = Interlocked.Increment(ref _pendingCalls);
        try
        {
            token.ThrowIfCancellationRequested();
            EnsureBusinessAllowed(method.ContractId);
            if (!IsActive || routes.Binding.Retired) throw Unavailable();
            if (call.TimedOut) throw Deadline();
            if (reserved > _node.Limits.MaxCalls)
                throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "Pending call capacity exhausted.");
            if (outputWidth is int width) call.PrepareOutput(width);
            if (method.HasClientStreams) call.ProducerLease = _node.HoldProducer();
            _writer.SendRequest(new(PeerOp.Request, _origin, 0, payload, tail), call.Token, deadline, routes, call, call.Result);
            return call;
        }
        catch
        {
            Interlocked.Decrement(ref _pendingCalls);
            call.Finish();
            throw;
        }
    }

    // This is the single request lane's submission point. The reader uses
    // the same lock when accepting GoAway. Never publish a pending ID that
    // was withdrawn or rejected before taking a transport turn.
    internal bool TrySubmit(RouteSelection selection, IRequestSubmission? submission, ref PeerFrame frame)
    {
        lock (_send)
        {
            if (_sent == long.MaxValue)
            {
                _ = DrainAsync();
                return false;
            }
            if (!selection.TrySubmit(submission)) return false;
            if (submission is PeerCall call)
            {
                var id = ++_sent;
                call.AssignId(id);
                _outgoing[id] = call;
                frame = frame with { Id = id };
            }
            return true;
        }
    }

    private static byte[] EncodeWithMetadata(ulong route, TimeSpan remaining, SharpLinkMetadata metadata,
        ReadOnlyMemory<byte> encoded) => PeerFrame.Encode(w =>
    {
        w.Write(route);
        w.Write(remaining.Ticks);
        PeerFrame.WriteMetadata(w, metadata);
        w.Write(encoded.Span);
    });

    private async Task UploadAsync(PeerCall call, IRpcClientStreamWriter? streams)
    {
        if (streams == null) return;
        try { await streams.WriteAsync(call, call.Id, call.UploadToken).ConfigureAwait(false); }
        catch (Exception error) { call.FailUpload(error); throw; }
    }

    private async Task FinishAsync(PeerCall call, Task producer, bool completed, bool unary = false)
    {
        var flush = call.Result.RequestFlush;
        // A received and flushed scalar reply has no first credit or
        // producer left to join. Finish still cancels the call token.
        if (unary && completed && flush.IsCompletedSuccessfully)
        {
            call.Result.Task.Result.Owner?.Dispose();
            ReleaseCall(call);
            return;
        }
        call.Cancel();
        // A consumer can retire a stream before its trailer arrives. Settle
        // its waiter before releasing the result so a concurrent late frame
        // must either lose TrySetResult or transfer its reference here.
        if (!call.Result.Task.IsCompleted) call.Result.TrySetCanceled(call.Token);
        if (call.Result.Task.IsCompletedSuccessfully) call.Result.Task.Result.Owner?.Dispose();
        // A valid response can arrive while the request flush is still
        // pending. Retain the physical slot until its receipt settles even
        // though the logical result has already been delivered.
        if (!flush.IsCompletedSuccessfully)
        {
            try { await flush.ConfigureAwait(false); }
            catch (Exception) { /* A failed or withdrawn write needs no Cancel. */ }
        }
        // A cancelled request can leave its first credit unobserved
        // before the stream reader starts. Join its physical receipt too.
        if (!completed && call.FirstCredit is { IsCompletedSuccessfully: false } credit)
        {
            try { await credit.ConfigureAwait(false); }
            catch (Exception) { /* The logical call already terminated. */ }
        }
        if (!completed && flush.IsCompletedSuccessfully && !_closed.IsCancellationRequested)
            ControlSend(new(PeerOp.Cancel, _origin, call.Id, []));
        try { await producer.ConfigureAwait(false); }
        catch (Exception) { /* The logical completion already selected its result. */ }
        ReleaseCall(call);
    }

    private void ReleaseCall(PeerCall call)
    {
        call.Finish();
        if (call.Id != 0) _outgoing.TryRemove(call.Id, out _);
        Interlocked.Decrement(ref _pendingCalls);
    }

    private Exception Classify(Exception error, PeerCall call, BoundRoutes binding, CancellationToken token)
    {
        if (error is OperationCanceledException cancelled)
        {
            if (token.IsCancellationRequested && !call.TimedOut)
                return cancelled.CancellationToken == token ? cancelled : new OperationCanceledException(token);
            if (call.Result.Task.Exception?.InnerException is { } failure) error = failure;
            else if (call.TimedOut) error = Deadline();
            else if (_closed.IsCancellationRequested) error = call.Disconnected(error);
        }
        if (error is SharpLinkException { Code: SharpLinkErrorCode.RouteRetired }) RetireBinding(binding);
        return error;
    }

    private DecodedPayload DecodeReply(ReceivedReply reply, SharpLinkMetadata? metadata, CancellationToken token,
        ref bool retry)
    {
        // Receipt of a final response rules out replay even when the local
        // decoder fails. Expansion still runs under the attempt's deadline.
        var bytes = reply.Bytes;
        retry = retry && PeerFrame.IsAdmissionRefusal(bytes.Span);
        var response = PeerFrame.ReadResult(bytes, out _, metadata?.Observation);
        var decoded = DecodeBusiness(response, token);
        if (reply.Owner == null || decoded.Owner != null) return decoded;
        reply.Owner.Retain();
        return new(decoded.Bytes, reply.Owner);
    }

    private static T Deserialize<T>(RpcMethodDescriptor method, IRpcCodec<T>? codec, DecodedPayload decoded)
    {
        using (decoded)
        {
            if (!method.HasResponsePayload) return default!;
            var result = codec!.Deserialize(new ReadOnlySequence<byte>(decoded.Bytes));
            if (result == null && !method.ResponseNullable)
                throw new SharpLinkException(SharpLinkErrorCode.DataLoss, "Unexpected null response.");
            return result!;
        }
    }

    // Route selection, submission and result decoding share a single waiter.
    // The logical request survives retries, while the writer keeps a separate
    // reference for each accepted frame until its physical receipt settles.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal static async ValueTask<T> InvokeAsync<T>(PeerChannel channel, RpcMethodDescriptor method,
        RpcDeadline deadline, PeerRequest request, IRpcCodec<T>? codec, IRpcClientStreamWriter? streams,
        SharpLinkMetadata? metadata, CancellationToken token, NodeTelemetry.Scope? trace, int maxAttempts = 1)
    {
        using var payload = request.Tail;
        RouteSelection routes = default;
        bool pinned = false;
        RpcDeliveryException? uncertain = null;
        for (int number = 1; ; ++number)
        {
            try { if (!pinned) routes = await channel.ChooseAsync(method.MethodId, deadline, token).ConfigureAwait(false); }
            catch (SharpLinkException error) when (uncertain != null && error.Code == SharpLinkErrorCode.Unavailable)
            { throw uncertain; }
            var session = routes.Session;
            trace?.Select(session.TransportRole);
            bool retry = number < maxAttempts;
            var attempt = NodeTelemetry.Begin(false, method, session.TransportRole, attempt: true);
            PeerCall? call = null;
            var producer = Task.CompletedTask;
            bool completed = false;
            Exception? failure = null;
            DecodedPayload decoded = default;
            try
            {
                call = session.OpenCall(routes, method, request, metadata, deadline, token);
                if (method.Kind == RpcMethodKind.OneWay)
                {
                    await call.Result.RequestFlush.WaitAsync(call.Token).ConfigureAwait(false);
                    producer = session.UploadAsync(call, streams);
                    await producer.WaitAsync(call.WaitToken).ConfigureAwait(false);
                    completed = true;
                    return default!;
                }

                if (method.HasClientStreams)
                {
                    var flush = call.Result.RequestFlush;
                    // Do not start the producer after a response closed the upload.
                    if (!flush.IsCompleted && !call.Result.Task.IsCompleted)
                        await Task.WhenAny(flush, call.Result.Task).ConfigureAwait(false);
                    if (flush.IsCompletedSuccessfully && !call.Result.Task.IsCompleted)
                        producer = session.UploadAsync(call, streams);
                }
                var reply = await call.Result.Task.ConfigureAwait(false);
                completed = true;
                decoded = session.DecodeReply(reply, metadata, call.Token, ref retry);
            }
            catch (Exception error)
            {
                failure = call == null ? error : session.Classify(error, call, routes.Binding, token);
                // Only unsent callbacks can change sessions. A submitted
                // retry keeps its exact grant, including the retirement check.
                if (retry && call?.Submitted == true && (channel.IsFixed || session.TransportRole == PeerTransportRole.Listener))
                {
                    pinned = true;
                    if (failure is RpcDeliveryException) retry = false;
                }
                if (!retry || failure is not SharpLinkException
                    { Code: SharpLinkErrorCode.ResourceExhausted or SharpLinkErrorCode.Unavailable })
                {
                    if (!completed && uncertain != null && failure is SharpLinkException { Code: SharpLinkErrorCode.Unavailable })
                        throw uncertain;
                    if (ReferenceEquals(error, failure)) throw;
                    throw failure;
                }
                if (failure is RpcDeliveryException { OutcomeUnknown: true } lost) uncertain = lost;
            }
            finally
            {
                attempt?.Complete(failure, submitted: call?.Submitted == true);
                if (call != null) _ = session.FinishAsync(call, producer, completed,
                    unary: method.Kind == RpcMethodKind.Unary && !method.HasClientStreams);
            }

            // Deserialization runs after attempt cleanup and is never retried.
            if (failure == null) return Deserialize(method, codec, decoded);
            request = request with { OwnsPrefix = false };
            var delay = TimeSpan.FromMilliseconds(10 * number);
            if (deadline.WouldExpireBeforeOrAt(delay, session._node.Clock)) throw Deadline();
            await Task.Delay(delay, session._node.Clock, token).ConfigureAwait(false);
            if (deadline.IsExpired(session._node.Clock)) throw Deadline();
            if (pinned && !routes.CanSubmit) throw Unavailable();
        }
    }

    internal async IAsyncEnumerable<T> StreamAsync<T>(RouteSelection routes, RpcMethodDescriptor method,
        PeerRequest request, SharpLinkMetadata? metadata, IRpcClientStreamWriter? streams, IRpcCodec<T> codec,
        RpcDeadline deadline, IOutputLifetime owner, [EnumeratorCancellation] CancellationToken token)
    {
        var attempt = NodeTelemetry.Begin(false, method, TransportRole, attempt: true);
        PeerCall call;
        try
        {
            call = OpenCall(routes, method, request, metadata, deadline, token,
                PeerCall.ItemWidth(this, codec));
        }
        catch (Exception error) { attempt?.Complete(error); throw; }
        var producer = Task.CompletedTask;
        bool completed = false;
        Exception? failure = null;
        try
        {
            using var watch = owner.Observe(call.WaitToken,
                () => Classify(new OperationCanceledException(call.Token), call, routes.Binding, token));
            await using var reader = call.ReadStream(0, codec, method.ResponseNullable, token).GetAsyncEnumerator(token);
            var started = false;
            while (true)
            {
                try
                {
                    if (!started)
                    {
                        await call.Result.RequestFlush.WaitAsync(call.Token).ConfigureAwait(false);
                        producer = UploadAsync(call, streams);
                        started = true;
                    }
                    if (!await reader.MoveNextAsync().ConfigureAwait(false))
                    {
                        var result = await call.Result.Task.ConfigureAwait(false);
                        completed = true;
                        var tail = PeerFrame.ReadResult(result.Bytes, out _, metadata?.Observation, trailers: true);
                        call.ValidateOutputEnd();
                        using var decoded = DecodeBusiness(tail, call.Token);
                        if (!decoded.Bytes.IsEmpty) throw PeerFrame.Protocol();
                        break;
                    }
                }
                catch (Exception error)
                {
                    failure = Classify(error, call, routes.Binding, token);
                    if (ReferenceEquals(error, failure)) throw;
                    throw failure;
                }
                yield return reader.Current;
            }
        }
        finally
        {
            failure ??= owner.Failure;
            attempt?.Complete(failure, abandoned: failure == null && !completed, submitted: call.Submitted);
            _ = FinishAsync(call, producer, completed);
        }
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

    public ValueTask PrepareAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        => PrepareForAsync(timeout, cancellationToken, null);

    private async ValueTask PrepareForAsync(TimeSpan timeout, CancellationToken cancellationToken, long? requiredMethod)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        cancellationToken.ThrowIfCancellationRequested();
        using var module = node.PinModule(_module);
        var revision = Interlocked.Increment(ref _preparingRevision);
        var eligible = snapshot();
        if (eligible.Length == 0) throw PeerSession.Unavailable();
        var deadline = RpcDeadline.Create(timeout, node.Clock);
        var pending = eligible.Select(peer => PrepareOne(peer)).ToArray();
        // A cancelled observer must not cancel shared binds or leave later failures unobserved.
        foreach (var bind in pending)
            if (!bind.IsCompletedSuccessfully) _ = bind.ContinueWith(static t => { _ = t.Exception; },
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        var remaining = pending.ToList();
        while (true)
        {
            var wait = deadline.GetRemaining(node.Clock);
            if (wait <= TimeSpan.Zero) throw PeerSession.Deadline();
            try { await Task.WhenAny(remaining).WaitAsync(wait, node.Clock, cancellationToken).ConfigureAwait(false); }
            catch (TimeoutException) { throw PeerSession.Deadline(); }
            cancellationToken.ThrowIfCancellationRequested();
            remaining.RemoveAll(t => t.IsCompleted);
            if (Publish())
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

        bool Publish()
        {
            var current = snapshot();
            var prepared = pending.Where(t => t.IsCompletedSuccessfully).Select(t => t.Result)
                .Where(r => !r.Retired && current.Contains(r.Session)).ToArray();
            // Keep other methods' grants for subsequent calls, but an on-demand
            // preparation can return only when the requested method is ready.
            if (!Qualifies(requiredMethod is { } id
                ? prepared.Where(r => r.Routes.ContainsKey(id)).ToArray() : prepared)) return false;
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

    private static SharpLinkException DeniedMethod()
        => new(SharpLinkErrorCode.AuthorizationDenied, "The method is outside the permitted view.");

    internal ValueTask<RouteSelection> ChooseAsync(long method, RpcDeadline deadline, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_fixedSession != null && Volatile.Read(ref _routes) is [{ Retired: false } single] published &&
            _fixedSession.IsActive)
        {
            if (!single.Routes.ContainsKey(method)) throw DeniedMethod();
            return new(new RouteSelection(single, null, published));
        }
        return ChooseFromPoolAsync(method, deadline, token);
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

    private async ValueTask<RouteSelection> ChooseFromPoolAsync(long method, RpcDeadline deadline, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var published = Volatile.Read(ref _routes);
            var current = snapshot();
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
            if (current.Length == 0 && options?.WaitForReconnect != true) throw PeerSession.Unavailable();
            if (options?.RequireExplicitPreparation == true)
                throw new SharpLinkException(SharpLinkErrorCode.NotPrepared, "Prepare this proxy before calling it.");
            var remaining = deadline.GetRemaining(node.Clock);
            if (remaining <= TimeSpan.Zero) throw PeerSession.Deadline();
            if (current.Length == 0)
            {
                // Subscribe before the second snapshot to avoid missing a reconnect.
                var changed = node.ConnectionChanges(_target);
                if (snapshot().Length != 0) continue;
                try { await changed.WaitAsync(remaining, node.Clock, token).ConfigureAwait(false); }
                catch (TimeoutException) { throw PeerSession.Deadline(); }
            }
            else await PrepareForAsync(remaining, token, method).ConfigureAwait(false);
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
        return _probe?.Limit(deadline) ?? deadline;
    }

    private PeerRequest Serialize<T>(IRpcCodec<T> codec, in T request, bool allowRetention = false)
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
                return new([], false, owner, _probe != null);
            }
            var bytes = GC.AllocateUninitializedArray<byte>(checked(PeerRequest.Prefix + writer.WrittenCount));
            bytes.AsSpan(0, PeerRequest.Prefix).Clear();
            writer.WrittenSpan.CopyTo(bytes.AsSpan(PeerRequest.Prefix));
            return new(bytes, Probe: _probe != null);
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
        var output = await OpenOutputAsync(method, deadline, request, codec, streams, metadata,
            trace, owner, token).ConfigureAwait(false);
        await foreach (var item in output.ConfigureAwait(false)) yield return item;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<IAsyncEnumerable<T>> OpenOutputAsync<T>(RpcMethodDescriptor method, RpcDeadline deadline,
        PeerRequest request, IRpcCodec<T> codec, IRpcClientStreamWriter? streams, SharpLinkMetadata? metadata,
        NodeTelemetry.Scope? trace, IOutputLifetime owner, CancellationToken token)
    {
        var routes = await ChooseAsync(method.MethodId, deadline, token).ConfigureAwait(false);
        trace?.Select(routes.Session.TransportRole);
        return routes.Session.StreamAsync(routes, method, request, metadata, PinUpload(streams), codec, deadline, owner, token);
    }
}
