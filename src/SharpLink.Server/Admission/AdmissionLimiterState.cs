using System.Threading.RateLimiting;

namespace SharpLink.Server;

/// <summary>
/// Stable concurrency state whose target may be changed without replacing active holders or queued
/// waiters. The state is shared by every overlapping program generation that binds the same logical
/// concurrency component.
/// </summary>
internal sealed partial class ResizableConcurrencyState : RateLimiter
{
    private const long UnversionedTarget = long.MinValue;

    private readonly Lock _gate = new();
    private readonly AdmissionStateKernel? _targetVersionOwner;
    private IWaiter? _waiterHead;
    private IWaiter? _waiterTail;
    private int _waitingCount;
    private int _permitLimit;
    private int _active;
    private int _disposed;
    private int _fastRejectUnavailable;

    internal ResizableConcurrencyState(
        int permitLimit,
        AdmissionStateKernel? targetVersionOwner = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(permitLimit);
        _permitLimit = permitLimit;
        _targetVersionOwner = targetVersionOwner;
    }

    internal int PermitLimit
    {
        get
        {
            lock (_gate)
                return _permitLimit;
        }
    }

    internal int ActiveCount
    {
        get
        {
            lock (_gate)
                return _active;
        }
    }

    internal int WaitingCount
    {
        get
        {
            lock (_gate)
                return _waitingCount;
        }
    }

    internal bool TracksTargetVersion => _targetVersionOwner is not null;

    internal bool IsOwnedBy(AdmissionStateKernel owner) => ReferenceEquals(_targetVersionOwner, owner);

    internal AdmissionStateKernel OwnerKernel
        => _targetVersionOwner ?? throw new InvalidOperationException("Admission concurrency state has no owning kernel.");

    internal static RateLimitLease ReservedPermitSentinel => ReservedPermitLease.Instance;

    /// <summary>Deterministic test seam before an immediate acquisition inspects this state.</summary>
    internal Action? BeforeAttemptAcquireForTests { get; set; }

    /// <summary>
    /// Deterministic test seam after a stable grant version is read but before the state lock is
    /// acquired. Production grant correctness must survive an update starting in this interval.
    /// </summary>
    internal Action? AfterStableGrantVersionReadForTests { get; set; }

    public override TimeSpan? IdleDuration => null;

    public override RateLimiterStatistics? GetStatistics() => null;

    internal bool IsLeaseFromTargetVersion(RateLimitLease lease, long targetVersion)
        => lease is VersionedConcurrencyLease concurrencyLease &&
           ReferenceEquals(concurrencyLease.State, this) &&
           concurrencyLease.TargetVersion == targetVersion;

    protected override RateLimitLease AttemptAcquireCore(int permitCount)
    {
        ValidatePermitCount(permitCount);

        if (Volatile.Read(ref _fastRejectUnavailable) != 0)
            return FailedLease.Instance;

        return AttemptAcquireStableCore();
    }

    private RateLimitLease AttemptAcquireStableCore()
    {
        BeforeAttemptAcquireForTests?.Invoke();

        lock (_gate)
            return TryReserveImmediatePermitLocked() ? new ConcurrencyLease(this) : FailedLease.Instance;
    }

    internal bool TryReserveImmediatePermit()
    {
        if (Volatile.Read(ref _fastRejectUnavailable) != 0)
            return false;
        BeforeAttemptAcquireForTests?.Invoke();
        lock (_gate)
            return TryReserveImmediatePermitLocked();
    }

    private bool TryReserveImmediatePermitLocked()
    {
        if (_disposed != 0 || _waitingCount != 0 || _active >= _permitLimit)
            return false;
        _active++;
        RefreshFastRejectStateLocked();
        return true;
    }

