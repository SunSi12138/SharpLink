using System.Numerics;

namespace SharpLink.Abstractions;

// Only System-clock timed Unary interception uses this scheduler in production.
// A bounded, lazily initialized timer shard owns its registrations, not the
// invocation's result or lifetime. Bounded donor search precedes the R3 timer fallback.
// Test instances may supply a controlled clock and are disposed after draining.
internal sealed class UnaryInterceptorDeadlineScheduler : IDisposable
{
    internal const int DefaultShardCount = 8;
    internal const int ShardCapacity = 64;

    private readonly TimeProvider _timeProvider;
    private readonly Shard?[] _shards;
    private readonly Lock _initializationGate = new();
    private bool _disposed;

    // Outside the shard gate; used only to force a stale-notification crossing.
    internal Action? BeforeNotifyForTests { get; set; }

    internal UnaryInterceptorDeadlineScheduler(TimeProvider timeProvider, int shardCount = DefaultShardCount)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        if (shardCount <= 0 || !BitOperations.IsPow2(shardCount))
            throw new ArgumentOutOfRangeException(nameof(shardCount));

        _timeProvider = timeProvider;
        _shards = new Shard?[shardCount];
    }

    internal bool TryRegister(UnaryInterceptorDeadlineRace race, RpcDeadline deadline,
        ulong lease, out Registration registration)
    {
        var home = Environment.CurrentManagedThreadId & (_shards.Length - 1);
        var shard = GetOrCreateShard(home);
        if (shard is null)
        {
            registration = default;
            return false;
        }
        if (shard.TryRegister(race, deadline, lease, out registration))
            return true;

        // Home saturation is not global saturation. Try the existing donors
        // first, then lazily initialize any remaining donor. Each shard is
        // visited at most once per pass; never hold two shard gates together.
        for (var offset = 1; offset < _shards.Length; offset++)
        {
            var index = (home + offset) & (_shards.Length - 1);
            shard = Volatile.Read(ref _shards[index]);
            if (shard is not null && shard.TryRegister(race, deadline, lease, out registration))
                return true;
        }

        for (var offset = 1; offset < _shards.Length; offset++)
        {
            var index = (home + offset) & (_shards.Length - 1);
            if (Volatile.Read(ref _shards[index]) is not null)
                continue;
            shard = GetOrCreateShard(index);
            if (shard is not null && shard.TryRegister(race, deadline, lease, out registration))
                return true;
        }

        registration = default;
        return false;
    }

    private Shard? GetOrCreateShard(int index)
    {
        var shard = Volatile.Read(ref _shards[index]);
        if (shard is not null)
            return shard;

        lock (_initializationGate)
        {
            if (_disposed)
                return null;

            shard = _shards[index];
            if (shard is null)
            {
                shard = new Shard(this);
                Volatile.Write(ref _shards[index], shard);
            }

            return shard;
        }
    }

    public void Dispose()
    {
        lock (_initializationGate)
        {
            if (_disposed)
                return;
            _disposed = true;
            foreach (var shard in _shards)
                shard?.Dispose();
        }
    }

    internal readonly struct Registration(Shard shard, int index, ulong lease)
    {
        private readonly Shard? _shard = shard;

        internal void Unregister(UnaryInterceptorDeadlineRace race)
            => _shard?.Unregister(index, race, lease);
    }

    internal sealed class Shard : IDisposable
    {
        private readonly UnaryInterceptorDeadlineScheduler _scheduler;
        private readonly Lock _gate = new();
        private readonly Entry[] _entries = new Entry[ShardCapacity];
        private readonly ITimer _timer;
        private ulong _occupied;
        private RpcDeadline _approximateEarliest;
        private int _nextScanIndex;
        private bool _disposed;

        internal Shard(UnaryInterceptorDeadlineScheduler scheduler)
        {
            _scheduler = scheduler;
            // A process-lifetime timer must not capture the first RPC's
            // ExecutionContext, Activity, AsyncLocal or collectible objects.
            if (ExecutionContext.IsFlowSuppressed())
                _timer = CreateTimer();
            else
            {
                using var flow = ExecutionContext.SuppressFlow();
                _timer = CreateTimer();
            }
        }

        private ITimer CreateTimer()
            => _scheduler._timeProvider.CreateTimer(
                static state => ((Shard)state!).Scan(), this,
                Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        internal bool TryRegister(UnaryInterceptorDeadlineRace race, RpcDeadline deadline,
            ulong lease, out Registration registration)
        {
            lock (_gate)
            {
                if (_disposed || _occupied == ulong.MaxValue)
                {
                    registration = default;
                    return false;
                }

                var index = BitOperations.TrailingZeroCount(~_occupied);
                _entries[index] = new Entry(race, deadline, lease);
                _occupied |= 1UL << index;
                var previous = _approximateEarliest;
                try
                {
                    var now = _scheduler._timeProvider.GetTimestamp();
                    if (!_approximateEarliest.HasValue ||
                        !_approximateEarliest.IsEarlierOrEqual(deadline, now))
                    {
                        _approximateEarliest = deadline;
                        ArmUnderGate(deadline);
                    }
                }
                catch
                {
                    RemoveUnderGate(index);
                    _approximateEarliest = previous;
                    throw;
                }

                registration = new Registration(this, index, lease);
                return true;
            }
        }

        internal void Unregister(int index, UnaryInterceptorDeadlineRace race, ulong lease)
        {
            lock (_gate)
            {
                ref var entry = ref _entries[index];
                if (ReferenceEquals(entry.Race, race) && entry.Lease == lease)
                    RemoveUnderGate(index);

                // Like the existing pending-call scheduler, leave the earlier
                // wake as a harmless approximation. Successful completion
                // need not scan or Change the timer. Empty slots retain nothing.
            }
        }

        private void RemoveUnderGate(int index)
        {
            _entries[index] = default;
            _occupied &= ~(1UL << index);
        }

        private void Scan()
        {
            // Do not invoke an owner while holding the shard gate: registration
            // takes owner -> shard, and source completion may dispose concurrently.
            // Pop one expired receipt, release the gate, then validate its lease.
            // Bound work per callback even under continuously arriving calls.
            for (var processed = 0; processed < ShardCapacity; processed++)
            {
                UnaryInterceptorDeadlineRace? expired = null;
                ulong lease = 0;
                lock (_gate)
                {
                    if (_disposed)
                        return;

                    var now = _scheduler._timeProvider.GetTimestamp();
                    // Resume after the last pop, even across callbacks. A new
                    // deadline in that slot can expire during notification and
                    // must not repeatedly jump ahead of an already expired peer.
                    var start = _nextScanIndex;
                    var pending = BitOperations.RotateRight(_occupied, start);
                    RpcDeadline earliest = default;
                    while (pending != 0)
                    {
                        var index = (start + BitOperations.TrailingZeroCount(pending)) & (ShardCapacity - 1);
                        pending &= pending - 1;
                        ref var entry = ref _entries[index];
                        if (entry.Deadline.IsExpired(now))
                        {
                            expired = entry.Race!;
                            lease = entry.Lease;
                            RemoveUnderGate(index);
                            _nextScanIndex = (index + 1) & (ShardCapacity - 1);
                            break;
                        }

                        if (!earliest.HasValue || entry.Deadline.IsEarlierOrEqual(earliest, now))
                            earliest = entry.Deadline;
                    }

                    if (expired is null)
                    {
                        _approximateEarliest = earliest;
                        if (!ArmUnderGate(earliest))
                            return;
                        // The clock crossed during Change. Rescan now rather
                        // than requiring another clock advance/callback.
                        continue;
                    }
                }

                _scheduler.BeforeNotifyForTests?.Invoke();
                expired.NotifySharedDeadline(lease);
            }

            // The next callback recomputes the earliest deadline from the
            // remaining current entries. Registration and rearming serialize.
            lock (_gate)
            {
                if (_disposed)
                    return;
                // Keep the lower bound until the rescan. Clearing it for a live
                // shard lets a later registration replace the immediate wake.
                if (_occupied == 0)
                    _approximateEarliest = default;
                _timer.Change(_occupied == 0 ? Timeout.InfiniteTimeSpan : TimeSpan.Zero,
                    Timeout.InfiniteTimeSpan);
            }
        }

        private bool ArmUnderGate(RpcDeadline deadline)
        {
            if (!deadline.HasValue)
            {
                _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                return false;
            }

            var remaining = deadline.GetRemaining(_scheduler._timeProvider);
            var dueTime = remaining > SharpLinkTimer.MaximumDelay ? SharpLinkTimer.MaximumDelay : remaining;
            _timer.Change(dueTime, Timeout.InfiniteTimeSpan);
            // Recheck the original absolute clock after programming a relative
            // delay, including a deadline crossed during the arm itself.
            if (!deadline.IsExpired(_scheduler._timeProvider))
                return false;

            _timer.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan);
            return true;
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed)
                    return;
                _disposed = true;
                Array.Clear(_entries);
                _occupied = 0;
                _approximateEarliest = default;
            }
            _timer.Dispose();
        }

        private readonly record struct Entry(UnaryInterceptorDeadlineRace? Race, RpcDeadline Deadline, ulong Lease);
    }
}
