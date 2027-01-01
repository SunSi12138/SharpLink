using System.Buffers.Binary;
using System.IO;

namespace SharpLink;

internal record ContractView(long Id, RpcHash128 Hash, IReadOnlyList<SharpLinkGeneratedMethodDescriptor> Methods)
{
    internal byte[] Encode() => PeerFrame.Encode(writer =>
    {
        writer.Write(Id);
        writer.Write(Hash.High);
        writer.Write(Hash.Low);
        writer.Write(Methods.Count);
        foreach (var method in Methods)
        {
            writer.Write(method.MethodId);
            writer.Write(method.SignatureHash);
        }
        if (this is RoutedContractView routed) routed.Selection.Write(writer);
    });
}

internal sealed record RoutedContractView(long Id, RpcHash128 Hash, IReadOnlyList<SharpLinkGeneratedMethodDescriptor> Methods,
    RpcGenerationSelection Selection) : ContractView(Id, Hash, Methods);

internal sealed record BoundRoutes(PeerSession Session, Dictionary<long, ulong> Routes)
{
    internal volatile bool Retired;

    internal void RequireAll(ContractView view)
    {
        if (Routes.Count != view.Methods.Count)
            throw new SharpLinkException(SharpLinkErrorCode.AuthorizationDenied, "Required method access denied.");
    }
}

/// <summary>A single ordered transport carrying independent calls in both directions.</summary>
public sealed partial class PeerSession : IPeerSession
{
    private readonly SharpLinkNode _node;
    private readonly ITransportConnection _transport;
    private readonly byte _origin;
    private byte Remote => (byte)(1 - _origin);
    private readonly int _maxPayload;
    private readonly PeerWriter _writer;
    private readonly Lock _send = new();
    private readonly Lock _bindings = new();
    private TaskCompletionSource _catalogChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal volatile bool WatchingCatalog;
    internal Task SchemaCatalogChanged
    {
        get
        {
            var changed = Volatile.Read(ref _catalogChanged);
            return _closed.IsCancellationRequested ? Task.CompletedTask : changed.Task;
        }
    }

    private readonly Dictionary<(long Contract, string Shape), Task<BoundRoutes>> _prepared = [];
    private sealed class InboundDirection
    {
        internal readonly Dictionary<ulong, (long Contract, long Generation, RpcMethodDescriptor Method)> Routes = [];
        internal readonly Stack<ulong> Reusable = [];
        internal readonly ConcurrentDictionary<long, PeerCall> Calls = [];
    }