    internal ValueTask<RateLimitLease> AcquireAsyncForAdmission(
        bool captureTargetVersion,
        CancellationToken cancellationToken,
        bool useReservedSentinel = false)
    {
        if (!captureTargetVersion || _targetVersionOwner is null)
            return AcquireAsyncUnversioned(cancellationToken, forAdmission: true, useReservedSentinel);
        return AcquireAsyncVersioned(cancellationToken, forAdmission: true);
    }

    protected override ValueTask<RateLimitLease> AcquireAsyncCore(
        int permitCount,
        CancellationToken cancellationToken)
    {
        ValidatePermitCount(permitCount);
        return _targetVersionOwner is null
            ? AcquireAsyncUnversioned(cancellationToken, forAdmission: false)
            : AcquireAsyncVersioned(cancellationToken, forAdmission: false);
    }

    private ValueTask<RateLimitLease> AcquireAsyncVersioned(CancellationToken cancellationToken, bool forAdmission)
    {
        if (cancellationToken.IsCancellationRequested)
            return ValueTask.FromCanceled<RateLimitLease>(cancellationToken);

        var versionOwner = _targetVersionOwner ??
            throw new InvalidOperationException("Versioned admission acquisition requires a target owner.");
        while (true)
        {
            var targetVersion = versionOwner.ReadStableConcurrencyTargetVersion();
            IReceiptWaiter? waiter = null;
            RateLimitLease? immediateLease = null;

            lock (_gate)
            {
                if (_disposed != 0)
                    return ValueTask.FromResult<RateLimitLease>(FailedLease.Instance);
                if (!versionOwner.IsConcurrencyTargetVersionCurrent(targetVersion))
                    continue;

                if (_waitingCount == 0 && _active < _permitLimit)
                {
                    _active++;
                    if (!versionOwner.IsConcurrencyTargetVersionCurrent(targetVersion))
                    {
                        _active--;
                        continue;
                    }
                    RefreshFastRejectStateLocked();
                    immediateLease = new VersionedConcurrencyLease(this, targetVersion);
                }
                else
                {
                    waiter = RentWaiterLocked(cancellationToken, captureTargetVersion: true, forAdmission);
                    EnqueueWaiterLocked(waiter);
                }
            }

            if (immediateLease is not null)
                return ValueTask.FromResult<RateLimitLease>(immediateLease);
            if (waiter is null)
                continue;

            return RegisterWaiter(waiter);
        }
    }

    private ValueTask<RateLimitLease> AcquireAsyncUnversioned(
        CancellationToken cancellationToken,
        bool forAdmission,
        bool useReservedSentinel = false)
    {
        IReceiptWaiter waiter;
        lock (_gate)
        {
            if (_disposed != 0)
                return ValueTask.FromResult<RateLimitLease>(FailedLease.Instance);

            if (_waitingCount == 0 && _active < _permitLimit)
            {
                _active++;
                RefreshFastRejectStateLocked();
                RateLimitLease immediateLease = useReservedSentinel && _targetVersionOwner is not null
                    ? ReservedPermitLease.Instance
                    : new ConcurrencyLease(this);
                return ValueTask.FromResult(immediateLease);
            }

            waiter = RentWaiterLocked(
                cancellationToken,
                captureTargetVersion: false,
                forAdmission,
                useReservedSentinel: useReservedSentinel && _targetVersionOwner is not null);
            EnqueueWaiterLocked(waiter);
        }

        return RegisterWaiter(waiter);
    }

    internal void Resize(int permitLimit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(permitLimit);
        IWaiter? granted = null;
        lock (_gate)
        {
            if (_disposed != 0)
                throw new ObjectDisposedException(nameof(ResizableConcurrencyState));
            _permitLimit = permitLimit;
            if (_targetVersionOwner is null)
                granted = GrantWaitersLocked();
            RefreshFastRejectStateLocked();
        }
        CompleteGranted(granted, UnversionedTarget);
    }

    internal void GrantWaitersAfterTargetCommit()
        => GrantWaitersForStableTarget();

