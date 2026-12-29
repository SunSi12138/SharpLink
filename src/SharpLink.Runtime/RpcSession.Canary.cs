namespace SharpLink.Runtime;

// One local wakeup per opted-in client. A session can signal it without
// retaining the client, invoking callbacks or publishing a remote catalog event.
internal sealed class CanarySignal
{
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Task Changed => Volatile.Read(ref _changed).Task;

    internal void Pulse() => Interlocked.Exchange(ref _changed,
        new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
}

// Each registration is distinct, even when a stopped watch is restarted with the same router.
internal sealed class CanaryWatch(ISharpLinkGenerationRouter router, CanarySignal signal)
{
    internal ISharpLinkGenerationRouter Router { get; } = router;
    internal CanarySignal Signal { get; } = signal;

    // Owned exclusively by the client's single catalog worker. Replacing
    // this watch starts a new observation without retaining a session.
    internal long? InventoryFullAt { get; set; }
    internal bool RetryPending { get; set; }
}

// Sites hold weak references to this stable handle. Promotion changes the
// binding visible to existing proxies without pinning any old session.
internal sealed class PreparedGeneration(PreparedContractRoute primary)
{
    internal sealed record Selection(PreparedContractRoute Primary, PreparedContractRoute? Candidate,
        ISharpLinkGenerationRouter? Router)
    {
        internal PreparedContractRoute Select(long methodId, SharpLinkMetadata? metadata)
        {
            if (Candidate is not { } candidate)
                return Primary;
            var context = new SharpLinkGenerationContext(Primary.Acknowledgement.Contract,
                methodId, metadata, Primary.Target.Publication, candidate.Target.Publication);
            return Router!.UseCanary(in context) ? candidate : Primary;
        }
    }

    private volatile Selection _selection = new(primary, null, null);

    // Only opted-in generations need this state. The last verified owner
    // remains known after a local rollback or discard until this grant retires.
    private sealed class Rollout
    {
        internal CanaryWatch? Watcher;
        internal RpcHash128 VerifiedOwner;
    }

    private Rollout? _rollout;
    internal RpcHash128 VerifiedOwner => _rollout?.VerifiedOwner ?? default;

    // Catalog continuity for a previously validated view only. This supplies
    // neither a candidate route nor permission to bind a stale document.
    internal void RememberCatalogOwner(RpcHash128 owner) => (_rollout ??= new()).VerifiedOwner = owner;

    internal CanaryWatch? Watcher
    {
        get => _rollout?.Watcher;
        set
        {
            if (value is not null || _rollout is not null)
                (_rollout ??= new()).Watcher = value;
        }
    }

    internal PreparedContractRoute Primary => _selection.Primary;
    internal PreparedContractRoute? Candidate => _selection.Candidate;

    // Resolve the physical session and both possible targets from one publication.
    // The selected route still has to enter its own append gate before sending.
    internal Selection? ReadOpenSelectionOn(RpcSession session)
    {
        var current = _selection;
        while (!current.Primary.IsOpenOn(session))
        {
            // Keep publishes the successor before closing the old append gate.
            var latest = _selection;
            if (ReferenceEquals(current, latest))
                return null;
            current = latest;
        }
        return current;
    }

    // Only the session binding control owner writes these snapshots.
    internal void Stage(PreparedContractRoute candidate, ISharpLinkGenerationRouter router)
    {
        candidate.ShareGeneration(this);
        RememberCatalogOwner(candidate.CanaryOwner);
        candidate.Sampler = router is SharpLinkHealthGenerationRouter health ? new CanarySampler(health) : null;
        _selection = new(Primary, candidate, router);
    }

    internal void Keep(PreparedContractRoute route)
    {
        if (Candidate is { } candidate)
            candidate.Sampler = null;
        _selection = new(route, null, null);
    }
}

internal sealed partial class PreparedContractRoute
{
    private PreparedGeneration? _generation;
    internal volatile CanarySampler? Sampler;
    internal PreparedGeneration Generation => Volatile.Read(ref _generation) ?? CreateGeneration();
    internal PreparedContractRoute? Candidate => Volatile.Read(ref _generation)?.Candidate;
    // Only an explicitly bound candidate carries its observed server fingerprint.
    // The receipt's Hash echoes the client declaration, which may be an older subset.
    internal RpcHash128 CanaryOwner { get; set; }

