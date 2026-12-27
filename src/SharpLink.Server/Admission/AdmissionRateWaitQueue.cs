using System.Threading.RateLimiting;

namespace SharpLink.Server;

internal interface IAdmissionRateWaiterOwner
{
    void CancelRateWaiter(IAdmissionRateWaiter waiter);
}

internal interface IAdmissionRateWaiter
{
    IAdmissionRateWaiter? Previous { get; set; }
    IAdmissionRateWaiter? Next { get; set; }
    bool IsQueued { get; set; }
    ValueTask<RateLimitLease> RegisterAndGetReceipt();
    void CompleteGranted();
    void CompleteCanceled();
    void CompleteFailed();
}

/// <summary>
/// Intrusive rate-waiter queue. The owning limiter provides synchronization; this value type adds
/// no allocation or virtual dispatch to the synchronous permit/reject path.
/// </summary>
internal struct AdmissionRateWaitQueue
{
    private IAdmissionRateWaiter? _head;
    private IAdmissionRateWaiter? _tail;
    private int _count;

    internal readonly int Count => _count;
    internal readonly bool IsEmpty => _head is null;

    // The timer lives as long as the limiter. The caller's ambient state belongs
    // to its waiting continuation, never to the shared replenishment callback.
    internal static ITimer CreateTimer(TimeProvider clock, TimerCallback callback, object owner)
    {
        if (ExecutionContext.IsFlowSuppressed())
            return clock.CreateTimer(callback, owner, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        using var flow = ExecutionContext.SuppressFlow();
        return clock.CreateTimer(callback, owner, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    internal void Enqueue(IAdmissionRateWaiter waiter)
    {
        waiter.IsQueued = true;
        waiter.Previous = _tail;
        if (_tail is null)
            _head = waiter;
        else
            _tail.Next = waiter;
        _tail = waiter;
        _count++;
    }

    internal IAdmissionRateWaiter Dequeue()
    {
        var waiter = _head ??
            throw new InvalidOperationException("Admission rate waiter queue was unexpectedly empty.");
        var next = waiter.Next;
        _head = next;
        if (next is null)
            _tail = null;
        else
            next.Previous = null;
        waiter.Previous = null;
        waiter.Next = null;
        waiter.IsQueued = false;
        _count--;
        return waiter;
    }

    internal bool Remove(IAdmissionRateWaiter waiter)
    {
        if (!waiter.IsQueued)
            return false;
        var previous = waiter.Previous;
        var next = waiter.Next;
        if (previous is null)
            _head = next;
        else
            previous.Next = next;
        if (next is null)
            _tail = previous;
        else
            next.Previous = previous;
        waiter.Previous = null;
        waiter.Next = null;
        waiter.IsQueued = false;
        _count--;
        return true;
    }

    internal IAdmissionRateWaiter? DetachAll()
    {
        var head = _head;
        _head = null;
        _tail = null;
        _count = 0;
        for (var waiter = head; waiter is not null; waiter = waiter.Next)
        {
            waiter.Previous = null;
            waiter.IsQueued = false;
        }
        return head;
    }

    internal static void CompleteGranted(IAdmissionRateWaiter? waiter)
    {
        while (waiter is not null)
        {
            var next = waiter.Next;
            waiter.Next = null;
            waiter.CompleteGranted();
            waiter = next;
        }
    }

    internal static void CompleteFailed(IAdmissionRateWaiter? waiter)
    {
        while (waiter is not null)
        {
            var next = waiter.Next;
            waiter.Next = null;
            waiter.CompleteFailed();
            waiter = next;
        }
    }
}

internal sealed class AdmissionRateWaiter(
    IAdmissionRateWaiterOwner owner,
    CancellationToken cancellationToken)
    : TaskCompletionSource<RateLimitLease>(TaskCreationOptions.RunContinuationsAsynchronously), IAdmissionRateWaiter
{
    private CancellationTokenRegistration _registration;
    private int _completed;

    private IAdmissionRateWaiterOwner Owner { get; } = owner;
    private CancellationToken CancellationToken { get; } = cancellationToken;
    public IAdmissionRateWaiter? Previous { get; set; }
    public IAdmissionRateWaiter? Next { get; set; }
    public bool IsQueued { get; set; }

    public ValueTask<RateLimitLease> RegisterAndGetReceipt()
    {
        if (CancellationToken.CanBeCanceled)
        {
            var registration = CancellationToken.UnsafeRegister(
                static state =>
                {
                    var waiter = (AdmissionRateWaiter)state!;
                    waiter.Owner.CancelRateWaiter(waiter);
                },
                this);
            _registration = registration;
            if (Volatile.Read(ref _completed) != 0)
                registration.Dispose();
        }
        return new ValueTask<RateLimitLease>(Task);
    }

    public void CompleteGranted()
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0)
            return;
        _registration.Dispose();
        TrySetResult(AdmissionRateLeases.Acquired);
    }

    public void CompleteCanceled()
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0)
            return;
        _registration.Dispose();
        TrySetCanceled(CancellationToken);
    }

    public void CompleteFailed()
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0)
            return;
        _registration.Dispose();
        TrySetResult(AdmissionRateLeases.Failed);
    }
}

internal static class AdmissionRateLeases
{
    internal static RateLimitLease Acquired { get; } = new AcquiredLease();
    internal static RateLimitLease Failed { get; } = new FailedLease();

    private sealed class AcquiredLease : RateLimitLease
    {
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
        public override bool IsAcquired => false;
        public override IEnumerable<string> MetadataNames => [];

        public override bool TryGetMetadata(string metadataName, out object? metadata)
        {
            metadata = null;
            return false;
        }
    }
}