    protected override void Dispose(bool disposing)
    {
        if (!disposing)
            return;

        IWaiter? failed;
        ReservedDeadlines? deadlines;
        lock (_gate)
        {
            if (_disposed != 0)
                return;
            _disposed = 1;
            _retainedAdmissionWaiters = null;
            _retainedAdmissionWaiterCount = 0;
            RefreshFastRejectStateLocked();
            failed = DetachAllWaitersLocked();
            deadlines = _reservedDeadlines;
            _reservedDeadlines = null;
        }

        deadlines?.Dispose();
        CompleteFailed(failed);
    }

    internal void ReleaseReservedPermit() => ReleasePermit();

    private void ReleasePermit()
    {
        lock (_gate)
        {
            if (_active <= 0)
                throw new InvalidOperationException("Admission concurrency permit count underflowed.");
            _active--;
            RefreshFastRejectStateLocked();
            if (_disposed != 0)
                return;
        }

        GrantWaitersForStableTarget();
    }

    private void GrantWaitersForStableTarget()
    {
        var versionOwner = _targetVersionOwner;
        if (versionOwner is null)
        {
            IWaiter? granted;
            lock (_gate)
            {
                if (_disposed != 0)
                    return;
                granted = GrantWaitersLocked();
                RefreshFastRejectStateLocked();
            }
            CompleteGranted(granted, UnversionedTarget);
            return;
        }

        while (true)
        {
            var targetVersion = versionOwner.ReadStableConcurrencyTargetVersion();
            AfterStableGrantVersionReadForTests?.Invoke();

            IWaiter? granted = null;
            var retry = false;
            lock (_gate)
            {
                if (_disposed != 0)
                    return;

                if (!versionOwner.IsConcurrencyTargetVersionCurrent(targetVersion))
                {
                    retry = true;
                }
                else
                {
                    granted = GrantWaitersLocked();
                    RefreshFastRejectStateLocked();
                }
            }

            if (retry)
                continue;

            CompleteGranted(granted, targetVersion);
            return;
        }
    }

    private IWaiter? GrantWaitersLocked()
    {
        IWaiter? grantedHead = null;
        IWaiter? grantedTail = null;
        while (_active < _permitLimit && _waiterHead is not null)
        {
            var waiter = DequeueWaiterLocked();
            _active++;
            if (grantedTail is null)
                grantedHead = waiter;
            else
                grantedTail.State.Next = waiter;
            grantedTail = waiter;
        }

        return grantedHead;
    }

    private void RefreshFastRejectStateLocked()
    {
        var unavailable = _disposed != 0 || _active >= _permitLimit ? 1 : 0;
        if (_fastRejectUnavailable != unavailable)
            Volatile.Write(ref _fastRejectUnavailable, unavailable);
    }

    internal void CancelWaiter(IWaiter waiter)
    {
        var removed = false;
        lock (_gate)
            removed = RemoveWaiterLocked(waiter);
        if (removed && waiter.State.TryRetireRegistration(out _))
            waiter.PublishCanceled(waiter.State.CancellationToken);
    }

    private void EnqueueWaiterLocked(IWaiter waiter)
    {
        ref var state = ref waiter.State;
        state.IsQueued = true;
        state.Previous = _waiterTail;
        if (_waiterTail is null)
            _waiterHead = waiter;
        else
            _waiterTail.State.Next = waiter;
        _waiterTail = waiter;
        _waitingCount++;
    }

    private IWaiter DequeueWaiterLocked()
    {
        var waiter = _waiterHead ??
            throw new InvalidOperationException("Admission concurrency waiter queue was unexpectedly empty.");
        ref var state = ref waiter.State;
        var next = state.Next;
        _waiterHead = next;
        if (next is null)
            _waiterTail = null;
        else
            next.State.Previous = null;
        state.Previous = null;
        state.Next = null;
        state.IsQueued = false;
        _waitingCount--;
        return waiter;
    }

