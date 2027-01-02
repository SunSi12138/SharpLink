using System.Runtime.InteropServices;
using IdentityKey = (long Contract, string? Tenant, string Subject);

namespace SharpLink;

/// <summary>Business execution quotas shared by native sessions and local gateways.</summary>
public sealed record NodeAdmissionPolicy(int MaxCalls, int MaxCallsPerContract, int MaxCallsPerMethod,
    int MaxCallsPerIdentity, int MaxQueue = 0, int MaxCallsPerSecond = int.MaxValue, int MaxActiveIdentities = 4096)
{
    internal void Validate()
    {
        if (MaxCalls < 1 || MaxCallsPerContract < 1 || MaxCallsPerMethod < 1 || MaxCallsPerIdentity < 1 || MaxQueue < 0 ||
            MaxCallsPerSecond < 1 || MaxActiveIdentities < 1)
            throw new ArgumentOutOfRangeException(nameof(NodeAdmissionPolicy));
    }
}

/// <summary>Live business execution counts across all endpoints. Identity partitions include
/// previously admitted identities still held by queued calls.</summary>
public readonly record struct NodeAdmissionSnapshot(int Active, int Queued, int IdentityPartitions, long DroppedNotifications);

/// <summary>Cumulative rejections by limiting resource. Queue admission and waiting do not count as rejections.</summary>
public readonly record struct NodeAdmissionRejections(long Handshake, long Session, long Node, long Contract,
    long Method, long Identity, long Partition, long Rate, long Queue);

public sealed partial class SharpLinkNode
{
    // All updates and snapshots run inside the existing node admission lock.
    // No observer callbacks, identity labels or per-request metrics allocations.
    private NodeAdmissionRejections _rejections;

    /// <summary>Gets lifetime rejection totals across endpoints and admission policy changes.</summary>
    public NodeAdmissionRejections AdmissionRejections
    {
        get { lock (_gate) return _rejections; }
    }

    // Under the node gate, repeated calls on a single partition need no
    // hashing. Other active partitions share a lazily allocated dictionary.
    // A vacant first slot must never split a key already in that dictionary.
    private sealed class ActiveCounts<TKey> where TKey : notnull
    {
        private TKey _first = default!;
        private int _calls;
        private Dictionary<TKey, int>? _others;
        internal int Count => (_calls == 0 ? 0 : 1) + (_others?.Count ?? 0);

        private bool IsFirst(TKey key) => _calls != 0 && EqualityComparer<TKey>.Default.Equals(_first, key);

        internal int Get(TKey key) => IsFirst(key) ? _calls : _others?.GetValueOrDefault(key) ?? 0;

        internal void Enter(TKey key)
        {
            if (IsFirst(key)) ++_calls;
            else if (_calls == 0 && _others?.ContainsKey(key) != true) (_first, _calls) = (key, 1);
            else ++CollectionsMarshal.GetValueRefOrAddDefault(_others ??= [], key, out _);
        }

        internal bool Leave(TKey key)
        {
            if (IsFirst(key))
            {
                if (--_calls != 0) return false;
                _first = default!;
                return true;
            }
            var others = _others!;
            return --CollectionsMarshal.GetValueRefOrNullRef(others, key) == 0 && others.Remove(key);
        }
    }

    private readonly Guid _admissionOwner = Guid.NewGuid();
    private readonly ActiveCounts<(long Contract, long Method)> _byMethod = new();
    private NodeAdmissionPolicy _policy;
    private long _admissionRevision, _dropped;
    private int _queued;
    // Under _gate, mark changes that could release a previously full quota.
    // A newly free slot must not use a timestamp from before the release.
    private long _capacityRevision, _partitionRevision, _partitionOwner;
    private int _capacitySamples;
    private QuotaSamples<long> _samplingContracts;
    private QuotaSamples<(long Contract, long Method)> _samplingMethods;
    private QuotaSamples<IdentityKey> _samplingIdentities;
    private Dictionary<IdentityKey, long>? _sampledPartitions;

    // Only custom clocks have an interval between validation and charging.
    // Keep a shared release stamp for overlapping samples of the same quota.
    private readonly record struct QuotaStamp(long Revision, bool Overflow);
    private struct QuotaSamples<TKey> where TKey : notnull
    {
        private Dictionary<TKey, (int Readers, long Revision)>? _samples;
        private long _revision, _overflowReset;
        private int _overflowReaders;
        private Dictionary<TKey, long>? _overflowReleases;

