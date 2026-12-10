using System.Threading.RateLimiting;
using System.Threading.Tasks.Sources;

namespace SharpLink.Server;

internal interface IAdmissionRateWaiterCacheOwner : IAdmissionRateWaiterOwner
{
    void TryRetain(PooledAdmissionRateWaiter waiter);
}

// One instance per limiter state, under that state's existing gate.
internal struct AdmissionRateWaiterCache
{
    private const int RetainedLimit = 16;
    private PooledAdmissionRateWaiter? _head;
    private int _count;

    internal readonly int Count => _count;

    internal PooledAdmissionRateWaiter Rent(IAdmissionRateWaiterCacheOwner owner, CancellationToken token)
    {
        var waiter = _head;
        if (waiter is not null)
        {
            _head = (PooledAdmissionRateWaiter?)waiter.Next;
            waiter.Next = null;
            _count--;
        }
        else
        {
            waiter = new PooledAdmissionRateWaiter(owner);
        }
        waiter.Begin(token);
        return waiter;
    }

    internal void Retain(PooledAdmissionRateWaiter waiter)
    {
        if (_count == RetainedLimit)
            return;
        waiter.ResetForRetention();
        waiter.Next = _head;
        _head = waiter;
        _count++;
    }

    internal void Clear()
    {
        _head = null;
        _count = 0;
    }
}

internal sealed class PooledAdmissionRateWaiter(IAdmissionRateWaiterCacheOwner owner)
    : IAdmissionRateWaiter, IValueTaskSource<RateLimitLease>, IThreadPoolWorkItem
{
    private const int RegistrationPending = 0;
    private const int RegistrationInstalled = 1;
    private const int RegistrationRetired = 2;
    private const int GrantPublished = 1;
    private const int GrantConsumed = 2;
    private const int ContinuationClaimed = 1;
    private const int WorkReady = 2;
    private const int ResultPublished = 4;
    private const int OrdinaryContinuation = 8;

    private CancellationToken _token;
    private CancellationTokenRegistration _registration;
    private ManualResetValueTaskSourceCore<RateLimitLease> _completion = new() { RunContinuationsAsynchronously = true };
    private int _registrationState;
    private int _grantState;
    private int _handoff;
    private Action<object?>? _continuation;
    private object? _continuationState;
    private ExecutionContext? _continuationContext;

    public IAdmissionRateWaiter? Previous { get; set; }
    public IAdmissionRateWaiter? Next { get; set; }
    public bool IsQueued { get; set; }

    internal void Begin(CancellationToken token)
    {
        _token = token;
        _registrationState = token.CanBeCanceled ? RegistrationPending : RegistrationInstalled;
    }

    public ValueTask<RateLimitLease> RegisterAndGetReceipt()
    {
        var receipt = new ValueTask<RateLimitLease>(this, _completion.Version);
        var token = _token;
        if (token.CanBeCanceled)
        {
            var registration = token.UnsafeRegister(
                static state =>
                {
                    var waiter = (PooledAdmissionRateWaiter)state!;
                    waiter.Cancel();
                },
                this);
            _registration = registration;
            if (Interlocked.CompareExchange(ref _registrationState, RegistrationInstalled, RegistrationPending)
                != RegistrationPending)
            {
                // The detached producer cannot cache this node. Only this late installer owns
                // the registration if the grant won before installation.
                _registration = default;
                registration.Dispose();
            }
        }
        return receipt;
    }

    private void Cancel() => owner.CancelRateWaiter(this);

    public void CompleteGranted()
    {
        if (!TryRetireRegistration(out var ready))
            return;
        _completion.SetResult(AdmissionRateLeases.Acquired);
        PublishContinuation();
        if (ready)
            Acknowledge(GrantPublished, GrantConsumed);
    }

    public void CompleteCanceled()
    {
        if (!TryRetireRegistration(out _))
            return;
        _completion.SetException(new TaskCanceledException(null, null, _token));
        PublishContinuation();
    }

    public void CompleteFailed()
    {
        if (!TryRetireRegistration(out _))
            return;
        _completion.SetResult(AdmissionRateLeases.Failed);
        PublishContinuation();
    }

    private bool TryRetireRegistration(out bool ready)
    {
        var previous = Interlocked.Exchange(ref _registrationState, RegistrationRetired);
        ready = previous == RegistrationInstalled;
        if (ready)
        {
            var registration = _registration;
            _registration = default;
            registration.Dispose();
        }
        return previous != RegistrationRetired;
    }

    RateLimitLease IValueTaskSource<RateLimitLease>.GetResult(short token)
    {
        var result = _completion.GetResult(token);
        if (result.IsAcquired)
            Acknowledge(GrantConsumed, GrantPublished);
        return result;
    }

    ValueTaskSourceStatus IValueTaskSource<RateLimitLease>.GetStatus(short token) => _completion.GetStatus(token);

    void IValueTaskSource<RateLimitLease>.OnCompleted(
        Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
    {
        ArgumentNullException.ThrowIfNull(continuation);
        // A configured explicit callback needs a wrapper on the core. Leave
        // compiler-generated awaits and scheduler-aware consumers on it.
        bool retainedWork = flags == ValueTaskSourceOnCompletedFlags.FlowExecutionContext;
        int claimed = ContinuationClaimed | (retainedWork ? 0 : OrdinaryContinuation);
        int observed;
        do
        {
            observed = Volatile.Read(ref _handoff);
            if (token != _completion.Version || (observed & ContinuationClaimed) != 0)
                throw new InvalidOperationException("The rate waiter cannot register another continuation.");
        }
        while (Interlocked.CompareExchange(ref _handoff, observed | claimed, observed) != observed);

        if (!retainedWork)
        {
            _completion.OnCompleted(continuation, state, token, flags);
            return;
        }

        _continuation = continuation;
        _continuationState = state;
        _continuationContext = ExecutionContext.Capture();

        // One side queues the work item. Use only the returned bits here:
        // publishing WorkReady can let the other side run and recycle this node.
        if ((Interlocked.Or(ref _handoff, WorkReady) & ResultPublished) != 0)
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: true);
    }

    private void PublishContinuation()
    {
        if ((Volatile.Read(ref _handoff) & OrdinaryContinuation) == 0 &&
            (Interlocked.Or(ref _handoff, ResultPublished) & WorkReady) != 0)
        {
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: true);
        }
    }

    void IThreadPoolWorkItem.Execute()
    {
        var context = _continuationContext;
        _continuationContext = null;
        if (context is null)
            InvokeContinuation();
        else
            ExecutionContext.Run(context, static state => ((PooledAdmissionRateWaiter)state!).InvokeContinuation(), this);
    }

    private void InvokeContinuation()
    {
        // The continuation can consume the result and let another wait rent
        // this node before it returns. Clear its fields first.
        var continuation = _continuation!;
        var state = _continuationState;
        _continuation = null;
        _continuationState = null;
        continuation(state);
    }

    private void Acknowledge(int role, int other)
    {
        if (Interlocked.Or(ref _grantState, role) == other)
            owner.TryRetain(this);
    }

    internal void ResetForRetention()
    {
        _token = default;
        _completion.Reset();
        _grantState = 0;
        _handoff = 0;
    }
}
