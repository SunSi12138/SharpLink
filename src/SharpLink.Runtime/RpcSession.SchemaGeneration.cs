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

    private bool MatchesTypedCandidateLocked(long contract, PreparedContractRoute candidate)
        => _preparedBindings.TryGetValue(contract, out var primary) && ReferenceEquals(primary.Candidate, candidate);

    private SchemaBinding? SchemaOnPrimaryLocked(long contract, PreparedContractRoute primary)
        => _schemaBindings is { } bindings && bindings.TryGetValue(contract, out var item) &&
           item.Route.Target == primary.Target ? item : null;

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

    // A full rediscovery on the same physical target can replace the promoted
    // subset. Only forward a not-yet-appended head if the new grant covers the
    // old declaration, including each exact nonzero signature. Existing views
    // must still pass the ordinary fingerprint check on their next invocation.
    private void LinkRediscoveredSchema(SchemaBinding source, PreparedContractRoute next,
        HandshakeMethod[]? methods)
    {
        var prior = source.Route;
        if (prior.Target != next.Target || prior.CanaryOwner.IsEmpty || prior.CanaryOwner != next.Hash ||
            methods is null || source.Methods.Length == 0 || source.Methods.Length > methods.Length ||
            next.Acknowledgement.Routes is not { } routes || !prior.IsOpenOn(this))
            return;
        var available = new Dictionary<long, ulong>(methods.Length);
        foreach (var method in methods)
            if (!available.TryAdd(method.MethodId, method.SignatureHash))
                return;
        foreach (var method in source.Methods)
            if (method.SignatureHash == 0 || !available.TryGetValue(method.MethodId, out var hash) ||
                hash != method.SignatureHash)
                return;
        foreach (var route in routes)
            available.Remove(route.MethodId);
        if (available.Count != 0)
            return;
        next.ShareGeneration(prior.Generation);
        prior.Generation.Keep(next);
    }
}
