namespace SharpLink.Server;

internal sealed partial class AdmissionStateKernel
{
    internal int RuleStateCount
    {
        get
        {
            lock (_registryGate)
            {
                var counts = new Dictionary<AdmissionRuleStateKey, (int Concurrency, int Rate)>();
                foreach (var pair in _concurrencyStates)
                    counts[pair.Key] = (pair.Value.Count, 0);
                foreach (var pair in _rateStates)
                {
                    counts.TryGetValue(pair.Key.Scope, out var current);
                    counts[pair.Key.Scope] = (current.Concurrency, current.Rate + 1);
                }

                var total = 0;
                foreach (var count in counts.Values)
                    total += Math.Max(count.Concurrency, count.Rate);
                return total;
            }
        }
    }

    internal int ConcurrencyStateCount
    {
        get
        {
            lock (_registryGate)
                return _concurrencyStates.Values.Sum(static entries => entries.Count);
        }
    }

    internal int RateStateCount
    {
        get
        {
            lock (_registryGate)
                return _rateStates.Count;
        }
    }

    internal int PartitionStateCount
    {
        get
        {
            lock (_registryGate)
                return _partitionStates.Count;
        }
    }

    internal int PartitionEntryCount
    {
        get
        {
            lock (_registryGate)
                return _partitionStates.Values.Sum(static entry => entry.Pool.Count);
        }
    }

    internal int PartitionRuntimeGenerationCount
    {
        get
        {
            lock (_registryGate)
                return _partitionStates.Values.Sum(static entry => entry.Pool.RuntimeGenerationCount);
        }
    }

    internal void RecordPublishedConcurrencyLineage(SharpLinkAdmissionController controller)
    {
        ArgumentNullException.ThrowIfNull(controller);
        lock (_registryGate)
        {
            ThrowIfDisposed();
            _hasPublishedConcurrencyLineage = true;
            _publishedConcurrencyStates.Clear();
            foreach (var binding in controller.RuleStateBindings)
            {
                if (binding.ConcurrencyState is not { } state)
                    continue;
                if (!_concurrencyStates.TryGetValue(binding.Key, out var entries))
                    throw new InvalidOperationException("Published admission concurrency state is no longer registered.");

                var registered = false;
                foreach (var entry in entries)
                {
                    if (!ReferenceEquals(entry.State, state))
                        continue;
                    registered = true;
                    break;
                }
                if (!registered)
                    throw new InvalidOperationException("Published admission concurrency state is no longer registered.");
                _publishedConcurrencyStates.Add(binding.Key, state);
            }
        }
    }

    /// <summary>
    /// Records only the rate states of the actual publication. Historical removed states and losing
    /// candidates remain registered only for their old program users and are never compatibility
    /// sources for a later re-enable.
    /// </summary>
    internal void RecordPublishedRateLineage(SharpLinkAdmissionController controller)
    {
        ArgumentNullException.ThrowIfNull(controller);
        lock (_registryGate)
        {
            ThrowIfDisposed();
            _hasPublishedRateLineage = true;
            _publishedRateStates.Clear();
            foreach (var binding in controller.RuleStateBindings)
            {
                if (binding.RateState is not { } state)
                    continue;
                if (!TryFindRateEntryLocked(binding.Key, state, out _, out _))
                    throw new InvalidOperationException("Published admission rate state is no longer registered.");
                _publishedRateStates.Add(binding.Key, state);
            }
        }
    }

    /// <summary>
    /// Records only the selector namespace of the actual current publication. A removed historical
    /// namespace is therefore never chosen merely because its selector/configuration later matches.
    /// </summary>
    internal void RecordPublishedPartitionLineage(SharpLinkAdmissionController controller)
    {
        ArgumentNullException.ThrowIfNull(controller);
        lock (_registryGate)
        {
            ThrowIfDisposed();
            _hasPublishedPartitionLineage = true;
            var binding = controller.PartitionStateBinding;
            if (binding is null)
            {
                _publishedPartitionState = null;
                return;
            }

            if (!_partitionStates.TryGetValue(binding.Value.Key, out var entry) ||
                !ReferenceEquals(entry.Pool, binding.Value.Pool))
            {
                throw new InvalidOperationException("Published admission partition namespace is no longer registered.");
            }
            _publishedPartitionState = binding;
        }
    }