        internal QuotaStamp Begin(TKey key, int bound)
        {
            var samples = _samples ??= [];
            if (samples.Count >= bound && !samples.ContainsKey(key))
            {
                ++_overflowReaders;
                return new(_revision, true);
            }
            ref var sample = ref CollectionsMarshal.GetValueRefOrAddDefault(samples, key, out _);
            ++sample.Readers;
            return new(_revision, false);
        }

        internal void Release(TKey key, int bound)
        {
            ++_revision;
            var samples = _samples!;
            if (samples.TryGetValue(key, out var sample)) samples[key] = (sample.Readers, _revision);
            if (_overflowReaders == 0) return;

            // Slow readers can occupy every slot. For other readers remember
            // releases instead, falling back to a retry only on overflow of
            // this second bound. A key may have both kinds of reader.
            var releases = _overflowReleases ??= [];
            if (releases.Count >= bound && !releases.ContainsKey(key))
            {
                _overflowReset = _revision;
                _overflowReleases = null;
            }
            else releases[key] = _revision;
        }

        internal bool End(TKey key, QuotaStamp stamp)
        {
            if (stamp.Overflow)
            {
                var changed = _overflowReset > stamp.Revision || _overflowReleases?.GetValueOrDefault(key) > stamp.Revision;
                if (--_overflowReaders == 0) _overflowReleases = null;
                return changed;
            }
            ref var sample = ref CollectionsMarshal.GetValueRefOrNullRef(_samples!, key);
            var released = sample.Revision > stamp.Revision;
            if (--sample.Readers == 0) _samples!.Remove(key);
            return released;
        }
    }

    private readonly record struct CapacitySample(IdentityKey Key, long Method, long Shared, long Partitions, long? Owner,
        QuotaStamp ContractStamp, QuotaStamp MethodStamp, QuotaStamp IdentityStamp);

    private CapacitySample BeginCapacitySample(IdentityKey key, long method)
    {
        // An existing partition remains usable across unrelated partition
        // releases only if ownership is continuous, including queued holds.
        long? owner = null;
        if (_byIdentity.Get(key) != 0 || _idleIdentities?.Contains(key) == true)
        {
            ref var stamp = ref CollectionsMarshal.GetValueRefOrAddDefault(_sampledPartitions ??= [], key, out var exists);
            if (!exists) stamp = ++_partitionOwner;
            owner = stamp;
        }
        ++_capacitySamples;
        var bound = _policy.MaxActiveIdentities;
        return new(key, method, _capacityRevision, _partitionRevision, owner, _samplingContracts.Begin(key.Contract, bound),
            _samplingMethods.Begin((key.Contract, method), bound), _samplingIdentities.Begin(key, bound));
    }

    private bool EndCapacitySample(in CapacitySample before)
    {
        --_capacitySamples;
        var key = before.Key;
        // All three readers must leave even if a higher-level quota changed.
        var changed = _samplingContracts.End(key.Contract, before.ContractStamp);
        changed |= _samplingMethods.End((key.Contract, before.Method), before.MethodStamp);
        changed |= _samplingIdentities.End(key, before.IdentityStamp);
        return changed || before.Shared != _capacityRevision ||
            before.Partitions != _partitionRevision && (before.Owner == null || _sampledPartitions == null ||
                !_sampledPartitions.TryGetValue(key, out var owner) || before.Owner != owner);
    }

    private void ReleasePartition(IdentityKey key)
    {
        _sampledPartitions?.Remove(key);
        if (IdentityPartitions == _policy.MaxActiveIdentities - 1) ++_partitionRevision;
    }

    private long _windowStart;
    private int _windowCalls;
    private TimeSpan RateDelay(long now, long frequency)
    {
        // A nested or concurrent admission may already have opened a newer
        // window, in which case none of its time has elapsed here.
        var elapsed = Math.Max(0, unchecked(now - _windowStart));
        if (_windowCalls == 0 || elapsed >= frequency)
        {
            _windowStart = now;
            _windowCalls = 0;
        }
        return _windowCalls < _policy.MaxCallsPerSecond ? Timeout.InfiniteTimeSpan :
            SharpLinkTime.GetRemaining(frequency, elapsed, frequency);
    }
    private TaskCompletionSource? _capacity;

    /// <summary>Gets the current admission policy revision.</summary>
    public long AdmissionRevision => Volatile.Read(ref _admissionRevision);
    /// <summary>Current admission policy revision and owner, including the initial revision zero.</summary>
    public RpcChangeRevision AdmissionRevisionStamp => new(PublisherEpoch, _admissionOwner, AdmissionRevision);

