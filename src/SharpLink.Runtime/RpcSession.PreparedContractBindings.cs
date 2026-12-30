using Microsoft.Extensions.Logging;

namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    internal static readonly TimeSpan ContractBindingTimeout = TimeSpan.FromSeconds(5);

    // A custom ITimer can throw during disposal after a Session has installed a
    // grant. Preserve the Bind or Prepare outcome so its owner can publish or
    // roll back the exact receipt, even when reporting the cleanup fault fails.
    internal readonly struct ContractBindingTimer(TimeProvider clock, ILogger? logger) : IDisposable
    {
        private readonly CancellationTokenSource _source = new(ContractBindingTimeout, clock);
        internal CancellationToken Token => _source.Token;

        public void Dispose()
        {
            try { _source.Dispose(); }
            catch (Exception error) when (logger is not null && error is not OutOfMemoryException and not StackOverflowException)
            {
                try { logger.LogError(error, "SharpLink contract binding timer disposal failed."); }
                catch (Exception) { /* Diagnostics cannot replace the operation outcome. */ }
            }
        }
    }

    private readonly Lock _preparedBindingGate = new();
    private PreparedBindingStore _preparedBindings;
    // An older generated proxy may own only a compatible subset. An independent
    // schema grant must not retire that subset or borrow its incomplete method
    // table. At most one such grant per contract, under the same session quotas.
    private Dictionary<long, SchemaBinding>? _schemaBindings;

    // A discovery grant may outlive its last view. Keep only scalar wire declarations,
    // never schema readers, generated descriptors, codecs or a collectible assembly.
    private sealed class SchemaBinding(PreparedContractRoute route, HandshakeMethod[] methods)
    {
        internal PreparedContractRoute Route = route;
        internal readonly HandshakeMethod[] Methods = methods;
        internal readonly long OriginalToken = route.Token;
    }
    private uint[]? _preparedBindingRetiredThrough;
    private bool _preparedBindingReleasePending;
    private PendingContractBind? _pendingContractBind;
    // Once draining, no new operation can take the slot. Retain only the wire
    // declaration for a possible last reply, never a timer, proxy or waiter.
    private sealed record RetiredContractBind(ContractBind Bind);
    private RetiredContractBind? _retiredContractBind;
    private TaskCompletionSource? _bindingControlSettled;
    private ulong _lastContractBindOperation;
    private VersionSessionAuthority _versionSessionAuthority;

    internal long CapturePreparedBinding(long contractId) => CapturePreparedRoute(contractId).Token;

    internal int PreparedBindingCount
    {
        get { lock (_preparedBindingGate) return _preparedBindings.Count + (_schemaBindings?.Count ?? 0); }
    }

    internal ulong ContractBindOperationForDiagnostics
    {
        get { lock (_preparedBindingGate) return _lastContractBindOperation; }
    }

    private bool TryGetBindingLocked(long contract, bool schema, out PreparedContractRoute route)
    {
        if (!schema)
            return _preparedBindings.TryGetValue(contract, out route);
        if (_schemaBindings is { } bindings && bindings.TryGetValue(contract, out var grant))
        {
            route = grant.Route;
            return true;
        }
        route = null!;
        return false;
    }

    internal bool HasPreparedBinding(long contractId, long bindingId, bool schema = false)
    {
        lock (_preparedBindingGate)
            return TryGetBindingLocked(contractId, schema, out var route) &&
                route.Token == bindingId;
    }

    internal PreparedContractRoute CapturePreparedRoute(long contractId, bool schema = false)
    {
        lock (_preparedBindingGate)
            return CapturePreparedRouteLocked(contractId, schema);
    }

    private PreparedContractRoute CapturePreparedRouteLocked(long contractId, bool schema = false)
        => TryGetBindingLocked(contractId, schema, out var route) ? route :
            throw new SharpLinkException(SharpLinkErrorCode.Unavailable,
                "No prepared private binding on the selected physical Session.");

    // An independent view can finish publishing after its own verified
    // candidate has taken over. A normal rebind creates a new SchemaBinding
    // and must never satisfy the earlier preparation, even for the same hash.
    internal PreparedContractRoute? FindPublishedPreparation(ContractBindAck receipt, bool schema)
    {
        lock (_preparedBindingGate)
        {
            if (!TryGetBindingLocked(receipt.Contract, schema, out var route) ||
                route.Hash != receipt.Hash || !route.IsOpenOn(this))
                return null;
            if (route.Token == receipt.BindingId && route.Target == receipt.Target)
                return route;
            return schema && _schemaBindings![receipt.Contract].OriginalToken == receipt.BindingId
                ? route : null;
        }
    }

    internal PreparedContractRoute? FindSchemaRoute(long contract, RpcHash128 hash)
    {
        lock (_preparedBindingGate)
            return TryGetBindingLocked(contract, schema: true, out var route) &&
                route.Hash == hash && route.IsOpenOn(this) ? route : null;
    }

    private static void EnsureBindSignaturesFit(int count, int capacity)
    {
        if (!ContractBindingWire.FitsColdBind(count, capacity))
            throw SharpLinkResourceExhaustion.Create(SharpLinkResourceExhaustion.PreparedBindingCapacity,
                "The method signatures exceed the Bind method, frame or ordinary send queue limit.");
    }

    internal async Task<ContractBindAck> PrepareContractBindingAsync(ContractBind bind, CancellationToken cancellationToken,
        VersionCoordinationChange? resuming = null, SharpLinkDynamicModule? localModule = null, ILogger? logger = null,
        bool queuePreparation = false, CanaryBind? canary = null, bool schema = false,
        HandshakeMethod[]? schemaMethods = null)
    {
        EnsureLocalBindingControlReady();
        cancellationToken.ThrowIfCancellationRequested();
        // No packet or operation has been published. An impossible declaration
        // must not enter the ambiguous-send failure path that retires the peer.
        // Read the pump ceiling outside the binding gate. A schema rediscovery
        // may add its signatures only after the current grant is known.
        var signatureCapacity = bind.Methods is { Length: > 0 } || schemaMethods is { Length: > 0 }
            ? NormalFramePayloadCapacity : 0;
        if (bind.Methods is { Length: > 0 } declared)
            EnsureBindSignaturesFit(declared.Length, signatureCapacity);
        // A user-supplied clock can fail to create the timer. Acquire no binding
        // control until the cancellation budget is fully constructed.
        using var timer = new ContractBindingTimer(RuntimeContext.TimeProvider, logger);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken, timer.Token, cancellationToken);
        var ct = timeout.Token;
        PendingContractBind pending;
        PreparedContractRoute? upgrade;
        var verifiedSchemaOwner = false;
        ulong operation;
        while (true)
        {
            // Concurrent proxy preparations share one physical Bind slot. A user clock can
            // pause during timer creation, so queue only after the budget is fully armed.
            Task settled;
            lock (_preparedBindingGate)
            {
                ct.ThrowIfCancellationRequested();
                EnsureLocalBindingControlReady();
                if (!queuePreparation || _pendingContractBind is not { QueuePreparation: true } &&
                    !(schema && (_preparedBindingReleasePending || _pendingContractBind?.Bind.Contract == bind.Contract)))
                {
                    // An unqualified same-hash Bind still selects R1 on the server. Only
                    // a retained candidate on this session can redirect a matching schema
                    // to R2. Choose and record Expected atomically with taking the Bind slot.
                    if (schema && bind.Expected == default &&
                        _preparedBindings.TryGetValue(bind.Contract, out var primary) &&
                        primary.CanaryOwner == bind.Hash && !bind.Hash.IsEmpty)
                    {
                        bind = bind with { Expected = primary.Target };
                        verifiedSchemaOwner = true;
                    }
                    upgrade = schema && canary is null
                        ? CaptureSchemaUpgradeLocked(ref bind, schemaMethods, signatureCapacity) : null;
                    // An exact promotion/upgrade already names the checked registration.
                    // A new schema otherwise requires the actual owner, even when the
                    // cached catalog predates withdrawal of a compatible predecessor.
                    if (schema && canary is null && bind.Expected == default && bind.Methods is not { Length: > 0 })
                        bind = bind with { RequireRegisteredFingerprint = true };
                    pending = new PendingContractBind(bind, queuePreparation, schema, timeout);
                    operation = BeginContractBindLocked(pending, resuming, localModule, canary, schema, upgrade);
                    break;
                }
                settled = (_bindingControlSettled ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
            // Revalidate local ownership and session control on every wake-up.
            await settled.WaitAsync(ct).ConfigureAwait(false);
        }

        try
        {
            await SendContractBindAsync(operation, bind, ct).ConfigureAwait(false);
            var ack = await pending.Completion.Task.WaitAsync(ct).ConfigureAwait(false);
            PreparedContractRoute? prior = null;
            Task? drained = null;
            lock (_preparedBindingGate)
            {
                ct.ThrowIfCancellationRequested();
                if (_versionSessionAuthority != default && _versionSessionAuthority != ack.Authority)
                    throw InvalidContractBindingFrame("Private Bind did not come from the same Session authority.");
                _versionSessionAuthority = ack.Authority;
                if (ack.Status == ContractBindStatus.Bound)
                {
                    if (!AcceptBindingIncarnationLocked(ack.BindingId))
                        return ack with { Status = ContractBindStatus.Superseded, BindingId = 0, Target = default };
                    var next = new PreparedContractRoute(this, ack);
                    if (schema && (bind.RequireRegisteredFingerprint || verifiedSchemaOwner || upgrade is not null))
                        next.CanaryOwner = bind.Hash;
                    if (canary is not null)
                    {
                        TryGetBindingLocked(ack.Contract, schema, out var source);
                        if (canary.RequiredPair is { } pair && !MatchesTypedCandidateLocked(ack.Contract, pair) ||
                            !canary.TryPublish(source, next))
                        {
                            // The primary, caller or watcher changed while the reply was
                            // in flight. Release only this grant before freeing the slot.
                            prior = next;
                            drained = next.Retire();
                            ack = ack with { Status = ContractBindStatus.Superseded, BindingId = 0, Target = default };
                        }
                        else if (!schema)
                            RememberSchemaCatalogLocked(ack.Contract, canary.Primary);
                    }
                    else if (upgrade is not null && !TryLinkRediscoveredSchema(upgrade, next))
                    {
                        // A retirement invalidated the captured subset. Never overwrite
                        // later local state. Return only the receipt from this exchange.
                        prior = next;
                        drained = next.Retire();
                        ack = ack with { Status = ContractBindStatus.Superseded, BindingId = 0, Target = default };
                    }
                    else
                    {
                        if (TryGetBindingLocked(ack.Contract, schema, out prior))
                            drained = prior.Retire();
                        if (schema)
                        {
                            (_schemaBindings ??= [])[ack.Contract] = new(next, schemaMethods ?? []);
                            if (_preparedBindings.TryGetValue(ack.Contract, out var typed))
                                RememberSchemaCatalogLocked(ack.Contract, typed);
                        }
                        else
                            _preparedBindings[ack.Contract] = next;
                    }
                }
            }
            if (drained is not null)
            {
                await drained.WaitAsync(ct).ConfigureAwait(false);
                await SendContractBindingReleaseAsync(prior!.Token, ct).ConfigureAwait(false);
            }
            return ack;
        }
        catch (Exception error) when (IsAbandonedBindingControl(error))
        {
            // The final operation has a bounded reply slot, and this connection
            // can never reuse its grants. Accepted calls still own the transport.
            throw BindingControlUnavailable();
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
            lock (_preparedBindingGate)
            {
                _pendingContractBind = null;
                SignalBindingControlSettled();
            }
            // CancelAsync never runs a registration under the binding gate.
            // Join it before disposing the private linked source.
            if (pending.Drain is { } drain)
                await drain.ConfigureAwait(false);
        }
    }

    private ulong BeginContractBindLocked(PendingContractBind pending, VersionCoordinationChange? resuming,
        SharpLinkDynamicModule? localModule, CanaryBind? canary, bool schema, PreparedContractRoute? upgrade)
    {
        canary?.Caller.ThrowIfCancellationRequested();
        var bind = pending.Bind;
        // A same-hash local replacement can prepare its own route while the old
        // caller creates its timer. Check inside the Session admission gate so
        // the old Bind cannot displace a grant published by that replacement.
        if (localModule is { State: not SharpLinkDynamicModuleState.Running })
            throw new SharpLinkException(SharpLinkErrorCode.Unavailable, "The local contract registration retired.");
        if (resuming is { } change)
        {
            if (!_versionSourceFrozen || _versionCandidate != change || bind.Contract != change.Contract ||
                bind.Expected != change.Target || bind.Hash != change.Hash)
                throw InvalidContractBindingFrame("A coordinated Bind requires the exact frozen transition.");
        }
        else if (_versionCandidate is { } candidate && candidate.Contract == bind.Contract)
        {
            throw new SharpLinkException(SharpLinkErrorCode.Unavailable, "The contract is awaiting its coordinated activation.");
        }
        else if (_versionSourceFrozen)
        {
            throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted,
                "Version activation owns the Session's binding control.");
        }
        if (_pendingContractBind is not null || _preparedBindingReleasePending)
            throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "A private Bind is already pending.");
        TryGetBindingLocked(bind.Contract, schema, out var current);
        if (current?.Candidate is not null ||
            schema && canary is null && upgrade is null && current?.Generation.Watcher is not null ||
            schema && canary is not null && (canary.RequiredPair is { } partner
                ? !MatchesTypedCandidateLocked(bind.Contract, partner)
                : _preparedBindings.TryGetValue(bind.Contract, out _)) ||
            canary is not null && !ReferenceEquals(current, canary.Primary))
            throw new SharpLinkException(SharpLinkErrorCode.Unavailable, "The current generation changed or already has a candidate.");
        // A contract ID selects one policy owner. Don't let a typed registration
        // silently take over a live schema-only watch or candidate.
        if (!schema && TryGetBindingLocked(bind.Contract, schema: true, out var discovered) &&
            (discovered.Candidate is not null || discovered.Generation.Watcher is not null))
            throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "A schema canary owns this contract.");
        var operation = checked(++_lastContractBindOperation);
        _pendingContractBind = pending;
        return operation;
    }

    internal async Task<bool> ReleasePreparedBindingAsync(long contract, CancellationToken cancellationToken,
        long? exactBindingId = null, bool schema = false)
    {
        EnsureLocalBindingControlReady();
        cancellationToken.ThrowIfCancellationRequested();
        // An owned rollback also allows one bounded activation to settle. An
        // ordinary Release still never waits behind another local control.
        var timeout = exactBindingId.HasValue ? VersionApprovalScheduler.ControlTimeout + ContractBindingTimeout : ContractBindingTimeout;
        using var timer = new CancellationTokenSource(timeout, RuntimeContext.TimeProvider);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken, timer.Token, cancellationToken);
        PreparedContractRoute route;
        PreparedContractRoute? candidate;
        PreparedContractRoute? partner = null;
        Task drained;
        while (true)
        {
            Task settled;
            lock (_preparedBindingGate)
            {
                budget.Token.ThrowIfCancellationRequested();
                EnsureLocalBindingControlReady();
                if (schema && _schemaBindings is null)
                    return false;
                // Reconciliation may only detach the route installed by its own operation.
                if (exactBindingId is { } expected &&
                    (!TryGetBindingLocked(contract, schema, out var current) || current.Token != expected))
                    return false;
                if (!_versionSourceFrozen && _pendingContractBind is null && !_preparedBindingReleasePending)
                {
                    if (schema)
                    {
                        if (!_schemaBindings!.Remove(contract, out var discovered))
                            return false;
                        route = discovered.Route;
                    }
                    else if (!_preparedBindings.Remove(contract, out route!))
                        return false;
                    candidate = route.Candidate;
                    drained = route.Retire();
                    if (candidate is not null)
                    {
                        route.Generation.Keep(route);
                        drained = Task.WhenAll(drained, candidate.Retire());
                        if (!schema && SchemaOnPrimaryLocked(contract, route) is { } full &&
                            full.Route.Candidate?.Target == candidate.Target)
                        {
                            partner = CommitSchemaPartner(full, promote: false);
                            drained = Task.WhenAll(drained, partner.Retire());
                        }
                    }
                    _preparedBindingReleasePending = true;
                    break;
                }
                if (!exactBindingId.HasValue)
                    throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted,
                        "A private binding control is already pending.");
                settled = (_bindingControlSettled ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
            // Recheck the exact grant and the current control owner after wake-up:
            // another ordinary Bind may have started when activation finished.
            await settled.WaitAsync(budget.Token).ConfigureAwait(false);
        }

        try
        {
            await drained.WaitAsync(budget.Token).ConfigureAwait(false);
            await SendContractBindingReleaseAsync(route.Token, budget.Token).ConfigureAwait(false);
            if (candidate is not null)
                await SendContractBindingReleaseAsync(candidate.Token, budget.Token).ConfigureAwait(false);
            if (partner is not null)
                await SendContractBindingReleaseAsync(partner.Token, budget.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception error) when (IsAbandonedBindingControl(error))
        {
            throw BindingControlUnavailable();
        }
        catch (Exception error)
        {
            NotifyDisconnected(error);
            throw;
        }
        finally
        {
            lock (_preparedBindingGate)
            {
                _preparedBindingReleasePending = false;
                SignalBindingControlSettled();
            }
        }
    }

    // Caller owns _preparedBindingGate; continuations must never run inside it.
    private void SignalBindingControlSettled()
    {
        var settled = _bindingControlSettled;
        _bindingControlSettled = null;
        settled?.TrySetResult();
    }

    internal bool TryEnqueuePreparedRequest(PreparedContractRoute route, IRpcByteBufferWriter writer,
        bool observeEmission, CancellationToken ct, IRequestEmissionFailureObserver? observer,
        out ValueTask emission, out Exception? rejection, bool useInputHeadReceipt = false,
        IFrameFlushCompletion? directCompletion = null, RpcDeadline deadline = default)
    {
        while (!route.TryEnter(this))
        {
            if (TryRetargetUnpublishedRequest(route, writer, ct, deadline, out var kept, out rejection))
            {
                route = kept;
                continue;
            }
            emission = default;
            return false;
        }
        try
        {
            if (!observeEmission && observer is null && directCompletion is null)
            {
                emission = default;
                return TryEnqueueUnobservedFrame(writer, out rejection);
            }
            return TryEnqueuePreparedFrame(writer, observeEmission, ct, observer, out emission, out rejection,
                useInputHeadReceipt, directCompletion);
        }
        finally { route.Leave(); }
    }

    // Called only after failed append admission, outside all gates. The request
    // prefix remains plain even with compression. BindAck routes have unique
    // slots, so recover the exact method on this rare path without carrying
    // another index through every send or re-running any serializer.
    internal bool TryRetargetUnpublishedRequest(PreparedContractRoute prior, IRpcByteBufferWriter writer,
        CancellationToken ct, RpcDeadline deadline, out PreparedContractRoute kept, out Exception? rejection)
    {
        try
        {
            kept = prior.RequireKeptRoute(this);
            var frame = writer.WrittenSpan;
            var type = (ProtocolV2FrameType)frame[1];
            var offset = ProtocolV3Constants.HeaderBytes + (type == ContractBindingWire.OneWayInputRequest ? 1 : 0);
            var prefix = frame.Slice(offset, ProtocolV3Constants.RequestPrefixBytes);
            var original = BinaryPrimitives.ReadUInt64LittleEndian(prefix);
            if (ContractBindingWire.IsRequestFrame(type) && prior.Acknowledgement.Routes is { } routes)
            {
                foreach (var method in routes)
                {
                    if (method.RouteId.RawValue != original)
                        continue;
                    var replacement = kept.GetRouteId(method.MethodId);
                    BinaryPrimitives.WriteUInt64LittleEndian(prefix, replacement.RawValue);
                    ct.ThrowIfCancellationRequested();
                    if (deadline.HasValue && deadline.IsExpired(RuntimeContext.TimeProvider))
                        throw new SharpLinkException(SharpLinkErrorCode.DeadlineExceeded, "The call deadline expired.");
                    rejection = null;
                    return true;
                }
            }
            throw new SharpLinkException(SharpLinkErrorCode.Unavailable, "The request has no matching method grant.");
        }
        catch (Exception failure)
        {
            kept = null!;
            rejection = ReturnRejectedWriter(writer, failure);
            return false;
        }
    }

    private static SharpLinkException BindingControlUnavailable() =>
        new(SharpLinkErrorCode.Unavailable, "The connection is draining and cannot prepare a private binding.");

    private void EnsureLocalBindingControlReady()
    {
        EnsureBindingRetirementPhase(RpcSessionRole.Client);
        if (IsDraining)
            throw BindingControlUnavailable();
    }

    private bool IsAbandonedBindingControl(Exception error) => IsDraining &&
        error is OperationCanceledException or OutboundFramePhaseException { Phase: RpcSessionProtocolPhase.Draining };

    // MarkDraining holds the same gate used for admission and grant publication.
    private void DrainPendingContractBindLocked()
    {
        if (_pendingContractBind is { Drain: null } pending)
        {
            if (!pending.Completion.Task.IsCompleted)
                _retiredContractBind = new(pending.Bind);
            pending.Drain = pending.Budget.CancelAsync();
        }
        SignalBindingControlSettled();
    }

    internal void OnContractBindAck(ulong operation, ReadOnlySequence<byte> payload)
    {
        var ack = ContractBindingWire.ReadAck(payload);
        lock (_preparedBindingGate)
        {
            EnsureBindingRetirementPhase(RpcSessionRole.Client);
            var retiring = IsDraining;
            var declaration = retiring ? _retiredContractBind?.Bind : _pendingContractBind?.Bind;
            if (declaration is not { } bind || _lastContractBindOperation != operation ||
                bind.Contract != ack.Contract || bind.Hash != ack.Hash ||
                (ack.Status == ContractBindStatus.Bound && bind.Expected != default && ack.Target != bind.Expected) ||
                (_versionSessionAuthority != default && _versionSessionAuthority != ack.Authority))
                throw InvalidContractBindingFrame("Private Bind acknowledgement does not match its outstanding operation.");
            if (bind.Methods is { Length: > 0 } methods)
                new HandshakeBinding(bind, methods, Required: false).Verify(ack);
            if (retiring)
            {
                _retiredContractBind = null;
                return;
            }
            if (!_pendingContractBind!.Completion.TrySetResult(ack))
                throw InvalidContractBindingFrame("Duplicate private Bind acknowledgement.");
        }
    }

    internal void OnPreparedBindingInvalidated(ReadOnlySequence<byte> payload)
    {
        EnsureBindingRetirementPhase(RpcSessionRole.Client);
        Span<long> tokens = stackalloc long[ContractBindingWire.BindingLimit];
        var count = ContractBindingWire.ReadInvalidated(payload, tokens);
        lock (_preparedBindingGate)
        {
            foreach (var token in tokens[..count])
                MarkPreparedBindingRetiredThrough(ContractBindingWire.SlotIndex(token), ContractBindingWire.Incarnation(token));
            RetirePreparedRoutes();
        }
    }

    // A registry cut can reach the peer before the original BindAck.
    // Reuse also confirms that earlier incarnations are closed even if
    // the lightweight invalidation notice is still in flight.
    private bool AcceptBindingIncarnationLocked(long token)
    {
        if (IsPreparedBindingRetired(token))
            return false;
        var incarnation = ContractBindingWire.Incarnation(token);
        if (incarnation > 1)
        {
            MarkPreparedBindingRetiredThrough(ContractBindingWire.SlotIndex(token), incarnation - 1);
            RetirePreparedRoutes();
        }
        return true;
    }

    private void MarkPreparedBindingRetiredThrough(int slot, uint incarnation)
    {
        var retired = _preparedBindingRetiredThrough;
        if (retired is null || slot >= retired.Length)
        {
            var capacity = Math.Min(ContractBindingWire.BindingLimit,
                Math.Max(slot + 1, (retired?.Length ?? 2) * 2));
            Array.Resize(ref retired, capacity);
            _preparedBindingRetiredThrough = retired;
        }
        retired[slot] = Math.Max(retired[slot], incarnation);
    }

    private void RetirePreparedRoutes()
    {
        // Dictionary removal does not invalidate enumeration. Closing the
        // append gate never joins old calls or blocks the receive loop.
        foreach (var (contract, route) in _preparedBindings)
            ReconcileGenerationLocked(contract, route);
        if (_schemaBindings is not { } bindings)
            return;
        foreach (var (contract, entry) in bindings)
            ReconcileGenerationLocked(contract, entry.Route, entry);
    }

    private void CloseSchemaBindings()
    {
        lock (_preparedBindingGate)
        {
            _retiredContractBind = null;
            if (_schemaBindings is not { } bindings)
                return;
            foreach (var entry in bindings.Values)
            {
                if (entry.Route.Candidate is { } candidate)
                    _ = candidate.Retire();
                _ = entry.Route.Retire();
            }
            _schemaBindings = null;
        }
    }

    private bool IsPreparedBindingRetired(long token) =>
        _preparedBindingRetiredThrough is { } retired &&
        (uint)ContractBindingWire.SlotIndex(token) < (uint)retired.Length &&
        ContractBindingWire.Incarnation(token) <= retired[ContractBindingWire.SlotIndex(token)];

    internal ValueTask SendBindingInvalidationsAsync(ReadOnlyMemory<long> tokens, CancellationToken ct)
    {
        EnsureBindingRetirementPhase(RpcSessionRole.Server);
        return SendContractBindingControlAsync(ContractBindingWire.Invalidated, 0, default, default, ct, retired: tokens);
    }

    private void EnsureBindingRetirementPhase(RpcSessionRole role)
    {
        if (Role != role || ProtocolPhase is not (RpcSessionProtocolPhase.Ready or RpcSessionProtocolPhase.Draining) ||
            NegotiatedOptions?.ProtocolMinorVersion != ContractBindingWire.Minor)
            throw InvalidContractBindingFrame("Private retirement requires a compatible physical Session.");
    }

    internal ValueTask SendContractBindAckAsync(ulong operation, ContractBindAck ack, CancellationToken ct)
    {
        EnsureServerBindingControl();
        if (!HasServerControlReply(ContractBindingWire.BindAck))
            throw InvalidContractBindingFrame("BindAck requires a registered server reply.");
        return SendContractBindingControlAsync(ContractBindingWire.BindAck, operation, default, ack, ct);
    }

    private ValueTask SendContractBindAsync(ulong operation, ContractBind bind, CancellationToken ct)
        => SendContractBindingControlAsync(ContractBindingWire.Bind, operation, bind, default, ct);

    private ValueTask SendContractBindingReleaseAsync(long token, CancellationToken ct)
        => IsDraining ? ValueTask.CompletedTask :
            SendContractBindingControlAsync(ContractBindingWire.Release, 0, default, default, ct, token);

    private ValueTask SendContractBindingControlAsync(ProtocolV2FrameType type, ulong operation,
        ContractBind bind, ContractBindAck ack, CancellationToken ct, long retiredToken = 0,
        ReadOnlyMemory<long> retired = default)
    {
        var writer = RentFrameWriter();
        var ownsWriter = true;
        try
        {
            using (writer.BeginPacketScope(type, ProtocolV2FrameFlags.None, operation))
            {
                if (type == ContractBindingWire.Bind)
                    ContractBindingWire.WriteBind(writer, bind);
                else if (type == ContractBindingWire.Release)
                    ContractBindingWire.WriteRelease(writer, retiredToken);
                else if (type == ContractBindingWire.Invalidated)
                    ContractBindingWire.WriteInvalidated(writer, retired.Span);
                else
                    ContractBindingWire.WriteAck(writer, ack);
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

    internal void EnsureContractBindingReady(RpcSessionRole role)
    {
        if (Role != role || ProtocolPhase != RpcSessionProtocolPhase.Ready ||
            NegotiatedOptions?.ProtocolMinorVersion != ContractBindingWire.Minor)
            throw InvalidContractBindingFrame("Private Bind requires a compatible Ready physical Session.");
    }

    internal static SharpLinkException InvalidContractBindingFrame(string reason) =>
        new SharpLinkProtocolViolationException(ProtocolViolationReason.ProtocolState, reason);

    private sealed class PendingContractBind(ContractBind bind, bool queuePreparation, bool schema,
        CancellationTokenSource budget)
    {
        internal CancellationTokenSource Budget { get; } = budget;
        internal Task? Drain { get; set; }
        internal bool QueuePreparation { get; } = queuePreparation;
        internal bool Schema { get; } = schema;
        internal ContractBind Bind { get; } = bind;
        internal TaskCompletionSource<ContractBindAck> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
