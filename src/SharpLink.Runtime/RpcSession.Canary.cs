namespace SharpLink.Runtime;

// Sites hold weak references to this stable handle. Promotion changes the
// binding visible to existing proxies without pinning any old session.
internal sealed class PreparedGeneration(PreparedContractRoute primary)
{
    private sealed record Selection(PreparedContractRoute Primary, PreparedContractRoute? Candidate,
        ISharpLinkGenerationRouter? Router);

    private volatile Selection _selection = new(primary, null, null);

    private ISharpLinkGenerationRouter? _watcher;
    internal ISharpLinkGenerationRouter? Watcher => Volatile.Read(ref _watcher);
    internal void Watch(ISharpLinkGenerationRouter? router) => Volatile.Write(ref _watcher, router);

    internal PreparedContractRoute Primary => _selection.Primary;
    internal PreparedContractRoute? Candidate => _selection.Candidate;

    internal PreparedContractRoute Select(long methodId, SharpLinkMetadata? metadata)
    {
        var current = _selection;
        if (current.Candidate is not { } candidate)
            return current.Primary;
        var context = new SharpLinkGenerationContext(current.Primary.Acknowledgement.Contract,
            methodId, metadata, current.Primary.Target.Publication, candidate.Target.Publication);
        return current.Router!.UseCanary(in context) ? candidate : current.Primary;
    }

    // Only the session binding control owner writes these snapshots.
    internal void Stage(PreparedContractRoute candidate, ISharpLinkGenerationRouter router)
    {
        candidate.ShareGeneration(this);
        _selection = new(Primary, candidate, router);
    }

    internal void Keep(PreparedContractRoute route) => _selection = new(route, null, null);
}

internal sealed partial class PreparedContractRoute
{
    private PreparedGeneration? _generation;
    internal PreparedGeneration Generation => Volatile.Read(ref _generation) ?? CreateGeneration();
    internal PreparedContractRoute? Candidate => Volatile.Read(ref _generation)?.Candidate;

    private PreparedGeneration CreateGeneration()
    {
        var generation = new PreparedGeneration(this);
        return Interlocked.CompareExchange(ref _generation, generation, null) ?? generation;
    }

    internal void ShareGeneration(PreparedGeneration generation) => Volatile.Write(ref _generation, generation);
}

internal sealed partial class RpcSession
{
    internal List<(long Contract, PreparedGeneration Generation)>? GetGenerationWatches()
    {
        List<(long, PreparedGeneration)>? watches = null;
        lock (_preparedBindingGate)
        {
            foreach (var (contract, route) in _preparedBindings)
                if (route.Generation.Watcher is not null && route.Candidate is null)
                    (watches ??= []).Add((contract, route.Generation));
        }
        return watches;
    }

    internal async ValueTask<bool> PrepareCanaryAsync(ObservedVersionTarget observed,
        ISharpLinkGenerationRouter router, CancellationToken ct, PreparedContractRoute primary,
        HandshakeMethod[] signatures, PreparedGeneration? watch = null)
    {
        lock (_preparedBindingGate)
        {
            if (_versionSessionAuthority != observed.Authority ||
                !_preparedBindings.TryGetValue(observed.Contract, out var current) || !ReferenceEquals(current, primary) ||
                !primary.IsOpenOn(this) || observed.Target.Publication <= primary.Target.Publication)
                return false;
            if (watch is not null && (!ReferenceEquals(primary.Generation, watch) ||
                !ReferenceEquals(watch.Watcher, router) || primary.Candidate is not null))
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
        if (signatures.Length > ContractBindingWire.MaxMethodRoutes ||
            ContractBindingWire.AckBytes + signatures.Length * ContractBindingWire.MethodRouteBytes > NegotiatedMaxFramePayloadBytes)
            return false;
        var bind = new ContractBind(observed.Contract, primary.Hash, observed.Target) { Methods = signatures };
        var ack = await PrepareContractBindingAsync(bind, ct, generationRouter: router, generationSource: primary)
            .ConfigureAwait(false);
        return ack.Status == ContractBindStatus.Bound;
    }

    internal async ValueTask<bool> FinishCanaryAsync(long contract, bool promote, CancellationToken ct)
    {
        EnsureContractBindingReady(RpcSessionRole.Client);
        using var timer = new CancellationTokenSource(ContractBindingTimeout, RuntimeContext.TimeProvider);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken, timer.Token);
        PreparedContractRoute retiring;
        Task drained;
        lock (_preparedBindingGate)
        {
            ct.ThrowIfCancellationRequested();
            if (!_preparedBindings.TryGetValue(contract, out var primary) || primary.Candidate is not { } candidate)
                return false;
            if (_versionSourceFrozen || _versionCandidate is not null || _pendingContractBind is not null ||
                _preparedBindingReleasePending)
                throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "Session binding control is busy.");
            _preparedBindingReleasePending = true;
            var keep = promote ? candidate : primary;
            retiring = promote ? primary : candidate;
            primary.Generation.Watch(null);
            primary.Generation.Keep(keep);
            _preparedBindings[contract] = keep;
            drained = retiring.Retire();
        }

        // The local cut is irreversible. Complete this release under the
        // session's own deadline, even if the caller cancels after the cut.
        try
        {
            await drained.WaitAsync(budget.Token).ConfigureAwait(false);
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

    private void ReconcileGenerationLocked(long contract, PreparedContractRoute route)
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
                _preparedBindings[contract] = candidate;
                _ = route.Retire();
                return;
            }
        }
        if (!retirePrimary)
            return;
        _ = route.Retire();
        _preparedBindings.Remove(contract);
    }
}
