namespace SharpLink;

// A one-time projection cannot track independently advancing clocks.
// Retain the original budget for this call, never the session or its credentials.
internal sealed class ForeignParentDeadline(SharpLinkParentDeadline parent) : IRpcDeadlineSource
{
    private readonly SharpLinkParentDeadline _parent = parent;
    public RpcDeadlineOrigin? Origin { get; } = parent.Deadline.Origin;

    // The writer and retry loop each receive a copy of the local deadline.
    // Publish only earlier limits. A saved interceptor context can concurrently
    // supply this call as an ancestor, but its children have their own slot.
    private sealed class Cutoff(RpcDeadline deadline)
    {
        internal readonly RpcDeadline Deadline = deadline;
        private ITimer? _alarm;

        // An interceptor can still be running after its physical attempt has
        // returned and disposed its timer. Give its logical waiter the same
        // earlier limit. Register disarmed so factory time spends the budget.
        internal void Arm(DeadlineCancellation owner, TimeProvider clock)
        {
            _alarm = clock.CreateTimer(static state => ((DeadlineCancellation)state!).SignalDeadline(), owner,
                Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            var remaining = Deadline.GetRemaining(clock);
            if (remaining > TimeSpan.Zero &&
                !_alarm.Change(remaining, Timeout.InfiniteTimeSpan))
                throw new InvalidOperationException("The projected interceptor deadline could not be armed.");
            if (Deadline.IsExpired(clock)) owner.SignalDeadline();
        }

        internal void Disarm() => DeadlineCancellation.DisposeTimer(Interlocked.Exchange(ref _alarm, null));
    }

    private Cutoff? _cutoff;
    private DeadlineCancellation? _watcher;

    internal RpcDeadline Current(in RpcDeadline original) => Volatile.Read(ref _cutoff)?.Deadline ?? original;
    internal SharpLinkParentDeadline Parent => _parent;
    internal void Observe(DeadlineCancellation owner) => Volatile.Write(ref _watcher, owner);

    internal void StopObserving()
    {
        Interlocked.Exchange(ref _watcher, null);
        Volatile.Read(ref _cutoff)?.Disarm();
    }

    // Both native calls and JSON callbacks can inherit a saved interceptor
    // context. Walk all projections without mutating any ancestor's budget.
    internal static TimeSpan Remaining(in SharpLinkParentDeadline parent)
        => Remaining(parent, null, 0, 0);

    private static TimeSpan Remaining(SharpLinkParentDeadline parent, TimeProvider? clock, long now, long frequency)
    {
        var budget = TimeSpan.MaxValue;
        while (parent.Deadline.HasValue && parent.Clock is { } source)
        {
            var ancestor = parent.Deadline.Source as ForeignParentDeadline;
            // A concurrently published cutoff can be newer than 'now'. Read
            // its own clock after acquiring the snapshot in that case.
            var remaining = ancestor != null ? ancestor.Current(parent.Deadline).GetRemaining(source)
                : ReferenceEquals(source, clock) ? parent.Deadline.GetRemainingAt(now, frequency)
                : parent.Deadline.GetRemaining(source);
            if (remaining < budget) budget = remaining;
            if (ancestor == null || budget <= TimeSpan.Zero) break;
            parent = ancestor._parent;
        }
        return budget;
    }

    internal bool Refresh(ref RpcDeadline local, TimeProvider clock)
    {
        var shortened = Refresh(ref local, clock, out var expired);
        if (expired) throw PeerSession.Deadline();
        return shortened;
    }

    // An interceptor arbitrates expiry against cancellation. Report expiry
    // separately so a provider exception can propagate unchanged.
    internal bool Refresh(ref RpcDeadline local, TimeProvider clock, out bool expired)
    {
        // Read the published snapshot before taking its timestamp. Never
        // compare a newly created projection with a timestamp before its origin.
        var saved = Volatile.Read(ref _cutoff);
        var now = clock.GetTimestamp();
        var frequency = clock.TimestampFrequency;
        var limit = local.GetRemainingAt(now, frequency);
        var projected = saved == null ? limit : TimeSpan.FromTicks(Math.Min(limit.Ticks,
            saved.Deadline.GetRemainingAt(now, frequency).Ticks));
        var budget = Remaining(_parent, clock, now, frequency);
        if (budget < projected)
            Publish(RpcDeadline.Create(budget, now, frequency) with { Source = this }, clock);

        // A disconnected attempt can still be sampling while the next one
        // submits. Return the earlier projection to the late writer too.
        var latest = Volatile.Read(ref _cutoff);
        var end = clock.GetTimestamp();
        var shortened = latest != null &&
            latest.Deadline.GetRemainingAt(end, frequency) < local.GetRemainingAt(end, frequency);
        if (shortened) local = latest!.Deadline;
        expired = local.IsExpired(end);
        return shortened;
    }

    private void Publish(RpcDeadline earlier, TimeProvider clock)
    {
        var next = new Cutoff(earlier);
        var published = false;
        try
        {
            if (Volatile.Read(ref _watcher) is { } watcher) next.Arm(watcher, clock);
            while (true)
            {
                var current = Volatile.Read(ref _cutoff);
                if (current != null && current.Deadline.IsEarlierOrEqual(earlier, clock.GetTimestamp())) return;
                if (Interlocked.CompareExchange(ref _cutoff, next, current) != current) continue;
                published = true;
                current?.Disarm();
                return;
            }
        }
        finally
        {
            // Pair with StopObserving even if an old writer publishes after
            // the logical call has detached its interceptor.
            if (!published || Volatile.Read(ref _watcher) == null) next.Disarm();
        }
    }
}