    internal AdmissionRuleStateBinding AcquireRuleState(
        AdmissionRuleStateKey key,
        SharpLinkAdmissionRuleOptions options,
        string scope,
        bool mayComposeStaticSlots = false)
    {
        lock (_registryGate)
        {
            ThrowIfProgramBuildClosed();
            var concurrency = options.Concurrency is { } concurrencyOptions
                ? AcquireCompatibleConcurrencyLocked(key, concurrencyOptions.PermitLimit)
                : null;
            var rate = options.RateLimit is not null
                ? AcquireCompatibleRateLocked(key, options)
                : null;
            var runtime = AdmissionRuleRuntime.CreateBound(concurrency, rate, scope, mayComposeStaticSlots);
            return new AdmissionRuleStateBinding(key, runtime, concurrency, rate);
        }
    }

    internal AdmissionRuleStateBinding AcquireRuleStateForUpdate(
        AdmissionRuleStateKey key,
        SharpLinkAdmissionRuleOptions options,
        AdmissionRuleRuntime? sourceRuntime,
        string scope,
        List<AdmissionConcurrencyResize> resizes,
        List<AdmissionRateTransition> rateTransitions,
        bool mayComposeStaticSlots = false)
    {
        lock (_registryGate)
        {
            ThrowIfProgramBuildClosed();

            ResizableConcurrencyState? concurrency = null;
            if (options.Concurrency is { } concurrencyOptions)
            {
                if (sourceRuntime?.ConcurrencyState is { } sourceConcurrency)
                {
                    AddConcurrencyReferenceLocked(key, sourceConcurrency);
                    concurrency = sourceConcurrency;
                    if (sourceConcurrency.PermitLimit != concurrencyOptions.PermitLimit)
                    {
                        resizes.Add(new AdmissionConcurrencyResize(
                            sourceConcurrency,
                            concurrencyOptions.PermitLimit));
                    }
                }
                else
                {
                    concurrency = CreateConcurrencyLocked(key, concurrencyOptions.PermitLimit);
                }
            }

            var sourceRate = sourceRuntime?.RateState;
            AdmissionRateState? rate = null;
            if (options.RateLimit is not null)
            {
                var candidateDefinition = AdmissionRateStateDefinition.Create(options.RateLimit);
                if (sourceRate is not null && sourceRate.Definition == candidateDefinition)
                {
                    AddRateReferenceLocked(key, sourceRate);
                    rate = sourceRate;
                }
                else
                {
                    rate = CreateRateLocked(key, options, sourceRate);
                    if (sourceRate is not null)
                        rateTransitions.Add(new AdmissionRateTransition(sourceRate, rate));
                }
            }
            else if (sourceRate is not null)
            {
                rateTransitions.Add(new AdmissionRateTransition(sourceRate, null));
            }

            var runtime = AdmissionRuleRuntime.CreateBound(concurrency, rate, scope, mayComposeStaticSlots);
            return new AdmissionRuleStateBinding(key, runtime, concurrency, rate);
        }
    }

    internal AdmissionPartitionStateBinding AcquirePartitionState(
        Func<SharpLinkAdmissionContext, string?> selector,
        SharpLinkPartitionAdmissionOptions options)
    {
        lock (_registryGate)
        {
            ThrowIfProgramBuildClosed();
            if (_hasPublishedPartitionLineage &&
                _publishedPartitionState is { } published &&
                SelectorsAreCompatible(published.Selector, selector) &&
                published.Pool.IsPolicyEquivalent(options) &&
                _partitionStates.TryGetValue(published.Key, out var publishedEntry) &&
                ReferenceEquals(publishedEntry.Pool, published.Pool))
            {
                published.Pool.AddPolicyProgramReference(published.Policy);
                publishedEntry.ProgramReferences++;
                return new AdmissionPartitionStateBinding(
                    published.Key,
                    published.Pool,
                    published.Selector,
                    published.Policy);
            }

            if (!_hasPublishedPartitionLineage)
            {
                foreach (var pair in _partitionStates)
                {
                    if (!SelectorsAreCompatible(pair.Value.Selector, selector) ||
                        !pair.Value.Pool.IsPolicyEquivalent(options))
                    {
                        continue;
                    }
                    var policy = pair.Value.Pool.CurrentPolicyForBinding;
                    pair.Value.Pool.AddPolicyProgramReference(policy);
                    pair.Value.ProgramReferences++;
                    return new AdmissionPartitionStateBinding(
                        pair.Key,
                        pair.Value.Pool,
                        pair.Value.Selector,
                        policy);
                }
            }

            return CreatePartitionStateLocked(selector, options);
        }
    }