    private PreparedGeneration CreateGeneration()
    {
        var generation = new PreparedGeneration(this);
        return Interlocked.CompareExchange(ref _generation, generation, null) ?? generation;
    }

    internal void ShareGeneration(PreparedGeneration generation) => Volatile.Write(ref _generation, generation);
}

internal sealed partial class RpcSession
{
    internal PreparedContractRoute CaptureGenerationSource(long contract, out HandshakeMethod[]? schemaMethods)
    {
        lock (_preparedBindingGate)
        {
            if (_preparedBindings.TryGetValue(contract, out var typed))
            {
                schemaMethods = null;
                return typed;
            }
            var route = CapturePreparedRouteLocked(contract, schema: true);
            schemaMethods = _schemaBindings![contract].Methods;
            return route;
        }
    }

    internal void SetGenerationWatch(long contract, ISharpLinkGenerationRouter? router, CanarySignal signal)
    {
        lock (_preparedBindingGate)
        {
            if (!_preparedBindings.TryGetValue(contract, out var primary))
            {
                primary = CapturePreparedRouteLocked(contract, schema: true);
                if (router is not null && _pendingContractBind?.Bind.Contract == contract &&
                    primary.Generation.Watcher is null)
                    throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "A binding is pending for this contract.");
            }
            primary.Generation.Watcher = router is null ? null : new CanaryWatch(router, signal);
        }
    }

    internal List<(long Contract, CanaryWatch Watch)>? GetGenerationWatches()
    {
        List<(long, CanaryWatch)>? watches = null;
        lock (_preparedBindingGate)
        {
            foreach (var (contract, route) in _preparedBindings)
                if (route.Generation.Watcher is { } watch && route.Candidate is null)
                    (watches ??= []).Add((contract, watch));
            if (_schemaBindings is { } schemas)
                foreach (var (contract, entry) in schemas)
                    if (entry.Route.Generation.Watcher is { } watch && entry.Route.Candidate is null)
                        (watches ??= []).Add((contract, watch));
        }
        return watches;
    }

    // A catalog change alone does not revoke a watched grant. A previous
    // candidate may still await invalidation, or a second Bind may be full.
    // Neither affects the live primary or permits routing to an unbound peer.
    private static bool TracksCatalog(PreparedContractRoute owner, RpcHash128 advertised)
        => owner.Generation.Watcher is not null || owner.CanaryOwner == advertised ||
           owner.Generation.VerifiedOwner == advertised;

    // The caller has already validated this view on the original generation.
    // Recheck its own declaration, registration and lifetime before consulting
    // the policy owner. The owner's grants never enter the view's selection.
    internal bool HasPinnedSchemaGeneration(long contract, RpcHash128 declared, RpcHash128 advertised,
        PreparedGeneration pin)
    {
        lock (_preparedBindingGate)
        {
            var route = pin.Primary;
            if (advertised.IsEmpty || route.Hash != declared || !route.IsOpenOn(this))
                return false;
            var hasTyped = _preparedBindings.TryGetValue(contract, out var typed);
            var shared = hasTyped && ReferenceEquals(typed, route);
            if (!shared && (!TryGetBindingLocked(contract, schema: true, out var full) || !ReferenceEquals(full, route)))
                return false;

            return TracksCatalog(route, advertised) ||
                !shared && hasTyped && typed.Target == route.Target && typed.IsOpenOn(this) &&
                TracksCatalog(typed, advertised);
        }
    }

    // The session owns the exchange. The caller and watch can revoke only its publication.
    internal sealed class CanaryBind(PreparedContractRoute primary, ISharpLinkGenerationRouter router,
        CanaryWatch? watch, CancellationToken caller, RpcHash128 owner, PreparedContractRoute? requiredPair)
    {
        internal PreparedContractRoute Primary { get; } = primary;
        internal PreparedContractRoute? RequiredPair { get; } = requiredPair;
        internal CancellationToken Caller { get; } = caller;
        internal bool Published { get; private set; }

        // Called under _preparedBindingGate, also held when checking the outcome after cancellation.
        internal bool TryPublish(PreparedContractRoute? current, PreparedContractRoute candidate)
        {
            if (!ReferenceEquals(current, Primary) ||
                (watch is not null && !ReferenceEquals(watch, Primary.Generation.Watcher)) ||
                Caller.IsCancellationRequested)
                return false;
            candidate.CanaryOwner = owner;
            Primary.Generation.Stage(candidate, router);
            Published = true;
            return true;
        }
    }

