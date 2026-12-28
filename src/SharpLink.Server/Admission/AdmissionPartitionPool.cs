namespace SharpLink.Server;

/// <summary>
/// Kernel-owned selector namespace. Mutable policy targets and per-entry limiter generations change
/// transactionally while the entry dictionary remains authoritative for selector-compatible updates.
/// </summary>
internal sealed partial class AdmissionPartitionPool : IDisposable
{
    private readonly Func<SharpLinkAdmissionContext, string?> _selector;
    private readonly TimeProvider _timeProvider;
    private readonly AdmissionStateKernel _kernel;
    private readonly bool _ownsKernel;
    private readonly Lock _gate = new();
    private readonly Dictionary<AdmissionPartitionKey, AdmissionPartitionEntry> _entries = [];
    private SharpLinkPartitionAdmissionOptions _options;
    private AdmissionPartitionPolicyGeneration _currentPolicy;
    private List<AdmissionPartitionPolicyGeneration> _policies;
    private bool _hasIdleExpiryHint;
    private long _earliestIdleSince;
    private long _reclaimScanCount;
    private long _reclaimEntriesVisited;
    private int _disposed;

    internal AdmissionPartitionPool(
        Func<SharpLinkAdmissionContext, string?> selector,
        SharpLinkPartitionAdmissionOptions options,
        TimeProvider timeProvider)
        : this(selector, options, queueLimit: 0, timeProvider)
    {
    }

    internal AdmissionPartitionPool(
        Func<SharpLinkAdmissionContext, string?> selector,
        SharpLinkPartitionAdmissionOptions options,
        int queueLimit,
        TimeProvider timeProvider)
        : this(selector, options, timeProvider, new AdmissionStateKernel(timeProvider), ownsKernel: true)
    {
        _ = queueLimit;
    }

    internal AdmissionPartitionPool(
        Func<SharpLinkAdmissionContext, string?> selector,
        SharpLinkPartitionAdmissionOptions options,
        TimeProvider timeProvider,
        AdmissionStateKernel kernel)
        : this(selector, options, timeProvider, kernel, ownsKernel: false)
    {
    }

    private AdmissionPartitionPool(
        Func<SharpLinkAdmissionContext, string?> selector,
        SharpLinkPartitionAdmissionOptions options,
        TimeProvider timeProvider,
        AdmissionStateKernel kernel,
        bool ownsKernel)
    {
        _selector = selector;
        _options = options.CloneValidated();
        _timeProvider = timeProvider;
        _kernel = kernel;
        _ownsKernel = ownsKernel;
        _currentPolicy = new AdmissionPartitionPolicyGeneration(this, _options, sequence: 1);
        _policies = [_currentPolicy];
    }

    internal Action? AfterKeyResolvedBeforeEntryLockForTests { get; set; }

    internal Action? BeforeUpdateMutationForTests { get; set; }

    internal AdmissionPartitionPolicyGeneration CurrentPolicyForBinding
    {
        get
        {
            lock (_gate)
                return _currentPolicy;
        }
    }

    internal AdmissionPartitionPolicyGeneration AcquirePolicyForUpdate(
        AdmissionPartitionPolicyGeneration sourcePolicy,
        SharpLinkPartitionAdmissionOptions options,
        out AdmissionPartitionUpdate update)
    {
        ArgumentNullException.ThrowIfNull(sourcePolicy);
        ArgumentNullException.ThrowIfNull(options);
        if (!ReferenceEquals(sourcePolicy.Owner, this))
            throw new InvalidOperationException("Admission partition policy belongs to a different namespace.");

        var target = options.CloneValidated();
        AdmissionPartitionPolicyGeneration targetPolicy;
        if (sourcePolicy.Definition == AdmissionRuleStateDefinition.Create(target))
        {
            sourcePolicy.AddProgramReference();
            targetPolicy = sourcePolicy;
        }
        else
        {
            targetPolicy = new AdmissionPartitionPolicyGeneration(
                this,
                target,
                checked(sourcePolicy.Sequence + 1));
        }

        try
        {
            update = new AdmissionPartitionUpdate(this, sourcePolicy, targetPolicy, target);
            return targetPolicy;
        }
        catch
        {
            ReleasePolicyProgramReference(targetPolicy);
            throw;
        }
    }