    private bool RemoveWaiterLocked(IWaiter waiter)
    {
        ref var state = ref waiter.State;
        if (!state.IsQueued)
            return false;

        var previous = state.Previous;
        var next = state.Next;
        if (previous is null)
            _waiterHead = next;
        else
            previous.State.Next = next;
        if (next is null)
            _waiterTail = previous;
        else
            next.State.Previous = previous;
        state.Previous = null;
        state.Next = null;
        state.IsQueued = false;
        _waitingCount--;
        return true;
    }

    private IWaiter? DetachAllWaitersLocked()
    {
        var head = _waiterHead;
        _waiterHead = null;
        _waiterTail = null;
        _waitingCount = 0;
        for (var waiter = head; waiter is not null;)
        {
            ref var state = ref waiter.State;
            state.Previous = null;
            state.IsQueued = false;
            waiter = state.Next;
        }
        return head;
    }

    private void CompleteGranted(IWaiter? granted, long targetVersion)
    {
        while (granted is not null)
        {
            ref var state = ref granted.State;
            var next = state.Next;
            state.Next = null;
            if (state.TryRetireRegistration(out bool mayRetain))
            {
                RateLimitLease lease = state.CaptureTargetVersion
                    ? new VersionedConcurrencyLease(this, targetVersion)
                    : state.UseReservedSentinel
                        ? ReservedPermitLease.Instance
                        : new ConcurrencyLease(this);
                granted.Publish(lease, mayRetain);
            }
            granted = next;
        }
    }

    private static void CompleteFailed(IWaiter? failed)
    {
        while (failed is not null)
        {
            ref var state = ref failed.State;
            var next = state.Next;
            state.Next = null;
            if (state.TryRetireRegistration(out _))
                failed.Publish(FailedLease.Instance, mayRetain: false);
            failed = next;
        }
    }

    private static void ValidatePermitCount(int permitCount)
    {
        if (permitCount != 1)
            throw new ArgumentOutOfRangeException(nameof(permitCount), "Admission limiters acquire exactly one permit.");
    }

    private sealed class ConcurrencyLease(ResizableConcurrencyState state) : RateLimitLease
    {
        private ResizableConcurrencyState? _owner = state;

        public override bool IsAcquired => true;

        public override IEnumerable<string> MetadataNames => [];

        public override bool TryGetMetadata(string metadataName, out object? metadata)
        {
            metadata = null;
            return false;
        }

        protected override void Dispose(bool disposing)
            => Interlocked.Exchange(ref _owner, null)?.ReleasePermit();
    }

    private sealed class VersionedConcurrencyLease(
        ResizableConcurrencyState state,
        long targetVersion) : RateLimitLease
    {
        private ResizableConcurrencyState? _owner = state;

        internal ResizableConcurrencyState? State => Volatile.Read(ref _owner);
        internal long TargetVersion { get; } = targetVersion;

        public override bool IsAcquired => true;

        public override IEnumerable<string> MetadataNames => [];

        public override bool TryGetMetadata(string metadataName, out object? metadata)
        {
            metadata = null;
            return false;
        }

        protected override void Dispose(bool disposing)
            => Interlocked.Exchange(ref _owner, null)?.ReleasePermit();
    }

    private sealed class ReservedPermitLease : RateLimitLease
    {
        internal static ReservedPermitLease Instance { get; } = new();

        public override bool IsAcquired => true;

        public override IEnumerable<string> MetadataNames => [];

        public override bool TryGetMetadata(string metadataName, out object? metadata)
        {
            metadata = null;
            return false;
        }
    }

    private sealed class FailedLease : RateLimitLease
    {
        internal static FailedLease Instance { get; } = new();

        public override bool IsAcquired => false;

        public override IEnumerable<string> MetadataNames => [];

        public override bool TryGetMetadata(string metadataName, out object? metadata)
        {
            metadata = null;
            return false;
        }
    }
}

