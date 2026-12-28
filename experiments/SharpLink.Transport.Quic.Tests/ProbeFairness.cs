using System.Diagnostics;

namespace SharpLink.Transport.Quic.Tests;

// Limit how far new admissions may run ahead of the oldest unverified reply.
// Proxy selection still happens in the ordinary single client's prepared pool.
internal sealed class ProbeFairness
{
    private sealed record Waiter(int Id, CancellationToken Token)
    {
        internal readonly TaskCompletionSource<int> Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Sequence = -1;
    }

    internal readonly record struct Entry(int Id, string Action, long At, int Sequence, int Oldest);

    private readonly Lock _gate = new();
    private readonly LinkedList<Waiter> _queue = new();
    private readonly Entry[] _events;
    private readonly bool[] _verified;
    private readonly string _policy;
    private readonly int _window;
    private int _oldest, _next, _written;
    private bool _closed;

    internal ProbeFairness(string policy, string transport, int sessions, int concurrency, int count, int warmup)
    {
        if ((sessions, concurrency, count, warmup) != (3, 64, 3000, 30))
            throw new ArgumentException("Invalid fairness workload.");
        _window = (transport, policy) switch
        {
            ("quic" or "quic-split", "balanced") => 0,
            ("quic", "window64") => 64,
            ("quic", "window128") => 128,
            _ => throw new ArgumentException("Invalid fairness arm.")
        };
        _policy = policy;
        Invoked = new long[count];
        _events = Controlled ? new Entry[count * 3] : [];
        _verified = Controlled ? new bool[count] : [];
    }

    internal bool Controlled => _window != 0;
    internal long[] Invoked { get; }

    internal object Snapshot(int clientCount, long measuredStarted, long measuredFinished) => new
    {
        policy = _policy, window = _window, clientCount, measuredStarted, measuredFinished,
        invoked = Invoked, events = _events[.._written]
    };

    internal async ValueTask<int> EnterAsync(int id, CancellationToken token)
    {
        var waiter = new Waiter(id, token);
        LinkedListNode<Waiter> node;
        lock (_gate)
        {
            Record(id, "queue", -1);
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
                // A grant that raced the deadline must still be marked failed by the caller.
                if (waiter.Sequence >= 0)
                    return waiter.Sequence;
                if (node.List is not null)
                {
                    _queue.Remove(node);
                    Record(id, "expired", -1);
                    Dispatch();
                }
            }
            throw;
        }
    }

    internal void Complete(int id, int sequence, bool success)
    {
        lock (_gate)
        {
            if (success)
            {
                _verified[sequence] = true;
                while (_oldest < _next && _verified[_oldest])
                    ++_oldest;
            }
            else
            {
                // A failed request has an unknown remote outcome. Never slide past
                // it or let a failed arm spend another deadline on each queued batch.
                _closed = true;
            }
            Record(id, success ? "release" : "fail", sequence);
            Dispatch();
        }
    }

    private void Record(int id, string action, int sequence)
        => _events[_written++] = new(id, action, Stopwatch.GetTimestamp(), sequence, _oldest);

    private void Dispatch()
    {
        while (_queue.First is { Value: var head })
        {
            if (head.Token.IsCancellationRequested)
            {
                _queue.RemoveFirst();
                Record(head.Id, "expired", -1);
                head.Ready.TrySetCanceled(head.Token);
                continue;
            }
            if (!_closed && _next - _oldest >= _window)
                return;

            _queue.RemoveFirst();
            if (!_closed)
                head.Sequence = _next++;
            Record(head.Id, _closed ? "reject" : "admit", head.Sequence);
            head.Ready.SetResult(head.Sequence);
        }
    }
}
