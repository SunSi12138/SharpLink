using System.Threading.Tasks.Sources;

namespace SharpLink.Client;

/// <summary>
/// Reuses the one-shot timer after an untimed System backoff completes naturally.
/// A cancelled or failed arm is disposed, never handed to another caller.
/// </summary>
internal sealed class RetryBackoffDelayPool(TimeProvider timeProvider)
{
    private const int MaxRetained = 64;
    internal static readonly RetryBackoffDelayPool System = new(TimeProvider.System);

    private readonly Lock _gate = new();
    private readonly Stack<Delay> _idle = new(MaxRetained);

    internal ValueTask WaitAsync(TimeSpan delay, CancellationToken stopToken)
    {
        if (stopToken.IsCancellationRequested)
            return ValueTask.FromCanceled(stopToken);

        Delay? waiter;
        lock (_gate)
            _idle.TryPop(out waiter);
        return (waiter ?? new Delay(this, timeProvider)).Start(delay, stopToken);
    }

    private void ReturnOrRetire(Delay waiter)
    {
        lock (_gate)
        {
            if (_idle.Count < MaxRetained)
            {
                _idle.Push(waiter);
                return;
            }
        }

        waiter.DisposeTimer();
    }

    private sealed class Delay : IValueTaskSource
    {
        private const int Pending = 0;
        private const int Natural = 1;
        private const int Cancelled = 2;
        private const int StartFailed = 3;

        private readonly RetryBackoffDelayPool _pool;
        private readonly ITimer _timer;
        private ManualResetValueTaskSourceCore<bool> _result;
        private CancellationTokenRegistration _registration;
        private int _registrationReady;
        private int _winner;
        private int _remaining;
        private bool _detached;

        internal Delay(RetryBackoffDelayPool pool, TimeProvider timeProvider)
        {
            _pool = pool;
            // An idle timer must not retain the first caller's ExecutionContext.
            if (ExecutionContext.IsFlowSuppressed())
                _timer = CreateTimer(timeProvider);
            else
            {
                using var flow = ExecutionContext.SuppressFlow();
                _timer = CreateTimer(timeProvider);
            }
        }

        private ITimer CreateTimer(TimeProvider timeProvider) => timeProvider.CreateTimer(
            static state => ((Delay)state!).OnTimer(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        internal ValueTask Start(TimeSpan delay, CancellationToken stopToken)
        {
            _winner = Pending;
            _remaining = 2; // Producer and the single consumer.
            _registrationReady = 0;
            _detached = false;
            try
            {
                // System Change and Task.Delay both truncate relative delays to whole milliseconds.
                if (!_timer.Change(delay, Timeout.InfiniteTimeSpan))
                    throw new InvalidOperationException("Unable to arm the retry backoff timer.");

                _registration = stopToken.UnsafeRegister(static (state, token) => ((Delay)state!).OnCancel(token), this);
                Volatile.Write(ref _registrationReady, 1);
                return new ValueTask(this, _result.Version);
            }
            catch
            {
                // No consumer will touch the result if starting the arm failed.
                Interlocked.CompareExchange(ref _winner, StartFailed, Pending);
                _timer.Dispose();
                throw;
            }
        }

        private void OnTimer()
        {
            if (Interlocked.CompareExchange(ref _winner, Natural, Pending) != Pending)
                return;

            // Detach before an inline consumer can dispose the linked CTS. If an old
            // cancellation callback could still be running, this arm cannot be reused.
            if (Volatile.Read(ref _registrationReady) != 0 && _registration.Unregister())
            {
                _registration = default;
                _detached = true;
            }

            try { _result.SetResult(true); }
            finally { ReleaseNatural(); }
        }

        private void OnCancel(CancellationToken token)
        {
            if (Interlocked.CompareExchange(ref _winner, Cancelled, Pending) != Pending)
                return;

            _timer.Dispose();
            // Match Task.Delay: client work must not run inline inside cancellation.
            _result.RunContinuationsAsynchronously = true;
            _result.SetException(new TaskCanceledException(null, null, token));
        }

        private void ReleaseNatural()
        {
            if (Interlocked.Decrement(ref _remaining) != 0)
                return;

            if (!_detached)
            {
                _registration.Unregister();
                _timer.Dispose();
                return;
            }

            // The one-shot is no longer armed and both parties are finished. Clear the
            // old continuation before the owner becomes visible to another caller.
            _result.Reset();
            _pool.ReturnOrRetire(this);
        }

        public void GetResult(short token)
        {
            _result.GetResult(token);
            ReleaseNatural();
        }

        public ValueTaskSourceStatus GetStatus(short token) => _result.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _result.OnCompleted(continuation, state, token, flags);

        internal void DisposeTimer() => _timer.Dispose();
    }
}