    internal AdmissionPartitionStateBinding AcquirePartitionStateForUpdate(
        AdmissionPartitionStateBinding? sourceBinding,
        Func<SharpLinkAdmissionContext, string?> selector,
        SharpLinkPartitionAdmissionOptions options,
        out AdmissionPartitionUpdate? partitionUpdate)
    {
        lock (_registryGate)
        {
            ThrowIfProgramBuildClosed();
            if (sourceBinding is { } source &&
                SelectorsAreCompatible(source.Selector, selector) &&
                _partitionStates.TryGetValue(source.Key, out var sourceEntry) &&
                ReferenceEquals(sourceEntry.Pool, source.Pool))
            {
                var targetPolicy = source.Pool.AcquirePolicyForUpdate(
                    source.Policy,
                    options,
                    out partitionUpdate);
                sourceEntry.ProgramReferences++;
                return new AdmissionPartitionStateBinding(
                    source.Key,
                    source.Pool,
                    source.Selector,
                    targetPolicy);
            }

            partitionUpdate = null;
            return CreatePartitionStateLocked(selector, options);
        }
    }

    internal void ReleaseUnpublishedBindings(SharpLinkAdmissionController controller)
    {
        List<IDisposable>? dispose = null;
        lock (_registryGate)
            ReleaseBindingsLocked(controller, ref dispose);
        DisposeStates(dispose);
    }

    private ResizableConcurrencyState AcquireCompatibleConcurrencyLocked(
        AdmissionRuleStateKey key,
        int permitLimit)
    {
        if (_hasPublishedConcurrencyLineage)
        {
            if (_publishedConcurrencyStates.TryGetValue(key, out var published) &&
                published.PermitLimit == permitLimit)
            {
                AddConcurrencyReferenceLocked(key, published);
                return published;
            }
            return CreateConcurrencyLocked(key, permitLimit);
        }

        if (_concurrencyStates.TryGetValue(key, out var entries))
        {
            foreach (var entry in entries)
            {
                if (entry.State.PermitLimit != permitLimit)
                    continue;
                entry.ProgramReferences++;
                return entry.State;
            }
        }
        return CreateConcurrencyLocked(key, permitLimit);
    }

    private ResizableConcurrencyState CreateConcurrencyLocked(
        AdmissionRuleStateKey key,
        int permitLimit)
    {
        var state = new ResizableConcurrencyState(permitLimit, this);
        if (!_concurrencyStates.TryGetValue(key, out var entries))
        {
            entries = [];
            _concurrencyStates.Add(key, entries);
        }
        entries.Add(new ConcurrencyStateEntry(state, 1));
        return state;
    }

    private void AddConcurrencyReferenceLocked(
        AdmissionRuleStateKey key,
        ResizableConcurrencyState state)
    {
        if (!_concurrencyStates.TryGetValue(key, out var entries))
            throw new InvalidOperationException("Source admission concurrency state is no longer registered.");
        foreach (var entry in entries)
        {
            if (!ReferenceEquals(entry.State, state))
                continue;
            entry.ProgramReferences++;
            return;
        }
        throw new InvalidOperationException("Source admission concurrency state is no longer registered.");
    }