    /// <summary>Gets an instantaneous read of business execution and queue ownership.</summary>
    public NodeAdmissionSnapshot AdmissionSnapshot
    {
        get { lock (_gate) return new(_calls, _queued, IdentityPartitions, _dropped); }
    }

    /// <summary>Publishes new admission limits without resetting active counts or evicting calls.</summary>
    public ValueTask<ChangeReceipt> UpdateAdmissionAsync(NodeAdmissionPolicy policy, long? expectedRevision = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var revision = expectedRevision ?? AdmissionRevision;
        policy.Validate();
        lock (_gate)
        {
            CheckMutable(cancellationToken);
            if (revision != _admissionRevision) throw Conflict();
            static bool Relaxed(int count, int current, int next) => count >= current && next > current;
            if (Relaxed(_calls, _policy.MaxCalls, policy.MaxCalls) ||
                Relaxed(_calls, _policy.MaxCallsPerContract, policy.MaxCallsPerContract) ||
                Relaxed(_calls, _policy.MaxCallsPerMethod, policy.MaxCallsPerMethod) ||
                Relaxed(_calls, _policy.MaxCallsPerIdentity, policy.MaxCallsPerIdentity) ||
                Relaxed(_windowCalls, _policy.MaxCallsPerSecond, policy.MaxCallsPerSecond))
                ++_capacityRevision;
            if (Relaxed(IdentityPartitions, _policy.MaxActiveIdentities, policy.MaxActiveIdentities))
                ++_partitionRevision;
            _policy = policy;
            SignalCapacity();
            return new(RecordChange(_admissionOwner, ++_admissionRevision, new Retirement([])));
        }
    }

    /// <summary>Attempts an admission policy update and reports expected conflicts.</summary>
    public ValueTask<ChangeResult<ChangeReceipt>> TryUpdateAdmissionAsync(NodeAdmissionPolicy policy,
        long? expectedRevision = null, CancellationToken cancellationToken = default)
        => ChangeResult<ChangeReceipt>.TryAsync(() => UpdateAdmissionAsync(policy, expectedRevision, cancellationToken));

    private void SignalCapacity()
    {
        _capacity?.TrySetResult();
        _capacity = null;
    }

    // A session can expire while a call is waiting indefinitely for a method
    // slot. Recheck queued calls without cancelling already admitted handlers.
    private int _sessionExpiryRevision;
    internal void WakeAdmissionOnSessionExpiry()
    {
        lock (_gate)
        {
            ++_sessionExpiryRevision;
            SignalCapacity();
        }
    }

    private readonly ActiveCounts<long> _byContract = new();
    private readonly ActiveCounts<IdentityKey> _byIdentity = new();
    // A new waiter cannot claim a partition until admitted. Once admitted, the
    // key stays charged while any of its callers are queued, even between leases.
    private ActiveCounts<IdentityKey>? _waitingByIdentity;
    private HashSet<IdentityKey>? _idleIdentities;
    private int IdentityPartitions => _byIdentity.Count + (_idleIdentities?.Count ?? 0);
    private int _calls;
    private readonly ActiveCounts<string> _physicalCalls = new();
    private readonly Dictionary<string, TaskCompletionSource> _sessionClosing = [];

    private bool Visible(RpcRegistration owner, string endpoint, SharpLinkAuthenticationContext? auth,
        DateTimeOffset? now = null)
        => InScope(owner, endpoint, auth) && auth?.IsExpiredOn(Clock, now) != true;

    private bool InScope(RpcRegistration owner, string endpoint, SharpLinkAuthenticationContext? auth)
        => owner.Exposure.Endpoints.Contains(endpoint) && _endpoints.TryGetValue(endpoint, out var policy)
           && (policy.Anonymous || auth != null)
           && (owner.Exposure.Scope is not { } scope || auth?.HasScope(scope) == true);

    private long _catalogRevision;

    internal IReadOnlyList<(SharpLinkGeneratedContractDescriptor Contract, ISharpLinkGeneratedAssemblyManifest Manifest)>
        Discover(PeerSession session, out long revision)
    {
        var now = SampleExpiryClock(session);
        lock (_gate)
        {
            revision = _catalogRevision;
            if (_state != NodeState.Running || !_endpoints[session.EndpointName].Discoverable) return [];
            session.WatchingCatalog = true;
            var result = new List<(SharpLinkGeneratedContractDescriptor, ISharpLinkGeneratedAssemblyManifest)>();
            foreach (var (id, registration) in _directory)
            {
                if (!Visible(registration, session.EndpointName, session.Authentication, now)) continue;
                var service = SelectSchema(registration, id, session.SessionId);
                if (session.PortableOnly && !service.Portable) continue;
                var permitted = service.Contract.Methods.Where(m => registration.Exposure.Permits(m.Name, session.Authentication)).ToArray();
                if (permitted.Length != 0)
                    result.Add((service.Contract with { Methods = Array.AsReadOnly(permitted) }, service.Manifest));
            }
            return result;
        }
    }