    internal void AddPolicyProgramReference(AdmissionPartitionPolicyGeneration policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (!ReferenceEquals(policy.Owner, this))
            throw new InvalidOperationException("Admission partition policy belongs to a different namespace.");
        policy.AddProgramReference();
    }

    internal void ReleasePolicyProgramReference(AdmissionPartitionPolicyGeneration policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (!ReferenceEquals(policy.Owner, this))
            throw new InvalidOperationException("Admission partition policy belongs to a different namespace.");
        if (policy.ReleaseProgramReference() != 0)
            return;

        List<IDisposable>? dispose = null;
        lock (_gate)
        {
            foreach (var entry in _entries.Values)
                CollectRetiredGenerationsLocked(entry, ref dispose);
            CollectRetiredPoliciesLocked();
        }
        DisposeStates(dispose);
    }

    internal bool IsPolicyEquivalent(SharpLinkPartitionAdmissionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        lock (_gate)
        {
            return _options.MaxPartitions == options.MaxPartitions &&
                   _options.IdleTimeout == options.IdleTimeout &&
                   AdmissionRuleStateDefinition.Create(_options) == AdmissionRuleStateDefinition.Create(options);
        }
    }

    internal void Release(AdmissionPartitionLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lease.Dispose();
    }

    internal void CommitUpdate(
        AdmissionPartitionPolicyGeneration sourcePolicy,
        AdmissionPartitionPolicyGeneration targetPolicy,
        SharpLinkPartitionAdmissionOptions targetOptions)
    {
        ArgumentNullException.ThrowIfNull(sourcePolicy);
        ArgumentNullException.ThrowIfNull(targetPolicy);
        ArgumentNullException.ThrowIfNull(targetOptions);
        if (!ReferenceEquals(sourcePolicy.Owner, this) || !ReferenceEquals(targetPolicy.Owner, this))
            throw new InvalidOperationException("Admission partition policy belongs to a different namespace.");

        var target = targetOptions.CloneValidated();
        List<IDisposable>? dispose = null;
        List<PreparedEntryTransition>? prepared = null;
        List<AdmissionPartitionPolicyGeneration>? targetPolicies = null;

        lock (_gate)
        {
            if (_disposed != 0)
                throw new ObjectDisposedException(nameof(AdmissionPartitionPool));
            if (!ReferenceEquals(_currentPolicy, sourcePolicy))
                throw new InvalidOperationException(
                    "Admission partition update source policy is no longer current.");

            try
            {
                prepared = new List<PreparedEntryTransition>(_entries.Count);
                if (!ReferenceEquals(sourcePolicy, targetPolicy))
                {
                    targetPolicies = new List<AdmissionPartitionPolicyGeneration>(_policies.Count + 1);
                    targetPolicies.AddRange(_policies);
                    targetPolicies.Add(targetPolicy);
                }

                var generationCount = 0;
                foreach (var entry in _entries.Values)
                {
                    if (!ReferenceEquals(sourcePolicy, targetPolicy))
                    {
                        var transition = PrepareEntryTransitionLocked(entry, targetPolicy);
                        prepared.Add(transition);
                        generationCount = checked(generationCount +
                            (transition.TargetGenerations?.Count ?? entry.Generations.Count));
                    }
                    else
                    {
                        generationCount = checked(generationCount + entry.Generations.Count);
                    }
                }

                // Retired-generation cleanup can add at most one concurrency and one rate state per
                // runtime generation. Reserve that storage before the first live target mutation.
                dispose = new List<IDisposable>(checked(generationCount * 2));
                BeforeUpdateMutationForTests?.Invoke();
            }
            catch
            {
                DisposePreparedTransitions(prepared);
                throw;
            }

            // Everything above this point is fallible preparation only. Target generation lists,
            // policy lineage storage, and cleanup capacity are allocated before live mutation.
            _options = target;
            _currentPolicy = targetPolicy;
            if (targetPolicies is not null)
                _policies = targetPolicies;

            foreach (var transition in prepared)
                ApplyPreparedEntryTransitionLocked(transition);

            foreach (var entry in _entries.Values)
                CollectRetiredGenerationsLocked(entry, ref dispose);
            CollectRetiredPoliciesLocked();

            // Idle eligibility is preserved by the historical timestamp and the new target timeout.
            // Reclamation remains opportunistic on the next acquire/release rather than allocating
            // key/disposal work after the live policy mutation.
        }

        DisposeStates(dispose);
    }

