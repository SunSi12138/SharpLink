using System.Diagnostics;

namespace SharpLink.Transport.Quic.Tests;

// Only the mixed-workload probe knows the complete input size before admission.
// A permit owns its lane until the whole response (including duplex EOF) is verified.
internal sealed class ProbeFairness
{
    private const int ByteLimit = 256 * 1024;
    private const int CallLimit = 8;
    private const int LaneCount = 3;

    private sealed class Lane
    {
        internal int Active, Calls, Bytes, Generation;
        internal bool Sealed, Failed;
    }

    private sealed record Waiter(int Id, CancellationToken Token)
    {
        internal readonly TaskCompletionSource<int> Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Assigned = -1;
    }

    internal readonly record struct Entry(int Id, string Action, long At, int Lane, int Generation);

    private readonly Lock _gate = new();
    private readonly Lane[] _lanes = [new(), new(), new()];
    private readonly LinkedList<Waiter> _queue = new();
    private readonly Entry[] _events;
    private readonly string _policy;
    private int _cursor, _written;

    internal ProbeFairness(string policy, string transport, int sessions, int concurrency, int count, int warmup)
    {
        if ((transport, policy) is not (("quic", "balanced" or "rolling" or "drain") or ("quic-split", "balanced")) ||
            (sessions, concurrency, count, warmup) != (LaneCount, 64, 3000, 30))
            throw new ArgumentException("Invalid fairness arm or workload.");
        _policy = policy;
        Invoked = new long[count];
        _events = Controlled ? new Entry[count * 3] : [];
    }

    internal bool Controlled => _policy != "balanced";
    internal long[] Invoked { get; }

    internal object Snapshot(long measuredStarted, long measuredFinished) => new
    {
        policy = _policy, measuredStarted, measuredFinished, invoked = Invoked,
        byteLimit = Controlled ? ByteLimit : 0, callLimit = Controlled ? CallLimit : 0,
        events = _events[.._written]
    };

    internal async ValueTask<int> EnterAsync(int id, CancellationToken token)
    {
        var waiter = new Waiter(id, token);
        LinkedListNode<Waiter> node;
        lock (_gate)
        {
            _events[_written++] = new(id, "queue", Stopwatch.GetTimestamp(), -1, 0);
            node = _queue.AddLast(waiter);
            Dispatch();
        }
        try
        {
            return await waiter.Ready.Task.WaitAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            lock (_gate)
            {
                // If admission won the race, return the lane to the caller so it
                // marks that permit failed before leaving, without invoking RPC.
                if (waiter.Assigned >= 0)
                    return waiter.Assigned;
                if (node.List is not null)
                    _queue.Remove(node);
                Dispatch();
            }
            throw;
        }
    }

    internal void Complete(int id, int lane, bool success)
    {
        lock (_gate)
        {
            var state = _lanes[lane];
            _events[_written++] = new(id, success ? "release" : "fail", Stopwatch.GetTimestamp(), lane, state.Generation);
            if (!success)
            {
                // Never recycle a permit whose remote outcome is unknown.
                state.Failed = true;
            }
            else if (--state.Active == 0)
            {
                state.Calls = state.Bytes = 0;
                state.Sealed = false;
            }
            else if (_policy == "rolling")
            {
                state.Calls--;
                state.Bytes -= InputBytes(id);
            }
            Dispatch();
        }
    }

    private static int InputBytes(int id) => (id % 3) switch { 1 => 64 * 1024, 2 => 32 * 1024, _ => 0 };

    // Run under the event lock. A head that cannot fit closes that drain
    // generation even when another lane can take the head right away.
    private void Dispatch()
    {
        while (_queue.First is { Value: var head })
        {
            if (head.Token.IsCancellationRequested)
            {
                _queue.RemoveFirst();
                head.Ready.TrySetCanceled(head.Token);
                continue;
            }

            var bytes = InputBytes(head.Id);
            var chosen = -1;
            var live = false;
            for (var step = 0; step < LaneCount; ++step)
            {
                var index = (_cursor + step) % LaneCount;
                var candidate = _lanes[index];
                if (candidate.Failed)
                    continue;
                live = true;
                if (candidate.Sealed)
                    continue;
                if (candidate.Calls == CallLimit || candidate.Bytes == ByteLimit || candidate.Bytes + bytes > ByteLimit)
                {
                    candidate.Sealed = _policy == "drain";
                    continue;
                }
                chosen = index;
                break;
            }
            if (chosen < 0)
            {
                if (live)
                    return;
                _queue.RemoveFirst();
                head.Ready.TrySetException(new InvalidOperationException("No confirmed lanes remain."));
                continue;
            }
            var lane = _lanes[chosen];
            if (lane.Active++ == 0)
                lane.Generation++;
            lane.Bytes += bytes;
            lane.Calls++;
            _cursor = (chosen + 1) % LaneCount;
            _events[_written++] = new(head.Id, "admit", Stopwatch.GetTimestamp(), chosen, lane.Generation);
            _queue.RemoveFirst();
            head.Assigned = chosen;
            head.Ready.SetResult(chosen);
        }
    }
}
