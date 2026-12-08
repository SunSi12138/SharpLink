using SharpLink.Runtime;

namespace SharpLink.Server;

internal struct AdmissionQueueCancellation
{
    private IDisposable? _timeout;
    private CancellationTokenSource? _source;

    internal readonly bool IsArmed => _source is not null;

    internal readonly CancellationToken Token => _source!.Token;

    internal readonly bool TimedOut => _timeout is AdmissionRateQueueTimer rate
        ? rate.TimedOut
        : ((CancellationTokenSource)_timeout!).IsCancellationRequested;

    internal void Arm(
        AdmissionStateKernel kernel, TimeProvider timeProvider, RpcDeadline deadline, CancellationToken caller,
        bool singleUnpartitionedRate)
    {
        if (singleUnpartitionedRate && ReferenceEquals(timeProvider, TimeProvider.System))
        {
            var rate = kernel.RentQueueWaitTimer();
            rate.Arm(deadline, caller);
            _timeout = rate;
            _source = rate.Source;
            return;
        }

        var remaining = deadline.GetRemaining(timeProvider);
        var timeout = remaining <= TimeSpan.Zero
            ? new CancellationTokenSource()
            : new CancellationTokenSource(remaining, timeProvider);
        _timeout = timeout;
        if (remaining <= TimeSpan.Zero)
            timeout.Cancel();
        _source = CancellationTokenSource.CreateLinkedTokenSource(caller, kernel.DrainingToken, timeout.Token);
    }

    internal readonly RetirementScope Retirement(bool accepted) => new(_timeout, _source, accepted);

    internal readonly struct RetirementScope(IDisposable? timeout, CancellationTokenSource? source, bool accepted)
        : IDisposable
    {
        public void Dispose()
        {
            if (timeout is AdmissionRateQueueTimer rate)
            {
                rate.Retire(accepted);
                return;
            }

            try { source?.Dispose(); }
            finally { timeout?.Dispose(); }
        }
    }
}