    internal IReadOnlyList<SharpLinkGeneratedMethodDescriptor> DiscoverGateway(RpcRegistration registration,
        string endpoint, SharpLinkAuthenticationContext? auth, out long revision)
    {
        var now = SampleExpiryClock(auth);
        lock (_gate)
        {
            revision = _catalogRevision;
            if (_state != NodeState.Running || registration.Removed != null ||
                !_endpoints.TryGetValue(endpoint, out var policy) || policy is not { Listen: null, Dial: null, Discoverable: true } ||
                !Visible(registration, endpoint, auth, now)) return [];
            return registration.Primary.Values.SelectMany(item => item.Contract.Methods)
                .Where(m => registration.Exposure.Permits(m.Name, auth)).ToArray();
        }
    }

    internal (ServiceGeneration Service, Expose Exposure, long Revision) Select(PeerSession session, long contract,
        RpcGenerationSelection? selection, bool schema)
    {
        var now = SampleExpiryClock(session);
        lock (_gate)
        {
            if (_state != NodeState.Running || !_directory.TryGetValue(contract, out var owner) ||
                !Visible(owner, session.EndpointName, session.Authentication, now))
                throw new SharpLinkException(SharpLinkErrorCode.NotFound, "The contract is unavailable.");
            if (selection != null && (owner.Exposure.GenerationScope is not { } scope || session.Authentication?.HasScope(scope) != true))
                throw new SharpLinkException(SharpLinkErrorCode.AuthorizationDenied, "Generation selection is not permitted.");
            ServiceGeneration service;
            if (selection?.Target is { } target)
            {
                if (target.PublisherEpoch != PublisherEpoch || target.RegistrationId != owner.RegistrationId)
                    throw new SharpLinkException(SharpLinkErrorCode.RouteRetired, "The target registration changed.");
                ValidateGrant(session, contract, target.Generation, now);
                var primary = owner.Primary[contract];
                service = primary.Generation == target.Generation ? primary : owner.Staged![contract];
            }
            else if (schema && selection == null) service = SelectSchema(owner, contract, session.SessionId);
            else service = Select(owner, contract, session.SessionId, selection?.GetBucket(session.Authentication));
            return (service, owner.Exposure, owner.Version);
        }
    }

    // The caller holds _gate during both route creation and session publication.
    // A surviving generation can have a different weight by the time Ready is published.
    internal int ValidateGrant(PeerSession session, long contract, long generation, DateTimeOffset? now)
    {
        if (_state != NodeState.Running || !_directory.TryGetValue(contract, out var owner) ||
            !Visible(owner, session.EndpointName, session.Authentication, now) ||
            owner.Primary[contract].Generation != generation &&
            (owner.Staged?.GetValueOrDefault(contract)?.Generation != generation ||
             owner.Rollout?.Windows.GetValueOrDefault((session.SessionId, contract))?.Current.Suspended == true))
            throw new SharpLinkException(SharpLinkErrorCode.RouteRetired, "The route changed during binding.");
        // Compare the share of this generation even if a promotion changed its role.
        if (owner.Staged == null) return 100;
        return owner.Primary[contract].Generation == generation ? 100 - owner.Weight : owner.Weight;
    }

    internal PeerFrame GrantRoutes(PeerSession session, ServiceGeneration service, long revision, Func<int, PeerFrame> grant)
    {
        var now = SampleExpiryClock(session);
        lock (_gate)
        {
            var contract = service.Contract.ContractId;
            var weight = ValidateGrant(session, contract, service.Generation, now);
            // The selected generation may still exist after a concurrent weight change.
            if (_directory[contract].Version != revision)
                throw new SharpLinkException(SharpLinkErrorCode.RouteRetired, "The rollout changed during binding.");
            return grant(weight);
        }
    }

    // List, Get and owner-bound Bind must select the same side of a rollout.
    // Keep the bucket local to the serving process and this session. A changed
    // weight or health window still applies on every lookup and may retire it.
    private static ServiceGeneration SelectSchema(RpcRegistration owner, long contract, string sessionId)
        => owner.Staged == null ? owner.Primary[contract] :
            Select(owner, contract, sessionId, (HashCode.Combine(sessionId, contract) & int.MaxValue) % 100);

