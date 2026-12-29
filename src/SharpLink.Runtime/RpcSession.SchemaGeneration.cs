namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    // A generated client may know only a subset of the discovered methods.
    // Prepare the complete independent grant on the candidate, but keep the
    // view on its original grant until the typed owner's promotion commits.
    private sealed class HoldSchemaPrimary : ISharpLinkGenerationRouter
    {
        internal static readonly HoldSchemaPrimary Instance = new();
        public bool UseCanary(in SharpLinkGenerationContext context) => false;
    }

    // Removing a dynamic proxy leaves a scalar receipt for version coordination.
    // Retire it only when a local rollout needs the independent view on that
    // same target. Never borrow the old proxy's signature list or candidate.
    internal async ValueTask<bool> PrepareCanaryAfterProxyRemovalAsync(ObservedVersionTarget observed,
        ISharpLinkGenerationRouter router, CancellationToken ct, PreparedContractRoute typed,
        CanaryWatch? watch, Func<long, bool> hasRegisteredProxy)
    {
        ct.ThrowIfCancellationRequested();
        if (observed.Target.Publication <= typed.Target.Publication)
            return false;

        var contract = observed.Contract;
        PreparedContractRoute primary;
        HandshakeMethod[] methods;
        using (var timer = new CancellationTokenSource(ContractBindingTimeout, RuntimeContext.TimeProvider))
        using (var budget = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken, timer.Token))
        {
            Task drained;
            lock (_versionCoordinationGate)
            {
                lock (_preparedBindingGate)
                {
                    ct.ThrowIfCancellationRequested();
                    if (observed.Authority != _versionSessionAuthority ||
                        !_preparedBindings.TryGetValue(contract, out var current) || !ReferenceEquals(current, typed) ||
                        !typed.IsOpenOn(this) || typed.Candidate is not null ||
                        watch is not null && !ReferenceEquals(typed.Generation.Watcher, watch) ||
                        SchemaOnPrimaryLocked(contract, typed) is not { } schema || schema.Methods.Length == 0 ||
                        !schema.Route.IsOpenOn(this) || schema.Route.Candidate is not null ||
                        schema.Route.Generation.Watcher is not null || hasRegisteredProxy(contract))
                        return false;
                    if (_versionCoordinationScope is not null || _incomingVersionOffer is not null ||
                        _versionSourceFrozen || _versionCandidate is not null || _versionTargetDeclaration is not null ||
                        _pendingContractBind is not null || _preparedBindingReleasePending)
                        throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "Session binding control is busy.");

                    budget.Token.ThrowIfCancellationRequested();
                    primary = schema.Route;
                    methods = schema.Methods;
                    primary.Generation.Watcher = typed.Generation.Watcher;
                    typed.Generation.Watcher = null;
                    _preparedBindings.Remove(contract);
                    _preparedBindingReleasePending = true;
                    drained = typed.Retire();
                }
            }
            // The cut is final even if the caller cancels. Release first so a
            // two-slot peer has room for the view's own exact candidate Bind.
            await ReleaseCanaryCutAsync(drained, 0, typed.Token, budget.Token).ConfigureAwait(false);
        }

        return await PrepareSingleGenerationAsync(observed, router, ct, primary, methods, watch, schema: true)
            .ConfigureAwait(false);
    }

    private bool MatchesTypedCandidateLocked(long contract, PreparedContractRoute candidate)
        => _preparedBindings.TryGetValue(contract, out var primary) && ReferenceEquals(primary.Candidate, candidate);

    private SchemaBinding? SchemaOnPrimaryLocked(long contract, PreparedContractRoute primary)
        => _schemaBindings is { } bindings && bindings.TryGetValue(contract, out var item) &&
           item.Route.Target == primary.Target ? item : null;

    // The independent primary and the typed candidate can arrive in either
    // order. Preserve the catalog match even if the partner Bind is full and
    // the typed receipt is later replaced or released. Only another exact
    // Bind can add methods or let this view dispatch to the candidate.
    private void RememberSchemaCatalogLocked(long contract, PreparedContractRoute typed)
    {
        if (SchemaOnPrimaryLocked(contract, typed) is { } schema && typed.IsOpenOn(this) &&
            schema.Route.IsOpenOn(this) && !typed.Generation.VerifiedOwner.IsEmpty)
            schema.Route.Generation.RememberCatalogOwner(typed.Generation.VerifiedOwner);
    }

    private ValueTask<bool> PrepareSchemaPartnerAsync(long contract, PreparedContractRoute candidate,
        SchemaBinding schema, CancellationToken ct)
    {
        var observed = new ObservedVersionTarget(candidate.Acknowledgement.Authority, contract,
            candidate.CanaryOwner, candidate.Target);
        return PrepareSingleGenerationAsync(observed, HoldSchemaPrimary.Instance, ct, schema.Route,
            schema.Methods, watch: null, schema: true, requiredPair: candidate);
    }

    internal async ValueTask<bool> PrepareCanaryAsync(ObservedVersionTarget observed,
        ISharpLinkGenerationRouter router, CancellationToken ct, PreparedContractRoute primary,
        HandshakeMethod[] signatures, CanaryWatch? watch = null, bool schema = false)
    {
        if (!await PrepareSingleGenerationAsync(observed, router, ct, primary, signatures, watch, schema)
                .ConfigureAwait(false))
            return false;
        if (schema)
            return true;

        // The generated pair has already been published. A failed speculative
        // preparation cannot undo that fact. The final cut must recheck both
        // receipts and can retry if the schema arrived late or control was busy.
        SchemaBinding? partner;
        PreparedContractRoute? candidate;
        lock (_preparedBindingGate)
        {
            candidate = primary.Candidate;
            partner = SchemaOnPrimaryLocked(observed.Contract, primary);
            if (candidate is null || candidate.Target != observed.Target || partner is null ||
                partner.Route.Candidate is not null || _pendingContractBind is not null || _preparedBindingReleasePending)
                return true;
        }
        try
        {
            await PrepareSchemaPartnerAsync(observed.Contract, candidate, partner, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (SharpLinkException error) when ((error.Code is SharpLinkErrorCode.ResourceExhausted or
            SharpLinkErrorCode.Unavailable) && IsConnected)
        {
            // Another control operation won. Promotion is still conditional on the full grant.
        }
        return true;
    }

    // The caller holds the binding gate and has verified that both pairs
    // describe the same two targets. Publish before retiring either old gate.
    private static PreparedContractRoute CommitSchemaPartner(SchemaBinding partner, bool promote)
    {
        var original = partner.Route;
        var next = original.Candidate!;
        var keep = promote ? next : original;
        original.Generation.Keep(keep);
        partner.Route = keep;
        return promote ? original : next;
    }

    // A promoted subset may still have a watch (e.g. the server withdrew
    // R1). Reacquire the same target and require the listener to verify the
    // rediscovered declaration. The old grant remains usable until commit.
    private PreparedContractRoute? CaptureSchemaUpgradeLocked(ref ContractBind bind, HandshakeMethod[]? methods,
        int signatureCapacity)
    {
        if (_schemaBindings is not { } bindings || !bindings.TryGetValue(bind.Contract, out var source))
            return null;
        var prior = source.Route;
        if (prior.CanaryOwner.IsEmpty || prior.CanaryOwner != bind.Hash || prior.Hash == bind.Hash)
            return null;
        if (prior.Candidate is not null || !prior.IsOpenOn(this) ||
            bind.Expected != default && bind.Expected != prior.Target)
            throw new SharpLinkException(SharpLinkErrorCode.Unavailable, "A different generation owns this schema.");
        if (methods is { Length: > 0 })
            EnsureBindSignaturesFit(methods.Length, signatureCapacity);
        if (methods is null ||
            ContractBindingWire.AckBytes + methods.Length * ContractBindingWire.MethodRouteBytes > NegotiatedMaxFramePayloadBytes ||
            !CoversSchemaDeclaration(source.Methods, methods))
            throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition,
                "Rediscovery must preserve all previously approved method signatures.");
        bind = bind with { Expected = prior.Target, Methods = methods };
        return prior;
    }

    private static bool CoversSchemaDeclaration(HandshakeMethod[] previous, HandshakeMethod[] methods)
    {
        if (previous.Length == 0 || previous.Length > methods.Length)
            return false;
        var available = new Dictionary<long, ulong>(methods.Length);
        foreach (var method in methods)
            if (method.SignatureHash == 0 || !available.TryAdd(method.MethodId, method.SignatureHash))
                return false;
        foreach (var method in previous)
            if (!available.TryGetValue(method.MethodId, out var hash) || hash != method.SignatureHash)
                return false;
        return true;
    }

    // Called under the same gate as WatchCanary after verification of the
    // complete method list and exact target. Carry forward only the current
    // watch, including replacement or cancellation during this exchange.
    private bool TryLinkRediscoveredSchema(PreparedContractRoute prior, PreparedContractRoute next)
    {
        if (!TryGetBindingLocked(next.Acknowledgement.Contract, schema: true, out var current) ||
            !ReferenceEquals(prior, current) || prior.Target != next.Target || prior.Candidate is not null ||
            !prior.IsOpenOn(this) || prior.CanaryOwner != next.Hash)
            return false;
        next.ShareGeneration(prior.Generation);
        prior.Generation.Keep(next);
        prior.Generation.Watcher?.Signal.Pulse();
        return true;
    }
}