/// <summary>
/// Immutable rate-policy view. Every FixedWindow uses a stable shared counter; TokenBucket and
/// SlidingWindow keep the existing #333 implementation. Algorithm identity changes are generation
/// boundaries rather than history translations.
/// </summary>
internal sealed partial class AdmissionRateState : RateLimiter
{
    private readonly AdmissionDynamicRateState? _state;
    private readonly AdmissionRateStateDefinition _definition;

    private AdmissionRateState(AdmissionDynamicRateState state)
    {
        _state = state;
        _definition = state.Definition;
    }

    internal AdmissionRateStateDefinition Definition => _definition;

    internal object LineageIdentity => _fixedCounter ?? (object)_state!.Lineage;

    internal int WaitingCount => _fixedCounter?.WaitingCount ?? _state!.WaitingCount;

    internal int RetainedLegacyWaitersForTests => _state!.RetainedWaitersForTests;

    internal long TransitionDebtForDiagnostics => _state?.TransitionDebtForDiagnostics ?? 0;

    internal long TransitionBarrierExpiryForDiagnostics => _state?.TransitionBarrierExpiryForDiagnostics ?? 0;


    internal void OnPublished()
    {
        if (_fixedCounter is not null)
            OnFixedPublished();
    }

    internal static AdmissionRateState Create(
        SharpLinkAdmissionRuleOptions options,
        TimeProvider timeProvider,
        AdmissionRateState? transitionSource = null)
    {
        var definition = AdmissionRateStateDefinition.Create(options.RateLimit);
        var canUseStableFixedWindow = definition.Kind == AdmissionRateStateKind.FixedWindow;
        if (canUseStableFixedWindow)
        {
            var fixedOptions = (SharpLinkFixedWindowLimitOptions)options.RateLimit!;
            if (transitionSource?._fixedCounter is not null)
                return transitionSource.CreateFixedSuccessor(definition, fixedOptions.UpdateActivation);
            return new AdmissionRateState(definition, timeProvider);
        }

        // TokenBucket/SlidingWindow keep the existing #333 implementation. A source from the
        // specialized FixedWindow model deliberately starts a fresh algorithm generation.
        var state = new AdmissionDynamicRateState(
            definition,
            timeProvider,
            transitionSource?._state?.Lineage);
        return new AdmissionRateState(state);
    }

    internal void CommitTransitionTo(AdmissionRateState? target)
    {
        if (_fixedCounter is not null)
        {
            if (target?._fixedCounter is not null && ReferenceEquals(_fixedCounter, target._fixedCounter))
                CommitFixedTransitionTo(target);
            return;
        }

        if (target?._state is not null && ReferenceEquals(_state!.Lineage, target._state.Lineage))
            _state.CommitTransitionTo(target._state);
        else
            _state!.CommitTransitionTo(null);
    }

    public override TimeSpan? IdleDuration => null;

    public override RateLimiterStatistics? GetStatistics() => null;

    protected override RateLimitLease AttemptAcquireCore(int permitCount)
        => _fixedCounter is not null
            ? AttemptAcquireFixed(permitCount)
            : _state!.AttemptAcquire(permitCount);

    internal ValueTask<RateLimitLease> AcquireAsyncForAdmission(CancellationToken cancellationToken)
        => cancellationToken.IsCancellationRequested
            ? ValueTask.FromCanceled<RateLimitLease>(cancellationToken)
            : _fixedCounter is not null
                ? AcquireFixedAsync(1, cancellationToken, forAdmission: true)
                : _state!.AcquireAsync(1, cancellationToken, forAdmission: true);

    protected override ValueTask<RateLimitLease> AcquireAsyncCore(
        int permitCount,
        CancellationToken cancellationToken)
        => _fixedCounter is not null
            ? AcquireFixedAsync(permitCount, cancellationToken)
            : _state!.AcquireAsync(permitCount, cancellationToken);

    protected override void Dispose(bool disposing)
    {
        if (!disposing)
            return;
        if (_fixedCounter is not null)
            DisposeFixed();
        _state?.Dispose();
    }
}