    private InboundDirection? _inbound;
    private Dictionary<ulong, (long Contract, long Generation, RpcMethodDescriptor Method)> Routes => _inbound!.Routes;
    private Stack<ulong> Reusable => _inbound!.Reusable;
    private sealed class PendingControl(ushort operation) : TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously)
    {
        internal readonly ushort Operation = operation;
    }

    private readonly ConcurrentDictionary<(bool Query, long Id), PendingControl> _control = [];
    // Only admission is serialized with the drain boundary. Cleanup must not
    // block the opposite reader or the next attempt entering the send queue.
    private readonly ConcurrentDictionary<long, PeerCall> _outgoing = [];
    private int _pendingCalls;
    private long? _peerBoundary;

    private PeerCall? FindCall(bool local, long id)
    {
        return (local ? _outgoing : _inbound?.Calls)?.GetValueOrDefault(id);
    }

    private bool HasCalls()
    {
        return !_outgoing.IsEmpty || _inbound?.Calls.IsEmpty == false;
    }
    private readonly CancellationTokenSource _closed = new();
    private readonly TaskCompletionSource _remoteDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _transaction, _sent, _received;
    private ulong _lastSlot;
    private void ReleaseRoute(ulong route)
    {
        if (_inbound != null && Routes.Remove(route) && (route >> 24) < 0xFFFFFFFFFFUL)
            Reusable.Push(route + (1UL << 24));
    }

    private volatile PeerSessionState _state;
    private Task<bool>? _draining;

    private PeerSession(SharpLinkNode node, ITransportConnection transport, string endpoint,
        SharpLinkAuthenticationContext? identity, byte origin, int maxPayload)
    {
        (_node, _transport, EndpointName, Authentication, _origin, _maxPayload) =
            (node, transport, endpoint, identity, origin, maxPayload);
        _writer = new(transport.Output, node.Limits, maxPayload, node.Clock);
        _receiveSlots = new(node.Limits.ReceiveBytes / maxPayload);
    }

    /// <summary>Gets the unique local session incarnation.</summary>
    public string SessionId { get; } = Guid.NewGuid().ToString("N");
    /// <summary>Gets the local transport configuration name.</summary>
    public string EndpointName { get; }
    /// <summary>Gets the identity verified by this endpoint.</summary>
    public SharpLinkAuthenticationContext? Authentication { get; }
    /// <summary>Gets the authenticated remote subject.</summary>
    public string? PeerId => Authentication?.Subject;
    /// <summary>Gets the connection establishment role.</summary>
    public PeerTransportRole TransportRole => (PeerTransportRole)_origin;
    /// <summary>Gets the current lifecycle state.</summary>
    public PeerSessionState State => _state;
    /// <summary>Whether the negotiated session permits calls in both directions.</summary>
    public bool IsBidirectionalEnabled => CanInvoke && CanReceive;
    /// <summary>Whether the peer accepts local business requests on this session.</summary>
    public bool CanInvoke { get; private set; }
    /// <summary>Whether the local endpoint accepts peer business requests on this session.</summary>
    public bool CanReceive => _inbound != null;
    /// <summary>Whether the session still accepts new requests.</summary>
    public bool IsActive => _state == PeerSessionState.Active && !_closed.IsCancellationRequested &&
        Authentication?.IsExpiredOn(_node.Clock) != true;
    internal Task Completion { get; private set; } = Task.CompletedTask;
    internal static SharpLinkException Unavailable(Exception? cause = null)
        => new(SharpLinkErrorCode.Unavailable, "The peer session is unavailable.", cause);

    // Called under the publication lock before the reader starts. Earlier BindAck
    // frames may predate a concurrent service replacement on this node.
    internal void CheckNegotiatedRoutes()
    {
        if (Authentication?.IsExpiredOn(_node.Clock) == true)
            throw new SharpLinkException(SharpLinkErrorCode.AuthenticationRejected, "Session identity expired.");
        if (!CanReceive) return;
        foreach (var route in Routes.Values)
            _node.ValidateGrant(this, route.Contract, route.Generation);
    }

    internal void Start()
    {
        _state = PeerSessionState.Active;
        Completion = Task.Run(RunAsync);
        if (Authentication?.ExpiresAt is { } expires) _ = ExpireAsync(expires);
    }

    private async Task ExpireAsync(DateTimeOffset expires)
    {
        try
        {
            while (true)
            {
                var delay = expires - _node.Clock.GetUtcNow();
                if (delay <= TimeSpan.Zero) break;
                await Task.Delay(TimeSpan.FromTicks(Math.Min(delay.Ticks, TimeSpan.TicksPerDay)),
                    _node.Clock, _closed.Token).ConfigureAwait(false);
            }
            await DrainAsync().WaitAsync(_node.Limits.CallTimeout, _node.Clock, _closed.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested) { }
        catch (Exception) { Abort(); }
    }

    private async Task RunAsync()
    {
        var write = _writer.RunAsync(_closed.Token);
        var read = ReadAsync();
        try { await Task.WhenAny(read, write).ConfigureAwait(false); }
        finally
        {
            Abort();
            lock (_send) _state = PeerSessionState.Closed;
            try { await Task.WhenAll(read, write).ConfigureAwait(false); }
            catch (Exception error) when (_closed.IsCancellationRequested)
            { System.Diagnostics.Trace.TraceInformation("Peer closed: {0}", error.GetType().Name); }
            foreach (var pending in _control.Values) pending.TrySetCanceled(_closed.Token);
            PeerCall[] incoming, outgoing;
            lock (_send)
            {
                outgoing = [.. _outgoing.Values];
                incoming = _inbound == null ? [] : [.. _inbound.Calls.Values];
            }
            foreach (var call in outgoing) call.Fail(call.Disconnected());
            foreach (var call in incoming) call.Fail(Unavailable());
            try { await _transport.DisposeAsync().ConfigureAwait(false); }
            finally
            {
                try
                {
                    await Task.WhenAll(incoming.Select(c => c.Finished)).ConfigureAwait(false);
                    await _node.CloseSessionAsync(SessionId).ConfigureAwait(false);
                }
                finally { _node.Detach(this); }
            }
        }
    }

    // Cancellation can run application registrations which throw. Observe
    // them without blocking the reader or replacing the selected RPC result.
    private static void CancelObserved(CancellationTokenSource source)
    {
        // Disconnect snapshots may still contain a call whose cleanup has
        // already cancelled and disposed its source.
        if (source.IsCancellationRequested) return;
        try
        {
            var pending = source.CancelAsync();
            if (!pending.IsCompletedSuccessfully) _ = ObserveAsync(pending);
        }
        catch (ObjectDisposedException) { }

        static async Task ObserveAsync(Task pending)
        {
            try { await pending.ConfigureAwait(false); }
            catch (ObjectDisposedException) { }
            catch (Exception error)
            {
                System.Diagnostics.Trace.TraceError("Peer cancellation callback failed: {0}", error.GetType().Name);
            }
        }
    }

    internal void Abort()
    {
        CancelObserved(_closed);
        // A transport failure wakes the waiter but is never a peer acknowledgement.
        _remoteDrain.TrySetCanceled(_closed.Token);
        Interlocked.Exchange(ref _coordination, null);
        Volatile.Read(ref _catalogChanged).TrySetResult();
    }

    /// <summary>Releases this owner and waits for outstanding cleanup.</summary>
    public async ValueTask DisposeAsync()
    {
        Abort();
        await Completion.ConfigureAwait(false);
    }

    /// <summary>Starts bidirectional drain and waits for acknowledgements.</summary>
    /// <remarks>
    /// Each Protocol v4 GoAway announces the last request accepted in one direction.
    /// Cancellation before the drain starts leaves admission open. Once started,
    /// cancellation only stops this caller's wait. Other callers may join the drain.
    /// Once the local Drained frame is flushed, the peer has one
    /// <see cref="NodeLimits.HandshakeTimeout"/> interval to acknowledge it.
    /// </remarks>
    /// <exception cref="SharpLinkException">The session became unavailable before both directions acknowledged drain.</exception>
    public async ValueTask InitiateGoAwayAsync(CancellationToken cancellationToken = default)
    {
        if (!await DrainAsync(cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false))
            throw Unavailable();
    }

    // Other transports share IPeerSession. Protocol v4 has no reason or text field.
    ValueTask IPeerSession.InitiateGoAwayAsync(SharpLinkErrorCode reason, string? message, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return ValueTask.FromCanceled(cancellationToken);
        if (reason == SharpLinkErrorCode.Unknown || !Enum.IsDefined(reason))
            return ValueTask.FromException(new ArgumentOutOfRangeException(nameof(reason)));
        if (reason != SharpLinkErrorCode.Unavailable || message is not null)
            return ValueTask.FromException(new NotSupportedException("Protocol v4 GoAway carries only a request boundary."));
        return InitiateGoAwayAsync(cancellationToken);
    }

    internal Task DrainAsync() => DrainAsync(default);

    private Task<bool> DrainAsync(CancellationToken cancellationToken)
    {
        lock (_send)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_draining != null) return _draining;
            if (_state == PeerSessionState.Closed || _closed.IsCancellationRequested) return Task.FromResult(false);
            _state = PeerSessionState.Draining;
            var boundary = _received;
            return _draining = Task.Run(() => DrainCoreAsync(boundary));
        }
    }

    private async Task<bool> DrainCoreAsync(long boundary)
    {
        try
        {
            await _writer.SendControl(new(PeerOp.GoAway, Remote, 0, PeerFrame.Encode(w => w.Write(boundary)))).ConfigureAwait(false);
            // The reader keeps dispatching replies while both endpoints drain.
            // A stalled approval or an unanswered control must not hold the
            // transport forever. Late user code still owns its node lease.
            await ControlCompletion().WaitAsync(_node.Limits.HandshakeTimeout, _node.Clock, _closed.Token)
                .ConfigureAwait(false);
            while (HasCalls())
                await Task.Delay(5, _closed.Token).ConfigureAwait(false);
            // An accepted proposal between phases has no active query. It
            // cannot acquire new grants during drain or report a clean close.
            if (Volatile.Read(ref _coordination) != null || _closed.IsCancellationRequested) return false;
            await _writer.SendControl(new(PeerOp.Drained, Remote, 0, [])).ConfigureAwait(false);
            await _remoteDrain.Task.WaitAsync(_node.Limits.HandshakeTimeout, _node.Clock).ConfigureAwait(false);
            return true;
        }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceInformation("Peer drain interrupted: {0}", error.GetType().Name);
            return false;
        }
        finally { Abort(); }
    }

    // Bind can enter from inside _bindings. Use a separate admission gate to
    // avoid taking _send in the reverse order from inbound request dispatch.
    private const int MaxConcurrentQueries = 8;
    private int _activeControls, _outgoingQueries;
    private TaskCompletionSource? _controlsDrained;

    private readonly struct ControlWork(PeerSession? owner, bool outgoingQuery) : IDisposable
    {
        public void Dispose()
        {
            if (owner == null) return;
            lock (owner._control)
            {
                if (outgoingQuery) --owner._outgoingQueries;
                if (--owner._activeControls == 0) owner._controlsDrained?.TrySetResult();
            }
        }
    }

    private ControlWork BeginControl(bool outgoingQuery = false)
    {
        lock (_control)
        {
            if (_state != PeerSessionState.Active) return default;
            // Reject before allocating a transaction or a waiter. Replies,
            // Bind and shutdown use independent capacity in both directions.
            if (outgoingQuery)
            {
                if (_outgoingQueries >= MaxConcurrentQueries)
                    throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted,
                        SharpLinkErrorDetails.ResourceExhausted.PendingRequestCapacity, "Pending control capacity exhausted.");
                ++_outgoingQueries;
            }
            ++_activeControls;
            return new(this, outgoingQuery);
        }
    }

    private Task ControlCompletion()
    {
        lock (_control)
            return _activeControls == 0 ? Task.CompletedTask :
                (_controlsDrained ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
    }

    private async Task ReadAsync()
    {
        while (true)
        {
            var frame = await PeerFrame.ReadAsync(_transport.Input, _maxPayload, _closed.Token).ConfigureAwait(false);
            bool local = frame.Origin == _origin;
            switch (frame.Kind)
            {
                case PeerOp.Bind when !local:
                    _ = ReplyToInputAsync(frame);
                    break;
                case PeerOp.BindAck when local:
                    CompleteControl(false, frame.Id, frame.Body);
                    break;
                case PeerOp.Control:
                    ReceiveQuery(frame, local);
                    break;
                case PeerOp.Request when !local:
                    lock (_send)
                    {
                        if (!CanReceive || frame.Id <= _received) throw PeerFrame.Protocol();
                        // GoAway already rejects all later IDs, without dispatch.
                        if (_state == PeerSessionState.Draining) break;
                        _received = frame.Id;
                        AcceptCall(frame);
                    }
                    break;
                case PeerOp.Response when local:
                    FindCall(true, frame.Id)?.Complete(frame.Body);
                    break;
                case PeerOp.Cancel:
                    FindCall(local, frame.Id)?.Cancel();
                    break;
                case PeerOp.Credit or PeerOp.Item or PeerOp.End:
                    FindCall(local, frame.Id)?.Receive(frame);
                    break;
                case PeerOp.Release when !local:
                    lock (_bindings)
                    {
                        for (var i = 0; i < frame.Body.Length; i += 8)
                            ReleaseRoute(BinaryPrimitives.ReadUInt64LittleEndian(frame.Body.AsSpan(i)));
                    }
                    break;
                case PeerOp.Invalidate when local:
                    if (frame.Body.Length != 8) throw PeerFrame.Protocol();
                    var contract = BinaryPrimitives.ReadInt64LittleEndian(frame.Body);
                    if (contract != 0) Forget(contract);
                    _node.SessionsChanged();
                    Interlocked.Exchange(ref _catalogChanged, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
                    break;
                case PeerOp.GoAway when local:
                    var boundary = BinaryPrimitives.ReadInt64LittleEndian(frame.Body);
                    PeerCall[] rejected;
                    lock (_send)
                    {
                        if (boundary < 0 || boundary > _sent || _peerBoundary != null) throw PeerFrame.Protocol();
                        _peerBoundary = boundary;
                        _ = DrainAsync();
                        rejected = _outgoing.Values.Where(call => call.Id > boundary).ToArray();
                    }
                    foreach (var call in rejected) call.Fail(new RpcDeliveryException(false));
                    break;
                case PeerOp.Drained when local:
                    if (_peerBoundary == null || !_remoteDrain.TrySetResult()) throw PeerFrame.Protocol();
                    break;
                case PeerOp.Ping when !local:
                    if (frame.Body.Length <= sizeof(long)) ControlSend(new(PeerOp.Pong, Remote, frame.Id, frame.Body));
                    else _ = ReplyToInputAsync(frame);
                    break;
                case PeerOp.Pong when local: break;
                default: throw PeerFrame.Protocol();
            }
        }
    }

    // Never wait on the reader. A delayed Bind retains its incoming view
    // (or Ping its challenge) against the receive budget, not a second
    // queue of encoded replies outside the writer's byte accounting.
    private async Task ReplyToInputAsync(PeerFrame request)
    {
        using var control = BeginControl();
        int retained = request.Body.Length;
        try
        {
            var total = Interlocked.Add(ref _buffered, retained);
            Task flush;
            try
            {
                if (total > _node.Limits.ReceiveBytes) throw PeerWriter.Capacity();
                flush = QueueInputReply(request);
            }
            catch (SharpLinkException error) when (request.Kind == PeerOp.Bind)
            {
                Interlocked.Add(ref _buffered, -retained);
                retained = 0;
                flush = _writer.SendError(Remote, request.Id, error, kind: PeerOp.BindAck);
            }
            request = default;
            await flush.ConfigureAwait(false);
        }
        catch (Exception) { Abort(); }
        finally { if (retained != 0) Interlocked.Add(ref _buffered, -retained); }
    }

    private Task QueueInputReply(PeerFrame request)
    {
        if (request.Kind == PeerOp.Ping)
            return _writer.SendWhenReady(PeerOp.Pong, Remote, request.Id, request.Body.Length, () => request.Body);
        var count = BinaryPrimitives.ReadInt32LittleEndian(request.Body.AsSpan(24));
        if (count < 1 || count > _node.Limits.MaxRoutes || 16L * count > request.Body.Length - 28)
            throw PeerFrame.Protocol();
        return _writer.SendWhenReady(PeerOp.BindAck, Remote, request.Id, 8 + 24 * count,
            () => CreateBindingResponse(request).Body);
    }

    private void ControlSend(PeerFrame frame)
    {
        try { _ = ObserveControlAsync(_writer.SendControl(frame)); }
        catch { Abort(); }
    }

    private async Task ObserveControlAsync(Task pending)
    {
        try { await pending.ConfigureAwait(false); } catch { Abort(); }
    }

    private void CompleteControl(bool query, long id, byte[] value, ushort operation = 0)
    {
        if (!_control.TryRemove((query, id), out var waiting)) return;
        if (waiting.Operation == operation) waiting.TrySetResult(value);
        else waiting.TrySetResult(PeerFrame.Result(PeerFrame.Protocol()));
    }

    private async Task<byte[]> ExchangeAsync(bool query, byte[] body, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var control = BeginControl(outgoingQuery: query);
        if (!IsActive) throw Unavailable();
        var id = Interlocked.Increment(ref _transaction);
        var promise = new PendingControl(query ? BinaryPrimitives.ReadUInt16LittleEndian(body) : (ushort)0);
        if (!_control.TryAdd((query, id), promise)) throw PeerFrame.Protocol();
        using var timeout = new CancellationTokenSource(_node.Limits.HandshakeTimeout, _node.Clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _closed.Token, timeout.Token);
        try
        {
            linked.Token.ThrowIfCancellationRequested();
            await PeerWriter.WaitForFlushAsync(_writer.Send(new(query ? PeerOp.Control : PeerOp.Bind, _origin, id, body),
                linked.Token), linked.Token).ConfigureAwait(false);
            var result = await promise.Task.WaitAsync(linked.Token).ConfigureAwait(false);
            return PeerFrame.ReadResult(result, out _).ToArray();
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !token.IsCancellationRequested)
        {
            Abort();
            throw Deadline();
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested) { throw Unavailable(); }
        finally { _control.TryRemove((query, id), out _); }
    }

    internal Task<byte[]> QueryAsync(ushort op, byte[] payload, CancellationToken token)
        => ExchangeAsync(true, Envelope(op, payload), token);

    internal static byte[] Envelope(ushort op, byte[] payload) => PeerFrame.Encode(w =>
    {
        w.Write(op);
        w.Write(payload.Length);
        w.Write(payload);
    });

    private async Task RejectBusyQueryAsync(long id, ushort operation)
    {
        using var control = BeginControl();
        try
        {
            var error = new SharpLinkException(SharpLinkErrorCode.ResourceExhausted,
                SharpLinkErrorDetails.ResourceExhausted.PerConnectionCallCapacity, "Concurrent control capacity exhausted.");
            await _writer.SendError(Remote, id, error, kind: PeerOp.Control, operation: operation)
                .ConfigureAwait(false);
        }
        catch (Exception) { Abort(); }
    }

    private int _queries;
    private void ReceiveQuery(PeerFrame frame, bool local)
    {
        using var reader = PeerFrame.Decode(frame.Body);
        var op = reader.ReadUInt16();
        if (frame.Id == 0 || reader.ReadInt32() != frame.Body.Length - 6) throw PeerFrame.Protocol();
        if (local) { CompleteControl(true, frame.Id, frame.Body[6..], op); return; }
        // Only the reader admits queries. An overloaded peer can still
        // complete our own exchanges and send the controls needed to drain.
        if (Volatile.Read(ref _queries) >= MaxConcurrentQueries)
        {
            _ = RejectBusyQueryAsync(frame.Id, op);
            return;
        }
        var data = frame.Body[6..];
        Interlocked.Increment(ref _queries);
        var control = BeginControl();
        _ = Task.Run(async () =>
        {
            try
            {
                Task flush;
                try
                {
                    if (!IsActive) throw Unavailable();
                    using var tail = _node.HoldProducer();
                    var payload = op switch
                    {
                        6 => ApplyPreference(data),
                        8 or 9 => QuerySchema(op, data),
                        10 or 11 or 12 => await CoordinateAsync(op, data).ConfigureAwait(false),
                        _ => throw PeerFrame.Protocol()
                    };
                    flush = QueueQueryReply(frame.Id, op, payload);
                }
                catch (Exception error)
                {
                    flush = _writer.SendError(Remote, frame.Id, error, kind: PeerOp.Control, operation: op);
                }
                await flush.ConfigureAwait(false);
            }
            catch (Exception) { Abort(); }
            finally
            {
                Interlocked.Decrement(ref _queries);
                control.Dispose();
            }
        });
    }

    private Task QueueQueryReply(long id, ushort op, byte[] payload)
    {
        // Six bytes of control envelope and eight bytes of result status.
        if (payload.Length > _writer.MaxBodySize(PeerOp.Control) - 14) throw PeerWriter.Capacity();
        if (op == 8 && payload.Length > _node.Limits.MaxSchemaListBytes)
            throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "Schema too large.");
        // Discovery can report overload without retaining a large encoded
        // snapshot. Stateful operations must acknowledge the applied result.
        if (op is 8 or 9)
            return _writer.Send(new(PeerOp.Control, Remote, id, Envelope(op, PeerFrame.Result(null, payload))));
        if (op == 6)
        {
            var revision = BinaryPrimitives.ReadInt64LittleEndian(payload);
            return _writer.SendWhenReady(PeerOp.Control, Remote, id, 22,
                () => Envelope(op, PeerFrame.Result(null, PeerFrame.Encode(w => w.Write(revision)))));
        }
        if (op == 10)
        {
            var target = Volatile.Read(ref _coordination)?.Local ?? throw Unavailable();
            return _writer.SendWhenReady(PeerOp.Control, Remote, id, 14 + payload.Length,
                () => Envelope(op, PeerFrame.Result(null, target.Encode())));
        }
        return _writer.SendWhenReady(PeerOp.Control, Remote, id, 14, () => Envelope(op, PeerFrame.Result(null)));
    }

    private PeerFrame CreateBindingResponse(PeerFrame frame, bool negotiating = false)
    {
        try
        {
            if (!negotiating && !IsActive) throw Unavailable();
            if (!CanReceive) throw new SharpLinkException(SharpLinkErrorCode.Unimplemented, "Inbound calls are disabled.");
            using var reader = PeerFrame.Decode(frame.Body);
            var contract = reader.ReadInt64();
            var pending = Volatile.Read(ref _coordination);
            if (pending != null && !pending.Local.Views.Any(view => view.AsSpan().SequenceEqual(frame.Body)))
                EnsureBusinessAllowed(contract);
            var hash = new RpcHash128(reader.ReadUInt64(), reader.ReadUInt64());
            var count = reader.ReadInt32();
            if (count < 1 || count > _node.Limits.MaxRoutes || (long)count * 16 > frame.Body.Length - 28)
                throw PeerFrame.Protocol();
            var suffix = frame.Body.AsSpan(28 + 16 * count);
            if (negotiating && !suffix.IsEmpty) throw PeerFrame.Protocol();
            var selection = suffix.IsEmpty ? null : RpcGenerationSelection.Read(suffix);
            var (service, exposure, revision) = _node.Select(this, contract, selection);
            if (PortableOnly && !service.Portable)
                throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "Contract lacks portable schema proof.");
            if (!hash.IsEmpty && hash != service.Manifest.RpcAssemblyHash)
                throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "Contract owner changed.");
            var methods = new Dictionary<long, ulong>();
            var denied = new HashSet<long>();
            for (var i = 0; i < count; ++i)
            {
                var method = reader.ReadInt64();
                var signature = reader.ReadUInt64();
                var descriptor = service.Contract.Methods.FirstOrDefault(m => m.MethodId == method && m.SignatureHash == signature);
                if (descriptor == null || !methods.TryAdd(method, signature))
                    throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "Unknown method signature.");
                if (!exposure.Permits(descriptor.Name, Authentication)) denied.Add(method);
            }
            if (denied.Count == count || (negotiating || !hash.IsEmpty) && denied.Count > 0)
                throw new SharpLinkException(SharpLinkErrorCode.AuthorizationDenied, "Method access denied.");
            // A denied method still has a slot in the reply. A successful
            // BindAck must fit before we allocate or recycle any routes.
            if (24L * count + 8 > _writer.MaxBodySize(PeerOp.BindAck)) throw PeerWriter.Capacity();
            return _node.GrantRoutes(this, service, revision, () =>
            {
                lock (_bindings)
                {
                    if (Routes.Count + count - denied.Count > _node.Limits.MaxRoutes ||
                        _lastSlot + (uint)Math.Max(0, count - Reusable.Count) > 0xFFFFFF)
                        throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "Route capacity exhausted.");
                    var reply = PeerFrame.Encode(writer =>
                    {
                        foreach (var (method, signature) in methods)
                        {
                            ulong route = 0;
                            if (!denied.Contains(method))
                            {
                                route = Reusable.TryPop(out var recycled) ? recycled : (1UL << 24) | ++_lastSlot;
                                Routes.Add(route, (contract, service.Generation, service.Methods[method].Descriptor));
                            }
                            writer.Write(method);
                            writer.Write(signature);
                            writer.Write(route);
                        }
                    });
                    return new(PeerOp.BindAck, Remote, frame.Id, PeerFrame.Result(null, reply));
                }
            });
        }
        catch (Exception error) { return new(PeerOp.BindAck, Remote, frame.Id, PeerFrame.Result(error)); }
    }

    internal async Task<PeerSession> VerifyRequiredAsync(Type[] required, CancellationToken token)
    {
        var verified = new BoundRoutes[required.Length];
        for (var i = 0; i < required.Length; i++)
        {
            var (contract, _) = _node.ResolveContract(required[i]);
            var view = new ContractView(contract.ContractId, default, contract.Methods);
            var binding = await Bind(view).WaitAsync(token).ConfigureAwait(false);
            binding.RequireAll(view);
            verified[i] = binding;
        }
        lock (_bindings)
        {
            if (!IsActive || verified.Any(binding => binding.Retired)) throw Unavailable();
            return this;
        }
    }

    internal Task<BoundRoutes> Bind(ContractView contract)
    {
        var bytes = contract.Encode();
        var key = (contract.Id, Convert.ToBase64String(bytes));
        lock (_bindings)
        {
            if (!IsActive) throw Unavailable();
            if (!CanInvoke) throw new SharpLinkException(SharpLinkErrorCode.Unimplemented, "The peer disabled inbound calls.");
            if (_prepared.TryGetValue(key, out var pending) && !pending.IsFaulted && !pending.IsCanceled)
                return pending;
            if (_prepared.Count >= _node.Limits.MaxRoutes && !_prepared.ContainsKey(key))
            {
                // Rejected generation selectors hold no routes and must not crowd out a later valid binding.
                foreach (var failed in _prepared.Where(x => x.Value.IsFaulted || x.Value.IsCanceled).Select(x => x.Key).ToArray())
                    _prepared.Remove(failed);
                if (_prepared.Count >= _node.Limits.MaxRoutes)
                    throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "Binding table full.");
            }
            return _prepared[key] = BindCoreAsync();
        }

        async Task<BoundRoutes> BindCoreAsync()
        {
            var response = await ExchangeAsync(false, bytes, _closed.Token).ConfigureAwait(false);
            if (!IsActive) throw Unavailable();
            var binding = ReadBinding(contract, response);
            // Schema channels bind an exact, already projected discovery view.
            // Generated proxies can still use a partially authorized interface.
            if (!contract.Hash.IsEmpty && binding.Routes.Count != contract.Methods.Count)
            {
                await ReleaseAsync(binding).ConfigureAwait(false);
                binding.RequireAll(contract);
            }
            return binding;
        }
    }

    private BoundRoutes ReadBinding(ContractView contract, byte[] response)
    {
        var result = new BoundRoutes(this, []);
        using var reader = PeerFrame.Decode(response);
        foreach (var method in contract.Methods)
        {
            if (reader.ReadInt64() != method.MethodId || reader.ReadUInt64() != method.SignatureHash)
                throw PeerFrame.Protocol();
            var route = reader.ReadUInt64();
            if (route == 0) continue;
            if ((route >> 24) == 0 || (route & 0xFFFFFF) == 0) throw PeerFrame.Protocol();
            result.Routes.Add(method.MethodId, route);
        }
        PeerFrame.Finish(reader);
        if (result.Routes.Count == 0) throw PeerFrame.Protocol();
        return result;
    }

    /// <summary>Releases cached routes for a generated contract. Existing executions retain their own leases.</summary>
    public async ValueTask ReleaseBindingsAsync<T>(CancellationToken cancellationToken = default) where T : IService
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (contract, _) = _node.ResolveContract(typeof(T));
        Task<BoundRoutes>[] pending;
        lock (_bindings)
        {
            pending = _prepared.Where(entry => entry.Key.Contract == contract.ContractId).Select(entry => entry.Value).ToArray();
            Forget(contract.ContractId);
        }
        foreach (var item in pending)
        {
            BoundRoutes bound;
            try { bound = await item.ConfigureAwait(false); }
            catch (Exception) when (item.IsFaulted || item.IsCanceled) { continue; }
            await ReleaseAsync(bound).ConfigureAwait(false);
        }
    }

    private Task ReleaseAsync(BoundRoutes bound) =>
        _writer.SendWhenReady(PeerOp.Release, _origin, 0, checked(8 * bound.Routes.Count),
            () => PeerFrame.Encode(writer =>
            {
                foreach (var route in bound.Routes.Values) writer.Write(route);
            }));

    private void RetireBinding(BoundRoutes binding)
    {
        lock (_bindings)
        {
            if (binding.Retired) return;
            foreach (var (key, pending) in _prepared)
            {
                if (!pending.IsCompletedSuccessfully || !ReferenceEquals(pending.Result, binding)) continue;
                _prepared.Remove(key);
                binding.Retired = true;
                // Enqueue Release before another Bind can reuse this cache key.
                // A forwarded retirement may leave the peer's own routes live.
                try { _ = ObserveControlAsync(ReleaseAsync(binding)); }
                catch { Abort(); }
                break;
            }
        }
    }

    private void Forget(long contract)
    {
        lock (_bindings)
        {
            foreach (var key in _prepared.Keys.Where(x => x.Contract == contract).ToArray())
            {
                var old = _prepared[key];
                _prepared.Remove(key);
                if (old.IsCompletedSuccessfully) old.Result.Retired = true;
                else _ = old.ContinueWith(t => { if (t.IsCompletedSuccessfully) t.Result.Retired = true; },
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
    }

    internal void Invalidate(long[] contracts, bool signalCatalog = false)
    {
        lock (_bindings)
        {
            if (signalCatalog && WatchingCatalog)
                ControlSend(new(PeerOp.Invalidate, Remote, 0, new byte[8]));
            if (!CanReceive) return;
            foreach (var contract in contracts)
            {
                var stale = Routes.Where(x => x.Value.Contract == contract).Select(x => x.Key).ToArray();
                if (stale.Length == 0) continue;
                foreach (var key in stale) ReleaseRoute(key);
                ControlSend(new(PeerOp.Invalidate, Remote, 0, PeerFrame.Encode(w => w.Write(contract))));
            }
        }
    }
}
