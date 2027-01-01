namespace SharpLink;

/// <summary>
/// Counts for one target registration across all revisions. Selections count submitted attempts.
/// Dial and drain gauges include candidates and retiring sessions. Ready waits include unsuccessful
/// WaitForReadyAsync calls, with their cumulative elapsed time on the node clock.
/// </summary>
public readonly record struct NodeTargetStatistics(long Selections, int ActiveDials, int PeakConcurrentDials,
    int DrainingSessions, long DrainedSessions, long ReadyWaits, TimeSpan ReadyWaitDuration);

// The registration owns this ledger, including all pending replacements and physical
// tails. Never call the node or application code while holding the ledger lock.
internal sealed class TargetPool(NodeLimits limits)
{
    private readonly Lock _gate = new();
    private TaskCompletionSource? _changed;
    // Reserved = published demand + warm-up allocations + retired physical tails.
    // Occupied = workers holding a slot, from dial admission to peer cleanup.
    // A publication can increase demand before the old transports detach.
    private int _occupied;
    private long _reserved;
    private Capacity? _current;
    private int _dialing, _peak, _draining;
    private long _selections, _drained, _waits, _ticks;

    internal NodeTargetStatistics Statistics
    {
        get
        {
            lock (_gate) return new(Volatile.Read(ref _selections), _dialing, _peak, _draining, _drained,
                _waits, TimeSpan.FromTicks(_ticks));
        }
    }

    internal void Selected() => Interlocked.Increment(ref _selections);

    internal void Waited(TimeSpan duration)
    {
        lock (_gate)
        {
            ++_waits;
            _ticks += Math.Min(long.MaxValue - _ticks, duration.Ticks);
        }
    }

    internal void StartDial()
    {
        lock (_gate) _peak = Math.Max(_peak, ++_dialing);
    }

    internal void EndDial() { lock (_gate) --_dialing; }
    internal void StartDrain() { lock (_gate) ++_draining; }
    internal void EndDrain() { lock (_gate) { --_draining; ++_drained; } }

    private void Wake()
    {
        _changed?.TrySetResult();
        _changed = null;
    }

    // Reservation is atomic. Two competing candidates must not each take a
    // fraction of the slots they both need to publish and then deadlock.
    internal sealed class Capacity(TargetPool pool, NodeTargetOptions options)
    {
        private readonly int _size = options.Endpoints.Count * options.SessionsPerEndpoint;
        private readonly Dictionary<string, int> _byEndpoint = new(StringComparer.Ordinal);
        private int _slots, _held;
        private bool _retired;

        private long Ceiling => Math.Min(pool.Maximum,
            (long)(pool._current is { _size: > 0 } current ? current._size : _size) + pool.Surge);

        internal void ReserveCandidate()
        {
            if (_size == 0) return;
            lock (pool._gate)
            {
                // An empty registration can grow without any surge allowance.
                var available = pool.Surge == 0 && pool._reserved != 0 ? 0 : Ceiling - pool._reserved;
                if (available < Math.Max(options.MinimumReadySessions, options.MinimumReadyEndpoints))
                    throw new SharpLinkException(SharpLinkErrorCode.Unavailable, "Insufficient session capacity to warm this target.");
                _slots = (int)Math.Min(available, _size);
                pool._reserved += _slots;
            }
        }

        internal void Publish()
        {
            lock (pool._gate)
            {
                if (_retired) throw new RpcChangeException(RpcChangeCode.Conflict, "Target snapshot expired.");
                pool._current = this;
                pool._reserved += _size - _slots;
                _slots = _size;
                pool.Wake();
            }
        }

        internal void Retire()
        {
            lock (pool._gate)
            {
                if (_retired) return;
                _retired = true;
                if (pool._current == this) pool._current = null;
                pool._reserved -= _slots - _held;
                pool.Wake();
            }
        }

        internal async ValueTask<bool> AcquireAsync(string name, CancellationToken token)
        {
            while (true)
            {
                Task wait;
                lock (pool._gate)
                {
                    if (_retired) return false;
                    // A partial warm-up must leave room for distinct endpoints.
                    var existing = _byEndpoint.GetValueOrDefault(name);
                    var missing = Math.Max(0, options.MinimumReadyEndpoints - _byEndpoint.Count);
                    if (_held < _slots && (existing == 0 || _slots - _held > missing) && pool._occupied < Ceiling)
                    {
                        ++_held;
                        ++pool._occupied;
                        _byEndpoint[name] = existing + 1;
                        return true;
                    }
                    wait = (pool._changed ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                }
                await wait.WaitAsync(token).ConfigureAwait(false);
            }
        }

        internal void Release(string name)
        {
            lock (pool._gate)
            {
                if (--_byEndpoint[name] == 0) _byEndpoint.Remove(name);
                --_held;
                --pool._occupied;
                if (_retired) --pool._reserved;
                pool.Wake();
            }
        }
    }

    private int Maximum => limits.MaxSessions;
    private int Surge => limits.MaxTargetSurgeSessions;
}