    private AdmissionRateState AcquireCompatibleRateLocked(
        AdmissionRuleStateKey scope,
        SharpLinkAdmissionRuleOptions options)
    {
        var definition = AdmissionRateStateDefinition.Create(options.RateLimit);
        if (_hasPublishedRateLineage)
        {
            if (_publishedRateStates.TryGetValue(scope, out var published) &&
                published.Definition == definition)
            {
                AddRateReferenceLocked(scope, published);
                return published;
            }
            return CreateRateLocked(scope, options, transitionSource: null);
        }

        foreach (var pair in _rateStates)
        {
            if (pair.Key.Scope != scope || pair.Key.Definition != definition)
                continue;
            pair.Value.ProgramReferences++;
            pair.Value.RetainedLineageAnchor = false;
            return pair.Value.State;
        }
        return CreateRateLocked(scope, options, transitionSource: null);
    }

    private AdmissionRateState CreateRateLocked(
        AdmissionRuleStateKey scope,
        SharpLinkAdmissionRuleOptions options,
        AdmissionRateState? transitionSource)
    {
        var definition = AdmissionRateStateDefinition.Create(options.RateLimit);
        var key = new AdmissionRateStateKey(scope, definition, ++_nextRateStateGeneration);
        var state = AdmissionRateState.Create(options, _timeProvider, transitionSource);
        _rateStates.Add(key, new RateStateEntry(state, 1));
        return state;
    }

    private void AddRateReferenceLocked(AdmissionRuleStateKey scope, AdmissionRateState state)
    {
        if (!TryFindRateEntryLocked(scope, state, out _, out var entry))
            throw new InvalidOperationException("Source admission rate state is no longer registered.");
        entry.ProgramReferences++;
        entry.RetainedLineageAnchor = false;
    }

    private bool TryFindRateEntryLocked(
        AdmissionRuleStateKey scope,
        AdmissionRateState state,
        out AdmissionRateStateKey key,
        out RateStateEntry entry)
    {
        foreach (var pair in _rateStates)
        {
            if (pair.Key.Scope != scope || !ReferenceEquals(pair.Value.State, state))
                continue;
            key = pair.Key;
            entry = pair.Value;
            return true;
        }
        key = default;
        entry = null!;
        return false;
    }

    private bool HasOtherRateStateInLineageLocked(AdmissionRateState state)
    {
        foreach (var pair in _rateStates)
        {
            if (ReferenceEquals(pair.Value.State, state))
                continue;
            if (ReferenceEquals(pair.Value.State.LineageIdentity, state.LineageIdentity))
                return true;
        }
        return false;
    }

    private void CollectUnreferencedRateAnchorsLocked(ref List<IDisposable>? dispose)
    {
        List<AdmissionRateStateKey>? remove = null;
        foreach (var pair in _rateStates)
        {
            var entry = pair.Value;
            if (entry.ProgramReferences != 0 ||
                !entry.RetainedLineageAnchor ||
                HasOtherRateStateInLineageLocked(entry.State))
            {
                continue;
            }
            (remove ??= []).Add(pair.Key);
        }
        if (remove is null)
            return;

        foreach (var key in remove)
        {
            var entry = _rateStates[key];
            if (_publishedRateStates.TryGetValue(key.Scope, out var published) &&
                ReferenceEquals(published, entry.State))
            {
                _publishedRateStates.Remove(key.Scope);
            }
            _rateStates.Remove(key);
            (dispose ??= []).Add(entry.State);
        }
    }

    private AdmissionPartitionStateBinding CreatePartitionStateLocked(
        Func<SharpLinkAdmissionContext, string?> selector,
        SharpLinkPartitionAdmissionOptions options)
    {
        var key = new AdmissionPartitionStateKey(++_nextPartitionStateGeneration);
        var pool = new AdmissionPartitionPool(selector, options, _timeProvider, this);
        _partitionStates.Add(key, new PartitionStateEntry(pool, selector, 1));
        return new AdmissionPartitionStateBinding(
            key,
            pool,
            selector,
            pool.CurrentPolicyForBinding);
    }

