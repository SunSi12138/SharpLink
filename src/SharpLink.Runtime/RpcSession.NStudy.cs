namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    internal static readonly TimeSpan NStudyTimeout = TimeSpan.FromSeconds(5);
    private readonly Lock _nStudyGate = new();
    private readonly Dictionary<long, NStudyClientRoute> _nStudyBindings = [];
    private uint[]? _nStudyRetiredThrough;
    private bool _nStudyReleasePending;
    private PendingNStudyBind? _pendingNStudyBind;
    private TaskCompletionSource? _nStudyBindingControlSettled;
    private ulong _lastNStudyOperation;
    private NStudyAuthority _nStudyAuthority;

    internal long CaptureNStudyBinding(long contractId) => CaptureNStudyRoute(contractId).Token;

    internal int NStudyPreparedCount
    {
        get { lock (_nStudyGate) return _nStudyBindings.Count; }
    }

    internal ulong NStudyBindOperationForDiagnostics
    {
        get { lock (_nStudyGate) return _lastNStudyOperation; }
    }

    internal bool HasNStudyBinding(long contractId, long bindingId)
    {
        lock (_nStudyGate)
            return _nStudyBindings.TryGetValue(contractId, out var route) && route.Token == bindingId;
    }

    internal NStudyClientRoute CaptureNStudyRoute(long contractId)
    {
        lock (_nStudyGate)
            return _nStudyBindings.TryGetValue(contractId, out var route) ? route :
                throw new SharpLinkException(SharpLinkErrorCode.Unavailable,
                    "No prepared private binding on the selected physical Session.");
    }

    internal async Task<NStudyAck> PrepareNStudyBindAsync(NStudyBind bind, CancellationToken cancellationToken,
        NStudyChange? resuming = null)
    {
        EnsureNStudyReady(RpcSessionRole.Client);
        cancellationToken.ThrowIfCancellationRequested();
        var pending = new PendingNStudyBind(bind);
        ulong operation;
        lock (_nStudyGate)
        {
            if (resuming is { } change)
            {
                if (!_nStudySourceFrozen || _nStudyCandidate != change || bind.Contract != change.Contract ||
                    bind.Expected != change.Target || bind.Hash != change.Hash)
                    throw InvalidNStudy("A coordinated Bind requires the exact frozen transition.");
            }
            else if (_nStudyCandidate is { } candidate && candidate.Contract == bind.Contract)
            {
                throw new SharpLinkException(SharpLinkErrorCode.Unavailable, "The contract is awaiting its coordinated activation.");
            }
            else if (_nStudySourceFrozen)
            {
                throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted,
                    "Version activation owns the Session's binding control.");
            }
            if (_pendingNStudyBind is not null || _nStudyReleasePending)
                throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "A private Bind is already pending.");
            operation = checked(++_lastNStudyOperation);
            _pendingNStudyBind = pending;
        }

        using var timer = new CancellationTokenSource(NStudyTimeout, RuntimeContext.TimeProvider);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken, timer.Token, cancellationToken);
        var ct = timeout.Token;
        try
        {
            await SendNStudyBindAsync(operation, bind, ct).ConfigureAwait(false);
            var ack = await pending.Completion.Task.WaitAsync(ct).ConfigureAwait(false);
            NStudyClientRoute? prior = null;
            Task? drained = null;
            lock (_nStudyGate)
            {
                ct.ThrowIfCancellationRequested();
                if (_nStudyAuthority != default && _nStudyAuthority != ack.Authority)
                    throw InvalidNStudy("Private Bind did not come from the same Session authority.");
                _nStudyAuthority = ack.Authority;
                if (ack.Status == NStudyBindStatus.Bound)
                {
                    // Registry cut can reach the peer before the original BindAck.
                    if (IsNStudyRetired(ack.BindingId))
                        return ack with { Status = NStudyBindStatus.Superseded, BindingId = 0, Target = default };
                    var incarnation = NStudyWire.Incarnation(ack.BindingId);
                    if (incarnation > 1)
                    {
                        // Reuse itself confirms prior incarnations are closed,
                        // even if the lightweight notice is still in flight.
                        MarkNStudyRetiredThrough(NStudyWire.SlotIndex(ack.BindingId), incarnation - 1);
                        RetireNStudyRoutes();
                    }
                    var next = new NStudyClientRoute(this, ack);
                    if (_nStudyBindings.TryGetValue(ack.Contract, out prior))
                        drained = prior.Retire();
                    _nStudyBindings[ack.Contract] = next;
                }
            }
            if (drained is not null)
            {
                await drained.WaitAsync(ct).ConfigureAwait(false);
                await SendNStudyReleaseAsync(prior!.Token, ct).ConfigureAwait(false);
            }
            return ack;
        }
        catch (Exception error)
        {
            // A send or timeout with ambiguous publication cannot leave an
            // unbounded waiter/slot behind. Retire this physical Session.
            NotifyDisconnected(error);
            throw;
        }
        finally
        {
            lock (_nStudyGate)
            {
                _pendingNStudyBind = null;
                SignalNStudyBindingControlSettled();
            }
        }
    }

    internal async Task<bool> ReleaseNStudyBindingAsync(long contract, CancellationToken cancellationToken,
        long? exactBindingId = null)
    {
        EnsureNStudyReady(RpcSessionRole.Client);
        cancellationToken.ThrowIfCancellationRequested();
        // An owned rollback also allows one bounded activation to settle. An
        // ordinary Release still never waits behind another local control.
        var timeout = exactBindingId.HasValue ? VersionApprovalScheduler.ControlTimeout + NStudyTimeout : NStudyTimeout;
        using var timer = new CancellationTokenSource(timeout, RuntimeContext.TimeProvider);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken, timer.Token, cancellationToken);
        NStudyClientRoute route;
        Task drained;
        while (true)
        {
            Task settled;
            lock (_nStudyGate)
            {
                budget.Token.ThrowIfCancellationRequested();
                // Reconciliation may only detach the route installed by its own operation.
                if (exactBindingId is { } expected &&
                    (!_nStudyBindings.TryGetValue(contract, out var current) || current.Token != expected))
                    return false;
                if (!_nStudySourceFrozen && _pendingNStudyBind is null && !_nStudyReleasePending)
                {
                    if (!_nStudyBindings.Remove(contract, out route!))
                        return false;
                    drained = route.Retire();
                    _nStudyReleasePending = true;
                    break;
                }
                if (!exactBindingId.HasValue)
                    throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted,
                        "A private binding control is already pending.");
                settled = (_nStudyBindingControlSettled ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
            // Recheck the exact grant and the current control owner after wake-up:
            // another ordinary Bind may have started when activation finished.
            await settled.WaitAsync(budget.Token).ConfigureAwait(false);
        }

        try
        {
            await drained.WaitAsync(budget.Token).ConfigureAwait(false);
            await SendNStudyReleaseAsync(route.Token, budget.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception error)
        {
            NotifyDisconnected(error);
            throw;
        }
        finally
        {
            lock (_nStudyGate)
            {
                _nStudyReleasePending = false;
                SignalNStudyBindingControlSettled();
            }
        }
    }

    // Caller owns _nStudyGate; continuations must never run inside it.
    private void SignalNStudyBindingControlSettled()
    {
        var settled = _nStudyBindingControlSettled;
        _nStudyBindingControlSettled = null;
        settled?.TrySetResult();
    }

    internal bool TryEnqueueNStudyRequest(NStudyClientRoute route, IRpcByteBufferWriter writer,
        bool observeEmission, CancellationToken ct, IRequestEmissionFailureObserver? observer,
        out ValueTask emission, out Exception? rejection, bool useInputHeadReceipt = false,
        IFrameFlushCompletion? directCompletion = null)
    {
        if (!route.TryEnter(this))
        {
            RuntimeContext.Buffers.Return(writer);
            emission = default;
            rejection = new SharpLinkException(SharpLinkErrorCode.Unavailable, "This private binding is retired.");
            return false;
        }
        try
        {
            return TryEnqueuePreparedFrame(writer, observeEmission, ct, observer, out emission, out rejection,
                useInputHeadReceipt, directCompletion);
        }
        finally { route.Leave(); }
    }

    internal void OnNStudyBindAck(ulong operation, ReadOnlySequence<byte> payload)
    {
        EnsureNStudyReady(RpcSessionRole.Client);
        var ack = NStudyWire.ReadAck(payload);
        lock (_nStudyGate)
        {
            if (_pendingNStudyBind is not { } pending || _lastNStudyOperation != operation ||
                pending.Bind.Contract != ack.Contract || pending.Bind.Hash != ack.Hash ||
                (ack.Status == NStudyBindStatus.Bound && pending.Bind.Expected != default &&
                 ack.Target != pending.Bind.Expected) || !pending.Completion.TrySetResult(ack))
                throw InvalidNStudy("Private Bind acknowledgement does not match its outstanding operation.");
        }
    }

    internal void OnNStudyInvalidated(ReadOnlySequence<byte> payload)
    {
        EnsureNStudyRetirementPhase(RpcSessionRole.Client);
        Span<long> tokens = stackalloc long[NStudyWire.BindingLimit];
        var count = NStudyWire.ReadInvalidated(payload, tokens);
        lock (_nStudyGate)
        {
            foreach (var token in tokens[..count])
                MarkNStudyRetiredThrough(NStudyWire.SlotIndex(token), NStudyWire.Incarnation(token));
            RetireNStudyRoutes();
        }
    }

    private void MarkNStudyRetiredThrough(int slot, uint incarnation)
    {
        var retired = _nStudyRetiredThrough ??= new uint[NStudyWire.BindingLimit];
        retired[slot] = Math.Max(retired[slot], incarnation);
    }

    private void RetireNStudyRoutes()
    {
        // Dictionary removal does not invalidate enumeration. Closing the
        // append gate never joins old calls or blocks the receive loop.
        foreach (var (contract, route) in _nStudyBindings)
        {
            if (IsNStudyRetired(route.Token))
            {
                _ = route.Retire();
                _nStudyBindings.Remove(contract);
            }
        }
    }

    private bool IsNStudyRetired(long token) =>
        _nStudyRetiredThrough is { } retired &&
        NStudyWire.Incarnation(token) <= retired[NStudyWire.SlotIndex(token)];

    internal ValueTask SendNStudyInvalidatedAsync(ReadOnlyMemory<long> tokens, CancellationToken ct)
    {
        EnsureNStudyRetirementPhase(RpcSessionRole.Server);
        return SendNStudyControlAsync(NStudyWire.Invalidated, 0, default, default, ct, retired: tokens);
    }

    private void EnsureNStudyRetirementPhase(RpcSessionRole role)
    {
        if (Role != role || ProtocolPhase is not (RpcSessionProtocolPhase.Ready or RpcSessionProtocolPhase.Draining) ||
            NegotiatedOptions?.ProtocolMinorVersion != NStudyWire.Minor)
            throw InvalidNStudy("Private retirement requires a compatible physical Session.");
    }

    internal ValueTask SendNStudyBindAckAsync(ulong operation, NStudyAck ack, CancellationToken ct)
    {
        EnsureNStudyReady(RpcSessionRole.Server);
        return SendNStudyControlAsync(NStudyWire.BindAck, operation, default, ack, ct);
    }

    private ValueTask SendNStudyBindAsync(ulong operation, NStudyBind bind, CancellationToken ct)
        => SendNStudyControlAsync(NStudyWire.Bind, operation, bind, default, ct);

    private ValueTask SendNStudyReleaseAsync(long token, CancellationToken ct)
        => SendNStudyControlAsync(NStudyWire.Release, 0, default, default, ct, token);

    private ValueTask SendNStudyControlAsync(ProtocolV2FrameType type, ulong operation,
        NStudyBind bind, NStudyAck ack, CancellationToken ct, long retiredToken = 0,
        ReadOnlyMemory<long> retired = default)
    {
        var writer = RentFrameWriter();
        var ownsWriter = true;
        try
        {
            using (writer.BeginPacketScope(type, ProtocolV2FrameFlags.None, operation))
            {
                if (type == NStudyWire.Bind)
                    NStudyWire.WriteBind(writer, bind);
                else if (type == NStudyWire.Release)
                    NStudyWire.WriteRelease(writer, retiredToken);
                else if (type == NStudyWire.Invalidated)
                    NStudyWire.WriteInvalidated(writer, retired.Span);
                else
                    NStudyWire.WriteAck(writer, ack);
            }
            ownsWriter = false;
            // Hand the packet to the existing FIFO/flush owner. Return its
            // actual flush completion directly rather than resuming two
            // forwarding async frames before the control operation can proceed.
            return SendPacketAsync(writer, waitForCapacity: true, forceFlush: true, ct);
        }
        finally
        {
            if (ownsWriter)
                RuntimeContext.Buffers.Return(writer);
        }
    }

    internal void EnsureNStudyReady(RpcSessionRole role)
    {
        if (Role != role || ProtocolPhase != RpcSessionProtocolPhase.Ready ||
            NegotiatedOptions?.ProtocolMinorVersion != NStudyWire.Minor)
            throw InvalidNStudy("Private Bind requires a compatible Ready physical Session.");
    }

    internal static SharpLinkException InvalidNStudy(string reason) =>
        new SharpLinkProtocolViolationException(ProtocolViolationReason.ProtocolState, reason);

    private sealed class PendingNStudyBind(NStudyBind bind)
    {
        internal NStudyBind Bind { get; } = bind;
        internal TaskCompletionSource<NStudyAck> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