    internal void GrantConcurrencyWaitersAfterTargetCommit()
    {
        lock (_gate)
        {
            foreach (var entry in _entries.Values)
            {
                foreach (var generation in entry.Generations)
                    generation.Concurrency?.GrantWaitersAfterTargetCommit();
            }
        }
    }

    internal int Count
    {
        get
        {
            lock (_gate)
                return _entries.Count;
        }
    }

    internal long ReclaimScanCount
    {
        get { lock (_gate) return _reclaimScanCount; }
    }

    internal long ReclaimEntriesVisited
    {
        get { lock (_gate) return _reclaimEntriesVisited; }
    }

    internal int RuntimeGenerationCount
    {
        get
        {
            lock (_gate)
                return _entries.Values.Sum(static entry => entry.Generations.Count);
        }
    }

    internal int MaxPartitionsForTests
    {
        get
        {
            lock (_gate)
                return _options.MaxPartitions;
        }
    }

    internal TimeSpan IdleTimeoutForTests
    {
        get
        {
            lock (_gate)
                return _options.IdleTimeout;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        List<IDisposable>? dispose = null;
        lock (_gate)
        {
            foreach (var entry in _entries.Values)
                CollectAllEntryStateLocked(entry, ref dispose);
            var count = _entries.Count;
            _entries.Clear();
            _hasIdleExpiryHint = false;
            _earliestIdleSince = 0;
            if (count != 0)
                SharpLinkTelemetry.AddAdmissionActivePartitions(-count);
        }
        DisposeStates(dispose);
        if (_ownsKernel)
            _kernel.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private PreparedEntryTransition PrepareEntryTransitionLocked(
        AdmissionPartitionEntry entry,
        AdmissionPartitionPolicyGeneration targetPolicy)
    {
        var target = targetPolicy.Options;
        var source = entry.Current;
        ResizableConcurrencyState? targetConcurrency = null;
        AdmissionRateState? targetRate = null;
        ResizableConcurrencyState? createdConcurrency = null;
        AdmissionRateState? createdRate = null;
        int? resizePermitLimit = null;

        try
        {
            if (target.Concurrency is { } concurrencyOptions)
            {
                if (source.Concurrency is { } sourceConcurrency)
                {
                    targetConcurrency = sourceConcurrency;
                    if (sourceConcurrency.PermitLimit != concurrencyOptions.PermitLimit)
                        resizePermitLimit = concurrencyOptions.PermitLimit;
                }
                else
                {
                    createdConcurrency = new ResizableConcurrencyState(
                        concurrencyOptions.PermitLimit,
                        _kernel);
                    targetConcurrency = createdConcurrency;
                }
            }

            if (target.RateLimit is not null)
            {
                var targetDefinition = AdmissionRateStateDefinition.Create(target.RateLimit);
                if (source.Rate is { } sourceRate && sourceRate.Definition == targetDefinition)
                {
                    targetRate = sourceRate;
                }
                else
                {
                    createdRate = AdmissionRateState.Create(target, _timeProvider, source.Rate);
                    targetRate = createdRate;
                }
            }

            AdmissionPartitionRuntimeGeneration? targetGeneration = null;
            List<AdmissionPartitionRuntimeGeneration>? targetGenerations = null;
            if (!ReferenceEquals(source.Policy, targetPolicy) ||
                !ReferenceEquals(source.Concurrency, targetConcurrency) ||
                !ReferenceEquals(source.Rate, targetRate))
            {
                targetGeneration = new AdmissionPartitionRuntimeGeneration(
                    AdmissionRuleRuntime.CreateBound(targetConcurrency, targetRate, "partition"),
                    targetConcurrency,
                    targetRate,
                    targetPolicy);
                targetGeneration.Entry = entry;
                targetGenerations = new List<AdmissionPartitionRuntimeGeneration>(entry.Generations.Count + 1);
                targetGenerations.AddRange(entry.Generations);
                targetGenerations.Add(targetGeneration);
            }

            return new PreparedEntryTransition(
                entry,
                source,
                targetGeneration,
                targetGenerations,
                targetRate,
                resizePermitLimit,
                createdConcurrency,
                createdRate);
        }
        catch
        {
            createdConcurrency?.Dispose();
            createdRate?.Dispose();
            throw;
        }
    }

    private AdmissionPartitionRuntimeGeneration CreateInitialGenerationLocked(
        AdmissionPartitionPolicyGeneration policy)
    {
        var options = policy.Options;
        ResizableConcurrencyState? concurrency = null;
        AdmissionRateState? rate = null;
        try
        {
            concurrency = options.Concurrency is { } concurrencyOptions
                ? new ResizableConcurrencyState(concurrencyOptions.PermitLimit, _kernel)
                : null;
            rate = options.RateLimit is not null
                ? AdmissionRateState.Create(options, _timeProvider)
                : null;
            return new AdmissionPartitionRuntimeGeneration(
                AdmissionRuleRuntime.CreateBound(concurrency, rate, "partition"),
                concurrency,
                rate,
                policy);
        }
        catch
        {
            concurrency?.Dispose();
            rate?.Dispose();
            throw;
        }
    }

    private AdmissionPartitionEntry CreateEntryForLivePoliciesLocked(
        AdmissionPartitionPolicyGeneration requestedPolicy)
    {
        AdmissionPartitionEntry? entry = null;
        try
        {
            foreach (var policy in _policies)
            {
                if (policy.ProgramReferences == 0 &&
                    !ReferenceEquals(policy, _currentPolicy) &&
                    !ReferenceEquals(policy, requestedPolicy))
                {
                    continue;
                }

                if (entry is null)
                {
                    entry = new AdmissionPartitionEntry(CreateInitialGenerationLocked(policy));
                    continue;
                }

                var transition = PrepareEntryTransitionLocked(entry, policy);
                ApplyPreparedEntryTransitionLocked(transition);
            }

            if (entry is null || FindGenerationLocked(entry, requestedPolicy) is null)
            {
                throw new InvalidOperationException(
                    "Captured admission partition policy is no longer part of the namespace lineage.");
            }
            if (!ReferenceEquals(entry.Current.Policy, _currentPolicy))
            {
                throw new InvalidOperationException(
                    "New admission partition entry did not converge to the current policy generation.");
            }
            return FinalizeNewEntryLocked(entry);
        }
        catch
        {
            if (entry is not null)
            {
                List<IDisposable>? dispose = null;
                CollectAllEntryStateLocked(entry, ref dispose);
                DisposeStates(dispose);
            }
            throw;
        }
    }

    private static AdmissionPartitionRuntimeGeneration? FindGenerationLocked(
        AdmissionPartitionEntry entry,
        AdmissionPartitionPolicyGeneration policy)
    {
        if (ReferenceEquals(entry.Current.Policy, policy))
            return entry.Current;
        foreach (var generation in entry.Generations)
            if (ReferenceEquals(generation.Policy, policy))
                return generation;
        return null;
    }

    private static void ApplyPreparedEntryTransitionLocked(PreparedEntryTransition transition)
    {
        if (transition.Source.Rate is { } sourceRate &&
            !ReferenceEquals(sourceRate, transition.TargetRate))
        {
            sourceRate.CommitTransitionTo(transition.TargetRate);
        }

        if (transition.ResizePermitLimit is { } permitLimit)
            transition.Source.Concurrency!.Resize(permitLimit);

        if (transition.TargetGeneration is { } targetGeneration)
        {
            transition.Source.Retired = true;
            transition.Entry.Current = targetGeneration;
            transition.Entry.Generations = transition.TargetGenerations!;
        }
    }

    private void CollectIdleEntriesLocked(
        long now,
        bool stopAfterOne,
        ref List<IDisposable>? dispose)
    {
        _reclaimScanCount++;
        List<AdmissionPartitionKey>? keys = null;
        foreach (var pair in _entries)
        {
            _reclaimEntriesVisited++;
            if (pair.Value.References != 0 || !pair.Value.IsIdle ||
                _timeProvider.GetElapsedTime(pair.Value.IdleSince, now) < _options.IdleTimeout)
                continue;
            (keys ??= []).Add(pair.Key);
            if (stopAfterOne)
                break;
        }
        if (keys is not null)
            foreach (var key in keys)
            {
                var entry = _entries[key];
                CollectAllEntryStateLocked(entry, ref dispose);
                _entries.Remove(key);
                SharpLinkTelemetry.AddAdmissionActivePartitions(-1);
            }
        RecomputeIdleExpiryHintLocked(now);
    }

    private void RecomputeIdleExpiryHintLocked(long now)
    {
        var hasIdle = false;
        var earliest = 0L;
        var longest = TimeSpan.Zero;
        foreach (var entry in _entries.Values)
        {
            if (entry.References != 0 || !entry.IsIdle)
                continue;
            var elapsed = _timeProvider.GetElapsedTime(entry.IdleSince, now);
            if (!hasIdle || elapsed > longest)
            {
                hasIdle = true;
                earliest = entry.IdleSince;
                longest = elapsed;
            }
        }
        _hasIdleExpiryHint = hasIdle;
        _earliestIdleSince = hasIdle ? earliest : 0;
    }

    private static void CollectRetiredGenerationsLocked(
        AdmissionPartitionEntry entry,
        ref List<IDisposable>? dispose)
    {
        for (var index = entry.Generations.Count - 1; index >= 0; index--)
        {
            var generation = entry.Generations[index];
            if (!generation.Retired ||
                generation.References != 0 ||
                generation.Policy.ProgramReferences != 0)
            {
                continue;
            }

            entry.Generations.RemoveAt(index);
            if (generation.Concurrency is { } concurrency &&
                !ContainsConcurrencyState(entry.Generations, concurrency))
            {
                (dispose ??= []).Add(concurrency);
            }
            if (generation.Rate is { } rate &&
                !ContainsRateState(entry.Generations, rate))
            {
                (dispose ??= []).Add(rate);
            }
        }
    }

    private static bool ContainsConcurrencyState(
        List<AdmissionPartitionRuntimeGeneration> generations,
        ResizableConcurrencyState state)
    {
        foreach (var generation in generations)
            if (ReferenceEquals(generation.Concurrency, state))
                return true;
        return false;
    }

    private static bool ContainsRateState(
        List<AdmissionPartitionRuntimeGeneration> generations,
        AdmissionRateState state)
    {
        foreach (var generation in generations)
            if (ReferenceEquals(generation.Rate, state))
                return true;
        return false;
    }

    private void CollectRetiredPoliciesLocked()
    {
        for (var index = _policies.Count - 1; index >= 0; index--)
        {
            var policy = _policies[index];
            if (ReferenceEquals(policy, _currentPolicy) ||
                policy.ProgramReferences != 0 ||
                ContainsPolicyGenerationLocked(policy))
            {
                continue;
            }
            _policies.RemoveAt(index);
        }
    }

    private bool ContainsPolicyGenerationLocked(AdmissionPartitionPolicyGeneration policy)
    {
        foreach (var entry in _entries.Values)
            foreach (var generation in entry.Generations)
                if (ReferenceEquals(generation.Policy, policy))
                    return true;
        return false;
    }

    private static void CollectAllEntryStateLocked(
        AdmissionPartitionEntry entry,
        ref List<IDisposable>? dispose)
    {
        var states = new HashSet<IDisposable>(ReferenceEqualityComparer.Instance);
        foreach (var generation in entry.Generations)
        {
            if (generation.Concurrency is not null)
                states.Add(generation.Concurrency);
            if (generation.Rate is not null)
                states.Add(generation.Rate);
        }
        foreach (var state in states)
            (dispose ??= []).Add(state);
        entry.Generations.Clear();
    }

    private static void DisposePreparedTransitions(List<PreparedEntryTransition>? prepared)
    {
        if (prepared is null)
            return;
        foreach (var transition in prepared)
        {
            transition.CreatedConcurrency?.Dispose();
            transition.CreatedRate?.Dispose();
        }
    }

    private static void DisposeStates(List<IDisposable>? states)
    {
        if (states is null)
            return;
        foreach (var state in states)
            state.Dispose();
    }

    private readonly record struct AdmissionPartitionKey(string? Value, bool IsDefault)
    {
        internal static AdmissionPartitionKey Default { get; } = new(null, true);
        internal static AdmissionPartitionKey ForUser(string value) => new(value, false);
    }

    private sealed record PreparedEntryTransition(
        AdmissionPartitionEntry Entry,
        AdmissionPartitionRuntimeGeneration Source,
        AdmissionPartitionRuntimeGeneration? TargetGeneration,
        List<AdmissionPartitionRuntimeGeneration>? TargetGenerations,
        AdmissionRateState? TargetRate,
        int? ResizePermitLimit,
        ResizableConcurrencyState? CreatedConcurrency,
        AdmissionRateState? CreatedRate);
}