    private static bool SelectorsAreCompatible(
        Func<SharpLinkAdmissionContext, string?> left,
        Func<SharpLinkAdmissionContext, string?> right)
    {
        // Delegate value equality is intentionally conservative: it proves the same frozen method/
        // target binding without attempting reflection-heavy semantic equivalence. Distinct closures
        // or replacement bindings therefore create a new namespace even if they return equal strings.
        return left.Equals(right);
    }

    private void ReleaseBindingsLocked(
        SharpLinkAdmissionController controller,
        ref List<IDisposable>? dispose)
    {
        foreach (var binding in controller.RuleStateBindings)
        {
            if (binding.ConcurrencyState is { } concurrency &&
                _concurrencyStates.TryGetValue(binding.Key, out var entries))
            {
                for (var index = 0; index < entries.Count; index++)
                {
                    var entry = entries[index];
                    if (!ReferenceEquals(entry.State, concurrency))
                        continue;
                    if (--entry.ProgramReferences < 0)
                        throw new InvalidOperationException("Admission concurrency state reference count underflowed.");
                    if (entry.ProgramReferences == 0)
                    {
                        if (_publishedConcurrencyStates.TryGetValue(binding.Key, out var published) &&
                            ReferenceEquals(published, entry.State))
                        {
                            _publishedConcurrencyStates.Remove(binding.Key);
                        }
                        entries.RemoveAt(index);
                        if (entries.Count == 0)
                            _concurrencyStates.Remove(binding.Key);
                        (dispose ??= []).Add(entry.State);
                    }
                    break;
                }
            }

            if (binding.RateState is { } rate &&
                TryFindRateEntryLocked(binding.Key, rate, out var rateKey, out var rateEntry))
            {
                if (--rateEntry.ProgramReferences < 0)
                    throw new InvalidOperationException("Admission rate state reference count underflowed.");
                if (rateEntry.ProgramReferences == 0)
                {
                    var isPublished = _publishedRateStates.TryGetValue(binding.Key, out var published) &&
                                      ReferenceEquals(published, rateEntry.State);
                    if (isPublished && HasOtherRateStateInLineageLocked(rateEntry.State))
                    {
                        rateEntry.RetainedLineageAnchor = true;
                    }
                    else
                    {
                        if (isPublished)
                            _publishedRateStates.Remove(binding.Key);
                        _rateStates.Remove(rateKey);
                        (dispose ??= []).Add(rateEntry.State);
                    }
                }
            }
        }

        if (controller.PartitionStateBinding is { } partitionBinding &&
            _partitionStates.TryGetValue(partitionBinding.Key, out var partitionEntry) &&
            ReferenceEquals(partitionEntry.Pool, partitionBinding.Pool))
        {
            partitionBinding.Pool.ReleasePolicyProgramReference(partitionBinding.Policy);
            if (--partitionEntry.ProgramReferences < 0)
                throw new InvalidOperationException("Admission partition state reference count underflowed.");
            if (partitionEntry.ProgramReferences == 0)
            {
                if (_publishedPartitionState is { } published &&
                    ReferenceEquals(published.Pool, partitionEntry.Pool))
                {
                    _publishedPartitionState = null;
                }
                _partitionStates.Remove(partitionBinding.Key);
                (dispose ??= []).Add(partitionEntry.Pool);
            }
        }

        CollectUnreferencedRateAnchorsLocked(ref dispose);
    }

    private sealed class ConcurrencyStateEntry(
        ResizableConcurrencyState state,
        int programReferences)
    {
        internal ResizableConcurrencyState State { get; } = state;
        internal int ProgramReferences = programReferences;
    }

    private sealed class RateStateEntry(AdmissionRateState state, int programReferences)
    {
        internal AdmissionRateState State { get; } = state;
        internal int ProgramReferences = programReferences;
        internal bool RetainedLineageAnchor;
    }

    private sealed class PartitionStateEntry(
        AdmissionPartitionPool pool,
        Func<SharpLinkAdmissionContext, string?> selector,
        int programReferences)
    {
        internal AdmissionPartitionPool Pool { get; } = pool;
        internal Func<SharpLinkAdmissionContext, string?> Selector { get; } = selector;
        internal int ProgramReferences = programReferences;
    }
}
