namespace SharpLink.Runtime;

// Each registration is distinct, even when a stopped watch is restarted with the same router.
internal sealed class CanaryWatch(ISharpLinkGenerationRouter router)
{
    internal ISharpLinkGenerationRouter Router { get; } = router;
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

    // Watch changes and candidate publication share the session binding gate.
    internal CanaryWatch? Watcher { get; set; }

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

    internal void SetGenerationWatch(long contract, ISharpLinkGenerationRouter? router)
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
            primary.Generation.Watcher = router is null ? null : new CanaryWatch(router);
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

    // A broadcast can precede the watch worker. A locally watched existing
    // grant may still dispatch to its original target while the candidate is
    // checked. Only a successful signature-checked Bind can route to the peer's
    // new fingerprint. Never use this exception to establish a fresh grant.
    internal bool HasPinnedSchemaGeneration(long contract, RpcHash128 declared, RpcHash128 advertised)
    {
        lock (_preparedBindingGate)
        {
            if (_schemaBindings is not { } schemas || !schemas.TryGetValue(contract, out var entry))
                return false;
            var route = entry.Route;
            return !advertised.IsEmpty && route.Hash == declared && route.IsOpenOn(this) &&
                (route.Candidate is null && route.Generation.Watcher is not null ||
                 entry.VerifiedOwner == advertised || route.CanaryOwner == advertised);
        }
    }

    // The session owns the exchange. The caller and watch can revoke only its publication.
    internal sealed class CanaryBind(PreparedContractRoute primary, ISharpLinkGenerationRouter router,
        CanaryWatch? watch, CancellationToken caller, RpcHash128 owner)
    {
        internal PreparedContractRoute Primary { get; } = primary;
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

    internal async ValueTask<bool> PrepareCanaryAsync(ObservedVersionTarget observed,
        ISharpLinkGenerationRouter router, CancellationToken ct, PreparedContractRoute primary,
        HandshakeMethod[] signatures, CanaryWatch? watch = null, bool schema = false)
    {
        lock (_preparedBindingGate)
        {
            ct.ThrowIfCancellationRequested();
            if (_versionSessionAuthority != observed.Authority ||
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
        if (schema && signatures.Length == 0 || signatures.Length > ContractBindingWire.MaxMethodRoutes ||
            ContractBindingWire.AckBytes + signatures.Length * ContractBindingWire.MethodRouteBytes > NegotiatedMaxFramePayloadBytes)
            return false;
        var bind = new ContractBind(observed.Contract, primary.Hash, observed.Target) { Methods = signatures };
        var candidate = new CanaryBind(primary, router, watch, ct, observed.Hash);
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
        EnsureContractBindingReady(RpcSessionRole.Client);
        using var timer = new CancellationTokenSource(ContractBindingTimeout, RuntimeContext.TimeProvider);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken, timer.Token);
        PreparedContractRoute retiring;
        long schemaToken = 0;
        Task drained;
        lock (_preparedBindingGate)
        {
            ct.ThrowIfCancellationRequested();
            var schemaOnly = !_preparedBindings.TryGetValue(contract, out var primary);
            if (schemaOnly && !TryGetBindingLocked(contract, schema: true, out primary) ||
                primary.Candidate is not { } candidate)
                return false;
            if (_versionSourceFrozen || _versionCandidate is not null || _pendingContractBind is not null ||
                _preparedBindingReleasePending)
                throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "Session binding control is busy.");
            _preparedBindingReleasePending = true;
            var keep = promote ? candidate : primary;
            retiring = promote ? primary : candidate;
            primary.Generation.Watcher = null;
            // A full schema receipt can coexist with a generated subset. Close only the
            // departing primary's receipt. A newer document may already be bound to R2.
            Task? schemaDrained = null;
            if (!schemaOnly && promote && _schemaBindings is { } bindings &&
                bindings.TryGetValue(contract, out var schema) && schema.Route.Target == retiring.Target)
            {
                bindings.Remove(contract);
                schemaToken = schema.Route.Token;
                schemaDrained = schema.Route.Retire();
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

        // The local cut is irreversible. Complete this release under the
        // session's own deadline, even if the caller cancels after the cut.
        try
        {
            await drained.WaitAsync(budget.Token).ConfigureAwait(false);
            if (schemaToken != 0)
                await SendContractBindingReleaseAsync(schemaToken, budget.Token).ConfigureAwait(false);
            await SendContractBindingReleaseAsync(retiring.Token, budget.Token).ConfigureAwait(false);
            return true;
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