    private async ValueTask<bool> PrepareSingleGenerationAsync(ObservedVersionTarget observed,
        ISharpLinkGenerationRouter router, CancellationToken ct, PreparedContractRoute primary,
        HandshakeMethod[] signatures, CanaryWatch? watch, bool schema, PreparedContractRoute? requiredPair = null)
    {
        lock (_preparedBindingGate)
        {
            ct.ThrowIfCancellationRequested();
            if (_versionSessionAuthority != observed.Authority ||
                requiredPair is not null && !MatchesTypedCandidateLocked(observed.Contract, requiredPair) ||
                !TryGetBindingLocked(observed.Contract, schema, out var current) || !ReferenceEquals(current, primary) ||
                !primary.IsOpenOn(this) || observed.Target.Publication <= primary.Target.Publication)
                return false;
            if (watch is not null && (!ReferenceEquals(primary.Generation.Watcher, watch) || primary.Candidate is not null))
                return false;
            if (primary.Candidate is { } existing)
            {
                if (existing.Target != observed.Target)
                    return false;
                primary.Generation.Stage(existing, router);
                return true;
            }
        }

        // Reuse the client's declaration even when several successive additive
        // publications have changed the server's assembly-level hash.
        if (schema && signatures.Length == 0 ||
            !ContractBindingWire.FitsColdBind(signatures.Length, NormalFramePayloadCapacity) ||
            ContractBindingWire.AckBytes + signatures.Length * ContractBindingWire.MethodRouteBytes > NegotiatedMaxFramePayloadBytes)
            return false;
        var bind = new ContractBind(observed.Contract, primary.Hash, observed.Target) { Methods = signatures };
        var candidate = new CanaryBind(primary, router, watch, ct, observed.Hash, requiredPair);
        // Once the slot is acquired, only the session lifetime and its bounded Bind timer
        // can interrupt the exchange. A cancelled waiter need not wait for a late grant.
        var exchange = PrepareContractBindingAsync(bind, CancellationToken.None, canary: candidate, schema: schema);
        try
        {
            var ack = await exchange.WaitAsync(ct).ConfigureAwait(false);
            if (ack.Status == ContractBindStatus.Bound)
                return true;
            ct.ThrowIfCancellationRequested();
            return false;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            lock (_preparedBindingGate)
            {
                // If publication won, cancellation cannot undo a visible routing decision.
                if (candidate.Published)
                    return true;
            }
            _ = ObserveCancelledCanaryAsync(exchange);
            throw;
        }
    }