    private static ServiceGeneration Select(RpcRegistration owner, long contract, string sessionId, int? bucket = null)
        => owner.Staged != null && (bucket ?? Random.Shared.Next(100)) < owner.Weight &&
            owner.Rollout?.Windows.GetValueOrDefault((sessionId, contract))?.Current.Suspended != true
            ? owner.Staged[contract] : owner.Primary[contract];

    internal bool CanDiscoverGateway(RpcRegistration registration, string endpoint, SharpLinkAuthenticationContext? auth)
    {
        var now = SampleExpiryClock(auth);
        lock (_gate) return _state == NodeState.Running && registration.Removed == null &&
            _endpoints.TryGetValue(endpoint, out var policy) && policy is { Listen: null, Dial: null, Discoverable: true } &&
            Visible(registration, endpoint, auth, now) &&
            registration.Primary.Values.All(item => item.Contract.Methods.All(m => registration.Exposure.Permits(m.Name, auth)));
    }

    internal async ValueTask<RpcServiceCall<T>> AcquireAsync<T>(RpcRegistration? registration, string endpoint,
        SharpLinkAuthenticationContext? auth, string sessionId, long contract, long methodId, long? generation, CancellationToken token,
        DeadlineCancellation? cancellation = null, NodeTelemetry.AdmissionTiming? timing = null, RpcServiceCall<T>? slot = null, bool probe = false)
    {
        IdentityKey? queued = null;
        // Gateway admission runs on the caller. Native requests capture
        // their timestamps here and report after leaving the session reader.
        var started = registration == null ? 0 : NodeTelemetry.Queued();
        try
        {
            var selected = generation;
            var resamples = 0;
            while (true)
            {
                if (resamples > 1)
                    await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                Task wait;
                TimeSpan delay;
                var clock = Clock;
                var custom = !ReferenceEquals(clock, TimeProvider.System);
                long timestamp = 0, frequency = 0;
                CapacitySample sample = default;
                int expiryRevision = 0;
                DateTimeOffset? now = null;
                if (custom)
                {
                    // Preserve the order of eligibility checks and pin the generation
                    // across the rate callbacks, including weighted gateway selection.
                    selected = SelectBeforeRateSample(registration, endpoint, auth, sessionId, contract, methodId,
                        selected, token, probe, out sample);
                    try
                    {
                        timestamp = clock.GetTimestamp();
                        frequency = clock.TimestampFrequency;
                        if (auth?.ExpiresAt != null)
                        {
                            token.ThrowIfCancellationRequested();
                            expiryRevision = Volatile.Read(ref _sessionExpiryRevision);
                            now = clock.GetUtcNow();
                        }
                    }
                    catch
                    {
                        lock (_gate) EndCapacitySample(sample);
                        throw;
                    }
                }
                lock (_gate)
                {
                    var capacityChanged = custom && EndCapacitySample(sample);
                    token.ThrowIfCancellationRequested();
                    var service = ResolveAdmission(registration, endpoint, auth, sessionId, ref contract, methodId,
                        selected, probe, now, out var owner, out var method, out var candidate);
                    IdentityKey key = (contract, auth?.TenantId, auth?.Subject ?? string.Empty);
                    var limit = CapacityLimitFor(contract, methodId, key);
                    // A release can make a previously impossible admission appear
                    // to have happened in an earlier rate window. Retry only for a
                    // free slot. Also avoid missing an expiry wakeup before queueing.
                    if (limit == CapacityLimit.None && capacityChanged ||
                        now.HasValue && expiryRevision != _sessionExpiryRevision)
                    {
                        ++resamples;
                        continue;
                    }
                    delay = custom ? RateDelay(timestamp, frequency)
                        : RateDelay(TimeProvider.System.GetTimestamp(), TimeProvider.System.TimestampFrequency);
                    var lease = TryAcquire<T>(registration, sessionId, methodId, cancellation, slot, probe,
                        owner, service, method, candidate, delay, key, limit);
                    if (lease != null) return lease;
                    if (queued is null)
                    {
                        if (_queued >= _policy.MaxQueue)
                        {
                            _rejections = _rejections with { Queue = _rejections.Queue + 1 };
                            throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted,
                                SharpLinkErrorDetails.ResourceExhausted.AdmissionQueue, "Admission queue is full.");
                        }
                        (_waitingByIdentity ??= new()).Enter(key);
                        ++_queued;
                        queued = key;
                    }
                    wait = (_capacity ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                }
                // A real queue wakeup starts a new selection. Clock retries above
                // keep the generation selected for this attempt.
                selected = generation;
                resamples = 0;
                // Keep timer creation outside the timeout handler. A failed
                // clock must release the queue entry, not start a new window.
                var wake = wait.WaitAsync(delay, Clock, token);
                try { await wake.ConfigureAwait(false); }
                catch (TimeoutException) { /* A rate window opened. Recheck all quotas and identity. */ }
            }
        }
        finally
        {
            if (queued is { } waiting)
            {
                lock (_gate)
                {
                    --_queued;
                    if (_waitingByIdentity!.Leave(waiting) && _idleIdentities?.Remove(waiting) == true)
                    {
                        ReleasePartition(waiting);
                        SignalCapacity();
                    }
                }
            }
            timing?.Stop();
            if (started != 0) NodeTelemetry.FinishQueue(started, "admission");
        }
    }

