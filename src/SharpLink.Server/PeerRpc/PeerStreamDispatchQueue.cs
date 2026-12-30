using System.Diagnostics;

namespace SharpLink.Server;

// A burst of short synchronous outputs on a physical peer can otherwise put a
// different producer on every item boundary. The reader only publishes work.
// A blocked service must never own the only way to start another service.
// The optional test scheduler must enqueue asynchronously, never call Execute
// inline, and publish no callback if it returns false or throws.
internal sealed class PeerStreamDispatchQueue(Func<IThreadPoolWorkItem, bool>? schedule = null) : IThreadPoolWorkItem
{
    internal abstract class WorkItem : IThreadPoolWorkItem
    {
        internal WorkItem? Next;
        public abstract void Execute();
    }

    private const int MaximumBurst = 8;
    private static readonly long ShortTurn = Stopwatch.Frequency * 12 / 1_000_000;
    private static readonly long MaximumCooperation = Stopwatch.Frequency * 48 / 1_000_000;

    private readonly Lock _gate = new();
    private WorkItem? _head;
    private WorkItem? _tail;
    private int _waiting;
    private int _scheduled;
    private long _turnStarted;

    internal void Enqueue(WorkItem work)
    {
        lock (_gate)
        {
            // Each waiting call is covered by its own unclaimed callback. A
            // running worker can take another call, leaving a callback available
            // for a later arrival. Never grow this count beyond the peak backlog.
            if (_waiting == _scheduled)
            {
                // A callback only holds the queue, never a reusable work item.
                // It must acquire this lock before claiming its first call.
                if (!(schedule?.Invoke(this) ?? ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false)))
                    throw new InvalidOperationException("The peer stream worker could not be scheduled.");
                _scheduled++;
            }

            // Failure to schedule leaves the entire previous queue untouched.
            if (_tail is null)
                _head = work;
            else
                _tail.Next = work;
            _tail = work;
            _waiting++;
        }
    }

    void IThreadPoolWorkItem.Execute()
    {
        if (RetireSurplusCallback())
            return;
        long started = 0;
        try
        {
            for (var turn = 0; turn < MaximumBurst; turn++)
            {
                WorkItem work;
                lock (_gate)
                {
                    if (turn == 0)
                        _scheduled--;
                    if (_head is null)
                    {
                        if (started != 0 && _turnStarted == started)
                            Volatile.Write(ref _turnStarted, 0);
                        started = 0;
                        return;
                    }
                    work = _head;
                    _head = work.Next;
                    if (_head is null)
                        _tail = null;
                    work.Next = null;
                    _waiting--;
                    started = Stopwatch.GetTimestamp();
                    Volatile.Write(ref _turnStarted, started);
                }

                work.Execute();
            }
        }
        finally
        {
            // Only the latest dispatch can withdraw the hint. A timestamp
            // collision or stale read changes scheduling hints, never ownership.
            if (started != 0)
                Interlocked.CompareExchange(ref _turnStarted, 0, started);
        }
    }

    // A short output often finishes before a competing producer would start
    // interleaving items. While it is making progress, a surplus callback can
    // leave instead of spinning. Recheck coverage under the enqueue lock.
    private bool RetireSurplusCallback()
    {
        if (Volatile.Read(ref _turnStarted) == 0)
            return false;
        var now = Stopwatch.GetTimestamp();
        var limit = now + MaximumCooperation;
        do
        {
            var started = Volatile.Read(ref _turnStarted);
            if (started == 0 || Volatile.Read(ref _head) is null || now - started >= ShortTurn)
                return false;
            if (Volatile.Read(ref _scheduled) > Volatile.Read(ref _waiting) && _gate.TryEnter())
            {
                try
                {
                    if (_scheduled > _waiting)
                    {
                        _scheduled--;
                        return true;
                    }
                }
                finally { _gate.Exit(); }
            }
            Thread.SpinWait(16);
            now = Stopwatch.GetTimestamp();
        } while (now < limit);
        return false;
    }
}
