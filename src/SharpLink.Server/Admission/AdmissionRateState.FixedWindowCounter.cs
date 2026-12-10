using System.Threading.RateLimiting;

namespace SharpLink.Server;

internal sealed partial class AdmissionRateState
{
    private sealed partial class Counter : IAdmissionRateWaiterOwner
    {
        private readonly Lock _gate = new();
        private readonly TimeProvider _timeProvider;
        private AdmissionRateWaitQueue _waiters;
        private AdmissionRateState? _pendingPolicy;
        private ITimer? _timer;
        private long _windowStart;
        private long _activeWindowTimestampTicks;
        private long _consumed;
        private long _nextSequence = 1;
        private long _retiredThroughSequence;
        private long _pendingBoundary;
        private int _activeLimit;
        private int _references = 1;
        private int _disposed;

        internal Counter(int permitLimit, TimeSpan window, TimeProvider timeProvider)
        {
            _timeProvider = timeProvider;
            _activeLimit = permitLimit;
            _activeWindowTimestampTicks = ToTimestampTicks(window.Ticks);
            _windowStart = _timeProvider.GetTimestamp();
        }

        internal int WaitingCount
        {
            get { lock (_gate) return _waiters.Count; }
        }

        internal long Consumed
        {
            get
            {
                lock (_gate)
                {
                    AdvanceLocked(_timeProvider.GetTimestamp());
                    return _consumed;
                }
            }
        }

        internal int ActiveLimit
        {
            get
            {
                lock (_gate)
                {
                    AdvanceLocked(_timeProvider.GetTimestamp());
                    return _activeLimit;
                }
            }
        }

        internal int QueuedLimit => ActiveLimit;

        internal TimeSpan ActiveWindow
        {
            get
            {
                lock (_gate)
                {
                    AdvanceLocked(_timeProvider.GetTimestamp());
                    return TimestampDeltaToTimeSpan(_activeWindowTimestampTicks);
                }
            }
        }

        internal bool HasPendingTarget
        {
            get { lock (_gate) return _pendingPolicy is not null; }
        }

        internal SharpLinkFixedWindowUpdateActivation ResolveActivation(
            long requestedWindowTimestampTicks,
            SharpLinkFixedWindowUpdateActivation requestedActivation)
        {
            lock (_gate)
            {
                ThrowIfDisposedLocked();
                AdvanceLocked(_timeProvider.GetTimestamp());

                var requestedWindowIsActive =
                    requestedWindowTimestampTicks == _activeWindowTimestampTicks;
                var hasPendingTarget = _pendingPolicy is not null;
                if (requestedActivation == SharpLinkFixedWindowUpdateActivation.Immediate)
                {
                    if (!requestedWindowIsActive || hasPendingTarget)
                    {
                        throw new InvalidOperationException(
                            "Immediate FixedWindow updates require the requested Window to be the active Window with no pending Window activation.");
                    }
                    return SharpLinkFixedWindowUpdateActivation.Immediate;
                }

                if (requestedActivation == SharpLinkFixedWindowUpdateActivation.NextWindow)
                    return SharpLinkFixedWindowUpdateActivation.NextWindow;
                if (requestedActivation != SharpLinkFixedWindowUpdateActivation.Automatic)
                    throw new ArgumentOutOfRangeException(nameof(requestedActivation));

                return requestedWindowIsActive && !hasPendingTarget
                    ? SharpLinkFixedWindowUpdateActivation.Immediate
                    : SharpLinkFixedWindowUpdateActivation.NextWindow;
            }
        }

        internal AdmissionRateState CreateSuccessor(
            AdmissionRateStateDefinition definition,
            SharpLinkFixedWindowUpdateActivation activationMode)
        {
            lock (_gate)
            {
                ThrowIfDisposedLocked();
                var sequence = checked(++_nextSequence);
                _references = checked(_references + 1);
                return new AdmissionRateState(definition, this, sequence, activationMode);
            }
        }

        internal void CommitTransition(
            AdmissionRateState source,
            AdmissionRateState target)
        {
            if (!ReferenceEquals(source._fixedCounter, this) || !ReferenceEquals(target._fixedCounter, this))
                throw new InvalidOperationException("Dynamic FixedWindow transition crossed logical counters.");

            IAdmissionRateWaiter? granted = null;
            try
            {
                lock (_gate)
                {
                    ThrowIfDisposedLocked();
                    var now = _timeProvider.GetTimestamp();
                    PublishLocked(source, now, out granted);
                    AdvanceLocked(now);
                    target.FinalizeFixedForCommit(SaturatingAdd(_windowStart, _activeWindowTimestampTicks));
                }
            }
            finally
            {
                AdmissionRateWaitQueue.CompleteGranted(granted);
            }
        }

        internal void Publish(AdmissionRateState policy)
        {
            if (Volatile.Read(ref policy._fixedLifecycleState) == FixedPublished)
                return;

            IAdmissionRateWaiter? granted = null;
            try
            {
                lock (_gate)
                {
                    ThrowIfDisposedLocked();
                    PublishLocked(policy, _timeProvider.GetTimestamp(), out granted);
                }
            }
            finally
            {
                AdmissionRateWaitQueue.CompleteGranted(granted);
            }
        }

