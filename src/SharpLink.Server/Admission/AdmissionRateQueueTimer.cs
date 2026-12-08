using SharpLink.Runtime;

namespace SharpLink.Server;

// Each wait owns a fresh physical timer and parent links. Only an accepted wait
// whose private token was never canceled can return that plain source.
internal sealed class AdmissionRateQueueTimer : IDisposable
{
    private const int Canceling = 1;
    private const int CancelFinished = 2;
    private const int Retired = 4;
    private const int TimeoutReached = 8;
    private static readonly Action<object?> OnParent = static state => ((AdmissionRateQueueTimer)state!).Cancel();
    private static readonly TimerCallback OnTimeout = static state => ((AdmissionRateQueueTimer)state!).Expire();

    private readonly AdmissionStateKernel _kernel;
    private readonly CancellationTokenRegistration _caller;
    private readonly CancellationTokenRegistration _drain;
    private readonly ITimer? _timer;
    private int _state;

    internal AdmissionRateQueueTimer(AdmissionStateKernel kernel, RpcDeadline deadline, CancellationToken caller)
    {
        _kernel = kernel;
        Source = kernel.RentQueueWaitSource();
        try
        {
            // Sample the original frozen deadline after the cache access.
            var due = deadline.GetRemaining(TimeProvider.System);
            if (due <= TimeSpan.Zero)
                Expire();
            else
                _timer = CreateTimer(due);
            _caller = caller.UnsafeRegister(OnParent, this);
            _drain = kernel.DrainingToken.UnsafeRegister(OnParent, this);
        }
        catch
        {
            Retire(accepted: false);
            throw;
        }
    }

    internal CancellationTokenSource Source { get; }

    internal bool TimedOut => (Volatile.Read(ref _state) & TimeoutReached) != 0;

    private ITimer CreateTimer(TimeSpan due)
    {
        if (ExecutionContext.IsFlowSuppressed())
            return TimeProvider.System.CreateTimer(OnTimeout, this, due, Timeout.InfiniteTimeSpan);
        using var suppressed = ExecutionContext.SuppressFlow();
        return TimeProvider.System.CreateTimer(OnTimeout, this, due, Timeout.InfiniteTimeSpan);
    }

    private void Expire()
    {
        Interlocked.Or(ref _state, TimeoutReached);
        Cancel();
    }

    private void Cancel()
    {
        int observed = Volatile.Read(ref _state);
        while ((observed & (Canceling | Retired)) == 0)
        {
            int previous = Interlocked.CompareExchange(ref _state, observed | Canceling, observed);
            if (previous == observed)
            {
                try { Source.Cancel(); }
                finally
                {
                    if ((Interlocked.Or(ref _state, CancelFinished) & Retired) != 0)
                        Source.Dispose();
                }
                return;
            }
            observed = previous;
        }
    }

    internal void Retire(bool accepted)
    {
        _caller.Dispose();
        _drain.Dispose();
        _timer?.Dispose();

        // A callback already queued by the old timer must not get to a source
        // that has been handed off. If the callback won, the last owner disposes
        // it instead of caching it, without waiting for that timer callback here.
        int previous = Interlocked.Or(ref _state, Retired);
        if ((previous & Retired) != 0)
            return;
        if ((previous & Canceling) == 0)
        {
            if (accepted && Source.TryReset())
                _kernel.ReturnQueueWaitSource(Source);
            else
                Source.Dispose();
        }
        else if ((previous & CancelFinished) != 0)
        {
            Source.Dispose();
        }
    }

    void IDisposable.Dispose() => Retire(accepted: false);
}
