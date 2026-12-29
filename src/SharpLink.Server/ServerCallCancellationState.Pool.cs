namespace SharpLink.Server;

internal sealed partial class ServerCallCancellationState
{
    private const int MaxRetained = 4096;
    private const int ShardCount = 8;
    private const int ShardMask = ShardCount - 1;
    private const int ShardCapacity = MaxRetained / ShardCount;
    private static readonly RetainedShard[] PoolShards =
        [new(), new(), new(), new(), new(), new(), new(), new()];

    private static ServerCallCancellationState? TakeRetained()
        => TakeRetained(PoolShards, Environment.CurrentManagedThreadId & ShardMask);

    // The explicit shard set lets race tests exercise this same lookup against an
    // isolated pool. The optional test seam is reached only outside shard gates.
    internal static ServerCallCancellationState? TakeRetained(
        RetainedShard[] shards, int home, Action? beforeContendedRetry = null)
    {
        var local = shards[home];
        lock (local.Gate)
        {
            if (local.Count != 0)
                return local.PopUnderGate();
        }

        // Preserve the nonblocking donor fast path. Distinguish a nonempty
        // observation whose lock was busy from a donor observed empty.
        var contended = 0;
        for (var offset = 1; offset < ShardCount; offset++)
        {
            var index = (home + offset) & ShardMask;
            var donor = shards[index];
            if (Volatile.Read(ref donor.Count) == 0)
                continue;
            if (!donor.Gate.TryEnter())
            {
                contended |= 1 << index;
                continue;
            }

            try
            {
                if (donor.Count != 0)
                    return donor.PopUnderGate();
            }
            finally
            {
                donor.Gate.Exit();
            }
        }

        if (contended == 0)
            return null;

        // Only a failed complete scan with observed contention pays this cost.
        // Recheck each previously busy donor at most once under its gate.
        // Never nest gates, retry indefinitely, or wait on an empty observation.
        beforeContendedRetry?.Invoke();
        for (var offset = 1; offset < ShardCount; offset++)
        {
            var index = (home + offset) & ShardMask;
            if ((contended & (1 << index)) == 0)
                continue;
            var donor = shards[index];
            lock (donor.Gate)
            {
                if (donor.Count != 0)
                    return donor.PopUnderGate();
            }
        }

        // The pool may really have become empty while the donor scan raced.
        return null;
    }

    private static void Retain(ServerCallCancellationState state)
    {
        var home = Environment.CurrentManagedThreadId & ShardMask;
        var local = PoolShards[home];
        lock (local.Gate)
        {
            if (local.Count < ShardCapacity)
            {
                local.PushUnderGate(state);
                return;
            }
        }

        // Each stripe caps independently: at most ShardCount*ShardCapacity states
        // are retained even when different threads return concurrently.
        for (var offset = 1; offset < ShardCount; offset++)
        {
            var spare = PoolShards[(home + offset) & ShardMask];
            if (Volatile.Read(ref spare.Count) >= ShardCapacity || !spare.Gate.TryEnter())
                continue;

            try
            {
                if (spare.Count < ShardCapacity)
                {
                    spare.PushUnderGate(state);
                    return;
                }
            }
            finally
            {
                spare.Gate.Exit();
            }
        }
    }

    internal sealed class RetainedShard
    {
        internal readonly Lock Gate = new();
        internal int Count;
        private ServerCallCancellationState?[]? _items;

        internal ServerCallCancellationState PopUnderGate()
        {
            var items = _items!;
            var index = --Count;
            var item = items[index]!;
            items[index] = null;
            return item;
        }

        internal void PushUnderGate(ServerCallCancellationState state)
        {
            // A queued pair can return on many different workers. Grow only the
            // stripes that actually retain a burst, under their existing gate.
            var items = _items ??= new ServerCallCancellationState?[8];
            if (Count == items.Length)
            {
                Array.Resize(ref items, Math.Min(ShardCapacity, items.Length * 8));
                _items = items;
            }
            items[Count++] = state;
        }
    }
}