    private static async Task ObserveCancelledCanaryAsync(Task exchange)
    {
        // The exchange itself reports transport failures and settles binding control.
        await exchange.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    internal async ValueTask<bool> FinishCanaryAsync(long contract, bool promote, CancellationToken ct)
    {
        EnsureLocalBindingControlReady();
        PreparedContractRoute? expected = null;
        while (true)
        {
            // Arm outside the gate. An overlapping or late schema Bind has its
            // own budget and must not consume the irreversible release budget.
            using var timer = new CancellationTokenSource(ContractBindingTimeout, RuntimeContext.TimeProvider);
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken, timer.Token);
            long retiringToken = 0;
            long schemaToken = 0;
            Task? drained = null;
            SchemaBinding? prepare = null;
            Task? settled = null;
            lock (_preparedBindingGate)
            {
                ct.ThrowIfCancellationRequested();
                EnsureLocalBindingControlReady();
                var schemaOnly = !_preparedBindings.TryGetValue(contract, out var primary);
                if (schemaOnly && !TryGetBindingLocked(contract, schema: true, out primary) ||
                    primary.Candidate is not { } candidate ||
                    expected is not null && !ReferenceEquals(expected, candidate))
                    return false;
                expected = candidate;
                var partner = schemaOnly ? null : SchemaOnPrimaryLocked(contract, primary);
                if (_pendingContractBind is { Schema: true } pending && pending.Bind.Contract == contract)
                {
                    settled = (_bindingControlSettled ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                }
                else if (_versionSourceFrozen || _versionCandidate is not null || _pendingContractBind is not null ||
                         _preparedBindingReleasePending)
                    throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "Session binding control is busy.");
                else if (promote && partner is not null && partner.Route.Candidate is null)
                    prepare = partner;
                else
                {
                    if (partner?.Route.Candidate is { } alternate && alternate.Target != candidate.Target)
                        return false;
                    budget.Token.ThrowIfCancellationRequested();
                    _preparedBindingReleasePending = true;
                    var retiring = promote ? primary : candidate;
                    retiringToken = retiring.Token;
                    var keep = promote ? candidate : primary;
                    primary.Generation.Watcher = null;
                    Task? schemaDrained = null;
                    if (partner?.Route.Candidate is not null)
                    {
                        var removed = CommitSchemaPartner(partner, promote);
                        schemaToken = removed.Token;
                        schemaDrained = removed.Retire();
                    }
                    primary.Generation.Keep(keep);
                    if (schemaOnly)
                        _schemaBindings![contract].Route = keep;
                    else
                        _preparedBindings[contract] = keep;
                    drained = retiring.Retire();
                    if (schemaDrained is not null)
                        drained = Task.WhenAll(drained, schemaDrained);
                }
            }

            if (drained is not null)
                return await ReleaseCanaryCutAsync(drained, schemaToken, retiringToken, budget.Token).ConfigureAwait(false);

            // A view may have appeared after preparation. Keep both old grants
            // live during this exact Bind and revalidate ownership at the cut.
            if (settled is not null)
            {
                await settled.WaitAsync(ct).ConfigureAwait(false);
                continue;
            }
            try
            {
                if (!await PrepareSchemaPartnerAsync(contract, expected, prepare!, ct).ConfigureAwait(false))
                    return false;
            }
            catch (SharpLinkException error) when (error.Code is SharpLinkErrorCode.ResourceExhausted or
                SharpLinkErrorCode.Unavailable)
            {
                // A watch may have started or published this very same grant
                // between leaving the gate and acquiring the Bind slot. Only
                // join that race, never retry an unrelated rejection.
                lock (_preparedBindingGate)
                {
                    var joining = _pendingContractBind is { Schema: true } pending &&
                        pending.Bind.Contract == contract && pending.Bind.Expected == expected.Target;
                    if (!MatchesTypedCandidateLocked(contract, expected) ||
                        (!joining && prepare!.Route.Candidate?.Target != expected.Target))
                        throw;
                }
            }
        }
    }

    private async ValueTask<bool> ReleaseCanaryCutAsync(Task drained, long schemaToken, long retiringToken,
        CancellationToken budget)
    {
        // The local cut is irreversible. Complete this release under the
        // session's own deadline, even if the caller cancels after the cut.
        try
        {
            await drained.WaitAsync(budget).ConfigureAwait(false);
            if (schemaToken != 0)
                await SendContractBindingReleaseAsync(schemaToken, budget).ConfigureAwait(false);
            await SendContractBindingReleaseAsync(retiringToken, budget).ConfigureAwait(false);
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

    private void ReconcileGenerationLocked(long contract, PreparedContractRoute route, SchemaBinding? schema = null)
    {
        var retirePrimary = IsPreparedBindingRetired(route.Token);
        if (route.Candidate is { } candidate)
        {
            if (IsPreparedBindingRetired(candidate.Token))
            {
                route.Generation.Keep(route);
                _ = candidate.Retire();
                // R3 may have been advertised while R2 still occupied this
                // watch. Reinspect inventory when the slot actually opens.
                if (!retirePrimary)
                    route.Generation.Watcher?.Signal.Pulse();
            }
            else if (retirePrimary)
            {
                // Only locally opted-in, successfully bound candidates can
                // survive withdrawal of the primary. No unsolicited route is adopted.
                route.Generation.Keep(candidate);
                if (schema is null)
                    _preparedBindings[contract] = candidate;
                else
                    schema.Route = candidate;
                _ = route.Retire();
                candidate.Generation.Watcher?.Signal.Pulse();
                return;
            }
        }
        if (!retirePrimary)
            return;
        _ = route.Retire();
        if (schema is null)
            _preparedBindings.Remove(contract);
        else
            _schemaBindings!.Remove(contract);
    }
}