        internal RateLimitLease AttemptAcquire(AdmissionRateState policy)
        {
            lock (_gate)
            {
                if (_disposed != 0)
                    return AdmissionRateLeases.Failed;

                var now = _timeProvider.GetTimestamp();
                AdvanceLocked(now);
                if (_waiters.Count != 0 || _consumed >= GetDirectLimitLocked(policy))
                    return AdmissionRateLeases.Failed;

                _consumed++;
                return AdmissionRateLeases.Acquired;
            }
        }

        internal ValueTask<RateLimitLease> AcquireAsync(
            CancellationToken cancellationToken,
            bool forAdmission)
        {
            if (cancellationToken.IsCancellationRequested)
                return ValueTask.FromCanceled<RateLimitLease>(cancellationToken);

            IAdmissionRateWaiter waiter;
            lock (_gate)
            {
                if (_disposed != 0)
                    return ValueTask.FromResult<RateLimitLease>(AdmissionRateLeases.Failed);

                var now = _timeProvider.GetTimestamp();
                AdvanceLocked(now);
                if (_waiters.Count == 0 && _consumed < _activeLimit)
                {
                    _consumed++;
                    return ValueTask.FromResult<RateLimitLease>(AdmissionRateLeases.Acquired);
                }

                waiter = forAdmission
                    ? RentAdmissionWaiterLocked(cancellationToken)
                    : new AdmissionRateWaiter(this, cancellationToken);
                _waiters.Enqueue(waiter);
                try
                {
                    ScheduleTimerLocked(now);
                }
                catch
                {
                    // The caller never received this waiter. Do not let it consume a later grant.
                    _waiters.Remove(waiter);
                    throw;
                }
            }

            if (forAdmission)
                BeforeWaiterRegistrationForTests?.Invoke();
            return waiter.RegisterAndGetReceipt();
        }

        internal void ReleaseView()
        {
            IAdmissionRateWaiter? failed = null;
            ITimer? timer = null;
            lock (_gate)
            {
                if (--_references < 0)
                    throw new InvalidOperationException("Dynamic FixedWindow view reference count underflowed.");
                if (_references != 0 || _disposed != 0)
                    return;

                _disposed = 1;
                _pendingPolicy = null;
                _idleAdmissionWaiters = null;
                _idleAdmissionWaiterCount = 0;
                failed = _waiters.DetachAll();
                timer = _timer;
                _timer = null;
            }
            try
            {
                timer?.Dispose();
            }
            finally
            {
                AdmissionRateWaitQueue.CompleteFailed(failed);
            }
        }

        internal long ToTimestampTicks(long timeSpanTicks)
        {
            var scaled = (decimal)timeSpanTicks * _timeProvider.TimestampFrequency /
                         TimeSpan.TicksPerSecond;
            if (scaled >= long.MaxValue)
                return long.MaxValue;
            return Math.Max(1, (long)Math.Ceiling(scaled));
        }

        internal TimeSpan TimestampDeltaToTimeSpan(long timestampTicks)
        {
            var scaled = (decimal)timestampTicks * TimeSpan.TicksPerSecond /
                         _timeProvider.TimestampFrequency;
            if (scaled >= TimeSpan.MaxValue.Ticks)
                return TimeSpan.MaxValue;
            return TimeSpan.FromTicks(Math.Max(1, (long)Math.Ceiling(scaled)));
        }

        private void PublishLocked(AdmissionRateState policy, long now, out IAdmissionRateWaiter? granted)
        {
            granted = null;
            var lifecycleState = Volatile.Read(ref policy._fixedLifecycleState);
            if (lifecycleState == FixedPublished)
                return;
            if (lifecycleState != FixedCommitted)
                throw new InvalidOperationException("Uncommitted Dynamic FixedWindow policy became visible.");

            AdvanceLocked(now);
            var policyWindow = ToTimestampTicks(policy._definition.PeriodTicks);
            if (policy._fixedActivationMode == SharpLinkFixedWindowUpdateActivation.Immediate)
            {
                if (policyWindow != _activeWindowTimestampTicks || _pendingPolicy is not null)
                {
                    throw new InvalidOperationException(
                        "Committed Immediate FixedWindow target no longer matches the active Window.");
                }
                _activeLimit = policy._definition.Limit;
            }
            else if (now < policy._fixedActivationBoundary)
            {
                _pendingPolicy = policy;
                _pendingBoundary = policy._fixedActivationBoundary;
            }
            else
            {
                ActivateLatePublishedPolicyLocked(policy, policyWindow, now);
            }

            policy.MarkFixedPublishedLocked();
            GrantWaitersLocked(now, out granted);
        }