    private void CheckAdmissionOpen(string sessionId)
    {
        if (_state != NodeState.Running || _sessionClosing.ContainsKey(sessionId))
            throw new SharpLinkException(SharpLinkErrorCode.Unavailable, "Node or session is draining.");
    }

    private static bool CheckCandidate(RpcRegistration owner, ServiceGeneration service, long contract, string sessionId)
    {
        var candidate = service == owner.Staged?.GetValueOrDefault(contract);
        if (candidate && owner.Rollout?.Windows.GetValueOrDefault((sessionId, contract))?.Current.Suspended == true)
            throw new SharpLinkException(SharpLinkErrorCode.RouteRetired, "This candidate binding is suspended.");
        return candidate;
    }

    private long SelectBeforeRateSample(RpcRegistration? registration, string endpoint, SharpLinkAuthenticationContext? auth,
        string sessionId, long contract, long methodId, long? generation, CancellationToken token, bool probe,
        out CapacitySample sample)
    {
        DateTimeOffset? now = null;
        if (auth?.ExpiresAt != null)
        {
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                CheckAdmissionScope(registration, endpoint, auth, sessionId, ref contract);
            }
            now = Clock.GetUtcNow();
        }
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            var service = ResolveAdmission(registration, endpoint, auth, sessionId, ref contract, methodId, generation,
                probe, now, out _, out _, out _);
            sample = BeginCapacitySample((contract, auth?.TenantId, auth?.Subject ?? string.Empty), methodId);
            return service.Generation;
        }
    }

    private RpcRegistration CheckAdmissionScope(RpcRegistration? registration, string endpoint,
        SharpLinkAuthenticationContext? auth, string sessionId, ref long contract)
    {
        System.Diagnostics.Debug.Assert(_gate.IsHeldByCurrentThread);
        CheckAdmissionOpen(sessionId);
        if (registration != null)
        {
            if (!_endpoints.TryGetValue(endpoint, out var policy) || policy.Listen != null || policy.Dial != null)
                throw new SharpLinkException(SharpLinkErrorCode.AuthorizationDenied, "Invalid gateway endpoint.");
            // A gateway owns one contract. Keep repeated scope checks on the
            // dictionary's value-type enumerator, without boxing through LINQ.
            var entries = registration.Primary.GetEnumerator();
            if (!entries.MoveNext() || registration.Primary.Count != 1)
                throw new SharpLinkException(SharpLinkErrorCode.RouteRetired, "The service was retired.");
            contract = entries.Current.Key;
        }
        if (!_directory.TryGetValue(contract, out var owner) || registration != null && registration != owner)
            throw new SharpLinkException(SharpLinkErrorCode.RouteRetired, "The service was retired.");
        if (!InScope(owner, endpoint, auth))
            throw new SharpLinkException(SharpLinkErrorCode.AuthorizationDenied, "Method access denied.");
        return owner;
    }

    private ServiceGeneration ResolveAdmission(RpcRegistration? registration, string endpoint,
        SharpLinkAuthenticationContext? auth, string sessionId, ref long contract, long methodId, long? generation,
        bool probe, DateTimeOffset? now, out RpcRegistration owner, out ServiceMethod method, out bool candidate)
    {
        owner = CheckAdmissionScope(registration, endpoint, auth, sessionId, ref contract);
        if (auth?.IsExpiredOn(TimeProvider.System, now) == true)
            throw new SharpLinkException(SharpLinkErrorCode.AuthorizationDenied, "Method access denied.");
        var service = generation == null ? Select(owner, contract, sessionId) : owner.Primary[contract];
        if (generation != null && service.Generation != generation) service = owner.Staged?[contract];
        if (service == null || generation != null && service.Generation != generation ||
            !service.Methods.TryGetValue(methodId, out method!))
            throw new SharpLinkException(SharpLinkErrorCode.RouteRetired, "The method route was retired.");
        if (owner.Exposure.MethodScopes.Count > 0 && !owner.Exposure.Permits(method.Name, auth))
            throw new SharpLinkException(SharpLinkErrorCode.AuthorizationDenied, "Method access denied.");
        if (probe && (owner.Exposure.HealthProbeScope is not { } scope || auth?.HasScope(scope) != true))
            throw new SharpLinkException(SharpLinkErrorCode.AuthorizationDenied, "Health probes are not permitted.");
        candidate = CheckCandidate(owner, service, contract, sessionId);
        return service;
    }

    private enum CapacityLimit { None, Node, Contract, Method, Partition, Identity }

    private CapacityLimit CapacityLimitFor(long contract, long methodId, IdentityKey key)
    {
        if (_calls >= _policy.MaxCalls) return CapacityLimit.Node;
        if (_calls >= _policy.MaxCallsPerContract && _byContract.Get(contract) >= _policy.MaxCallsPerContract)
            return CapacityLimit.Contract;
        if (_calls >= _policy.MaxCallsPerMethod && _byMethod.Get((contract, methodId)) >= _policy.MaxCallsPerMethod)
            return CapacityLimit.Method;
        // A key may still own a partition when only its queued callers remain.
        var partitionsFull = IdentityPartitions >= _policy.MaxActiveIdentities;
        var identityCalls = partitionsFull || _calls >= _policy.MaxCallsPerIdentity ? _byIdentity.Get(key) : 0;
        if (partitionsFull && identityCalls == 0 && _idleIdentities?.Contains(key) != true) return CapacityLimit.Partition;
        return identityCalls >= _policy.MaxCallsPerIdentity ? CapacityLimit.Identity : CapacityLimit.None;
    }

    private RpcServiceCall<T>? TryAcquire<T>(RpcRegistration? registration, string sessionId, long methodId,
        DeadlineCancellation? cancellation, RpcServiceCall<T>? slot, bool probe, RpcRegistration owner,
        ServiceGeneration service, ServiceMethod method, bool candidate, TimeSpan delay, IdentityKey key, CapacityLimit limit)
    {
        if (limit != CapacityLimit.None || delay != Timeout.InfiniteTimeSpan)
        {
            if (method.Descriptor.Kind == RpcMethodKind.OneWay) ++_dropped;
            else if (_policy.MaxQueue > 0) return null;
            var detail = SharpLinkErrorDetails.ResourceExhausted.AdmissionConcurrency;
            if (limit == CapacityLimit.Node)
                _rejections = _rejections with { Node = _rejections.Node + 1 };
            else if (limit == CapacityLimit.Contract)
                _rejections = _rejections with { Contract = _rejections.Contract + 1 };
            else if (limit == CapacityLimit.Method)
                _rejections = _rejections with { Method = _rejections.Method + 1 };
            else if (limit is CapacityLimit.Partition or CapacityLimit.Identity)
            {
                detail = SharpLinkErrorDetails.ResourceExhausted.AdmissionPartitionCapacity;
                _rejections = limit == CapacityLimit.Partition
                    ? _rejections with { Partition = _rejections.Partition + 1 }
                    : _rejections with { Identity = _rejections.Identity + 1 };
            }
            else
            {
                detail = SharpLinkErrorDetails.ResourceExhausted.AdmissionRate;
                _rejections = _rejections with { Rate = _rejections.Rate + 1 };
            }
            throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, detail, "Business capacity exhausted.");
        }
        var contract = key.Contract;
        ++_windowCalls;
        _byMethod.Enter((contract, methodId));
        _calls++;
        _physicalCalls.Enter(sessionId);
        _byContract.Enter(contract);
        if (_idleIdentities is { Count: > 0 } idle) idle.Remove(key);
        _byIdentity.Enter(key);
        var stream = method.Descriptor.HasClientStreams || method.Descriptor.Kind is RpcMethodKind.ServerStreaming or RpcMethodKind.DuplexStreaming;
        service.Acquire(stream);
        // A gateway OneWay upload has a correlated receipt, unlike a plain notification.
        // The gateway completes the sample on that receipt, independently of physical drain.
        var acknowledgedUpload = registration is not null && method.Descriptor.HasClientStreams;
        var sample = candidate && !probe && (method.Descriptor.Kind != RpcMethodKind.OneWay || acknowledgedUpload)
            ? owner.Rollout?.Sample(sessionId, contract) : null;
        var lease = slot ?? new RpcServiceCall<T>(this);
        lease.Initialize(service, method, key.Subject, key.Tenant, sessionId, stream, _inbound.Enter(stream), sample);
        service.Drain.Track(_gate, lease, cancellation);
        _inbound.TrackInbound(_gate, lease, cancellation);
        return lease;
    }

    internal void Return(ServiceGeneration service, long methodId, string identity, string? tenant, string sessionId,
        bool stream, object lease, NodePipeline pipeline, bool deferred)
    {
        lock (_gate)
        {
            var contract = service.Contract.ContractId;
            var key = (contract, tenant, identity);
            if (_capacitySamples != 0)
            {
                if (_calls == _policy.MaxCalls) ++_capacityRevision;
                else if (_byContract.Get(contract) == _policy.MaxCallsPerContract)
                    _samplingContracts.Release(contract, _policy.MaxActiveIdentities);
                else
                {
                    // Identity quotas span methods. A single release can open both.
                    if (_byMethod.Get((contract, methodId)) == _policy.MaxCallsPerMethod)
                        _samplingMethods.Release((contract, methodId), _policy.MaxActiveIdentities);
                    if (_byIdentity.Get(key) == _policy.MaxCallsPerIdentity)
                        _samplingIdentities.Release(key, _policy.MaxActiveIdentities);
                }
            }
            --_calls;
            _byMethod.Leave((contract, methodId));
            SignalCapacity();
            _byContract.Leave(contract);
            if (_byIdentity.Leave(key))
            {
                if (_queued != 0 && _waitingByIdentity!.Get(key) != 0) (_idleIdentities ??= []).Add(key);
                else if (_capacitySamples != 0 || _sampledPartitions != null) ReleasePartition(key);
            }
            pipeline.LeaveInbound(lease, stream);
            service.Drain.Untrack(lease);
            if (!deferred) ReturnPhysical(service, sessionId, stream);
        }
    }

    internal void ReturnCallback(ServiceGeneration service, string sessionId, bool stream)
    {
        lock (_gate) ReturnPhysical(service, sessionId, stream);
    }

    private void ReturnPhysical(ServiceGeneration service, string sessionId, bool stream)
    {
        if (_physicalCalls.Leave(sessionId)) _sessionClosing.GetValueOrDefault(sessionId)?.TrySetResult();
        service.Release(stream);
    }

    internal ValueTask CloseSessionAsync(string sessionId, bool deferBusy = false)
    {
        ServiceGeneration[] current;
        lock (_gate)
        {
            if (_sessionClosing.ContainsKey(sessionId)) return ValueTask.CompletedTask;
            foreach (var (contract, owner) in _directory)
                owner.Rollout?.Windows.Remove((sessionId, contract));
            current = _directory.Values.Distinct().SelectMany(AllGenerations).ToArray();
            foreach (var generation in current) generation.HoldCleanup();
            if (_physicalCalls.Get(sessionId) != 0)
            {
                var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _sessionClosing.Add(sessionId, idle);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                TrackRetirement(release.Task);
                _ = ReleaseAfterCallsAsync(idle.Task, release);
                return deferBusy ? ValueTask.CompletedTask : new(release.Task);
            }
        }
        return new(Task.WhenAll(ReleaseInstances()));

        IEnumerable<Task> ReleaseInstances() =>
            current.Select(generation => generation.CloseSessionAsync(sessionId).AsTask());

        async Task ReleaseAfterCallsAsync(Task idle, TaskCompletionSource release)
        {
            // No caller can cancel physical cleanup. Start every release before
            // joining them and preserve each exception, including cancellation
            // from user disposal that WhenAll would hide behind a sibling fault.
            List<Exception>? failures = null;
            try
            {
                await idle.ConfigureAwait(false);
                foreach (var task in ReleaseInstances().ToArray())
                {
                    try { await task.ConfigureAwait(false); }
                    catch (Exception error) { (failures ??= []).Add(error); }
                }
            }
            catch (Exception error) { (failures ??= []).Add(error); }
            lock (_gate)
            {
                _sessionClosing.Remove(sessionId);
                if (failures == null) release.SetResult();
                else release.SetException(failures);
            }
        }
    }
}