        private int GetDirectLimitLocked(AdmissionRateState policy)
        {
            if (!ReferenceEquals(policy._fixedCounter, this))
                throw new InvalidOperationException("Dynamic FixedWindow policy belongs to another counter.");
            if (policy._fixedSequence <= _retiredThroughSequence)
                return _activeLimit;
            if (policy._fixedActivationMode == SharpLinkFixedWindowUpdateActivation.Immediate)
                return policy._definition.Limit;
            if (Volatile.Read(ref policy._fixedLifecycleState) < FixedCommitted)
                throw new InvalidOperationException("Uncommitted Dynamic FixedWindow policy became visible.");
            return _activeLimit;
        }

        private void AdvanceLocked(long now)
        {
            if (_pendingPolicy is { } pending && now >= _pendingBoundary)
            {
                _windowStart = _pendingBoundary;
                _consumed = 0;
                _activeLimit = pending._definition.Limit;
                _activeWindowTimestampTicks = ToTimestampTicks(pending._definition.PeriodTicks);
                _retiredThroughSequence = Math.Max(_retiredThroughSequence, pending._fixedSequence);
                ClearPendingLocked();
            }

            var boundary = SaturatingAdd(_windowStart, _activeWindowTimestampTicks);
            if (now < boundary)
                return;

            var elapsed = now - _windowStart;
            var windows = elapsed / _activeWindowTimestampTicks;
            _windowStart = SaturatingAdd(
                _windowStart,
                SaturatingMultiply(windows, _activeWindowTimestampTicks));
            _consumed = 0;
        }

        private void ActivateLatePublishedPolicyLocked(
            AdmissionRateState policy,
            long policyWindow,
            long now)
        {
            var activationBoundary = policy._fixedActivationBoundary;
            _activeLimit = policy._definition.Limit;
            _activeWindowTimestampTicks = policyWindow;
            _retiredThroughSequence = Math.Max(_retiredThroughSequence, policy._fixedSequence);
            ClearPendingLocked();

            if (_windowStart < activationBoundary)
                _windowStart = activationBoundary;
            if (_windowStart > activationBoundary ||
                now >= SaturatingAdd(_windowStart, _activeWindowTimestampTicks))
            {
                _windowStart = now;
            }
        }

        private void GrantWaitersLocked(long now, out IAdmissionRateWaiter? grantedHead)
        {
            grantedHead = null;
            AdvanceLocked(now);
            IAdmissionRateWaiter? grantedTail = null;
            while (!_waiters.IsEmpty && _consumed < _activeLimit)
            {
                var waiter = _waiters.Dequeue();
                _consumed++;
                if (grantedTail is null)
                    grantedHead = waiter;
                else
                    grantedTail.Next = waiter;
                grantedTail = waiter;
            }
            ScheduleTimerLocked(now);
        }

        private void ScheduleTimerLocked(long now)
        {
            if (_disposed != 0 || _waiters.IsEmpty)
            {
                _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                return;
            }

            AdvanceLocked(now);
            if (_consumed < _activeLimit)
                return;

            var next = _pendingPolicy is not null
                ? _pendingBoundary
                : SaturatingAdd(_windowStart, _activeWindowTimestampTicks);
            if (next == long.MaxValue)
                return;
            var due = TimestampDeltaToTimeSpan(Math.Max(1, next - now));
            _timer ??= _timeProvider.CreateTimer(
                static state => ((Counter)state!).OnTimer(),
                this,
                Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan);
            _timer.Change(due, Timeout.InfiniteTimeSpan);
        }

        private void OnTimer()
        {
            IAdmissionRateWaiter? granted = null;
            try
            {
                lock (_gate)
                {
                    if (_disposed != 0)
                        return;
                    GrantWaitersLocked(_timeProvider.GetTimestamp(), out granted);
                }
            }
            finally
            {
                AdmissionRateWaitQueue.CompleteGranted(granted);
            }
        }

        void IAdmissionRateWaiterOwner.CancelRateWaiter(IAdmissionRateWaiter waiter) => CancelWaiter(waiter);

        private void CancelWaiter(IAdmissionRateWaiter waiter)
        {
            var removed = false;
            try
            {
                lock (_gate)
                {
                    removed = _waiters.Remove(waiter);
                    if (removed)
                        ScheduleTimerLocked(_timeProvider.GetTimestamp());
                }
            }
            finally
            {
                if (removed)
                    waiter.CompleteCanceled();
            }
        }

        private void ClearPendingLocked()
        {
            _pendingPolicy = null;
            _pendingBoundary = 0;
        }

        private void ThrowIfDisposedLocked()
        {
            if (_disposed != 0)
                throw new ObjectDisposedException(nameof(AdmissionRateState));
        }

        private static long SaturatingAdd(long left, long right)
        {
            if (right <= 0)
                return left;
            return left > long.MaxValue - right ? long.MaxValue : left + right;
        }

        private static long SaturatingMultiply(long left, long right)
        {
            if (left <= 0 || right <= 0)
                return 0;
            return left > long.MaxValue / right ? long.MaxValue : left * right;
        }
    }
}
