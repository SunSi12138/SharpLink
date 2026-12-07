using System.Threading.Tasks.Sources;

namespace SharpLink.Abstractions;

// Only a positive, single-slice System Retry delay uses this receipt. It publishes
// readiness, never consumes or cancels the physical delay, and never returns a
// failed or abandoned wait to the pool.
internal sealed class RetryDelayReadiness : IValueTaskSource, IDisposable
{
    private const int Capacity = 64;
    private static readonly RetryDelayReadiness?[] Retained = new RetryDelayReadiness?[Capacity];

    private readonly Lock _gate = new();
    private ManualResetValueTaskSourceCore<bool> _readiness = new() { RunContinuationsAsynchronously = true };
    private Action? _sourceReady;
    private Task? _source;
    private RpcDeadline _deadline;
    private CancellationToken _waitToken;
    private CancellationTokenRegistration _registration;
    private ITimer? _timer;
    private bool _closed = true;
    private bool _ready;
    private bool _startupDeadlineWon;
    private bool _sourceAcknowledged;
    private bool _retain;

    private RetryDelayReadiness() { }

    internal static RetryDelayReadiness Rent(Task source, RpcDeadline deadline, CancellationToken waitToken)
    {
        var owner = TakeRetained() ?? new RetryDelayReadiness();
        try
        {
            owner.Start(source, deadline, waitToken);
            return owner;
        }
        catch
        {
            owner.Dispose();
            throw;
        }
    }

    internal ValueTask Ready => new(this, _readiness.Version);

    private void Start(Task source, RpcDeadline deadline, CancellationToken waitToken)
    {
        lock (_gate)
        {
            _closed = false;
            _ready = _startupDeadlineWon = _sourceAcknowledged = _retain = false;
            _source = source;
            _deadline = deadline;
            _waitToken = waitToken;

            if (deadline.IsExpired(TimeProvider.System))
            {
                _startupDeadlineWon = true;
                PublishUnderGate();
                return;
            }

            if (source.IsCompleted)
            {
                // No source callback has been installed in this lease.
                _sourceAcknowledged = true;
                PublishUnderGate();
                return;
            }

            waitToken.ThrowIfCancellationRequested();
            _timer = TimeProvider.System.CreateTimer(
                static state => ((RetryDelayReadiness)state!).OnTimer(), this,
                Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            ArmUnderGate();
            if (_ready)
            {
                _startupDeadlineWon = true;
                return;
            }

            _registration = waitToken.UnsafeRegister(
                static state => ((RetryDelayReadiness)state!).OnWaitCanceled(), this);
        }

        // The consumer cannot resume before Start returns the complete lease.
        var awaiter = source.ConfigureAwait(false).GetAwaiter();
        if (awaiter.IsCompleted)
            OnSourceReady();
        else
            awaiter.UnsafeOnCompleted(_sourceReady ??= OnSourceReady);
    }

    private void OnSourceReady()
    {
        lock (_gate)
        {
            if (_closed)
                return;
            _sourceAcknowledged = true;
            PublishUnderGate();
        }
        // Reacquiring this gate after the acknowledgement proves the callback
        // made its last owner access, not merely that the Task became terminal.
    }

    private void OnWaitCanceled()
    {
        lock (_gate)
        {
            if (!_closed)
                PublishUnderGate();
        }
    }

    private void OnTimer()
    {
        lock (_gate)
        {
            if (_closed || _ready)
                return;

            if (_deadline.IsExpired(TimeProvider.System))
                PublishUnderGate();
            else
                ArmUnderGate();
        }
    }

    private void ArmUnderGate()
    {
        var remaining = _deadline.GetRemaining(TimeProvider.System);
        if (remaining == TimeSpan.Zero)
        {
            PublishUnderGate();
            return;
        }

        var due = remaining > SharpLinkTimer.MaximumDelay ? SharpLinkTimer.MaximumDelay : remaining;
        _timer!.Change(due, Timeout.InfiniteTimeSpan);
        if (_deadline.IsExpired(TimeProvider.System))
            PublishUnderGate();
    }

    private void PublishUnderGate()
    {
        if (!_ready)
        {
            _ready = true;
            _readiness.SetResult(true);
        }
    }

    internal bool TryClaim()
    {
        lock (_gate)
        {
            if (_startupDeadlineWon)
                return false;

            var source = _source!;
            if (source.IsCompleted)
            {
                if (_deadline.IsExpired(TimeProvider.System))
                    return false;
                source.GetAwaiter().GetResult();
                _retain = _sourceAcknowledged;
                return true;
            }

            if (!_deadline.IsExpired(TimeProvider.System))
                _waitToken.ThrowIfCancellationRequested();
            return false;
        }
    }

    public void Dispose()
    {
        CancellationTokenRegistration registration;
        ITimer? timer;
        bool retain;
        lock (_gate)
        {
            if (_closed)
                return;

            _closed = true;
            retain = _retain;
            registration = _registration;
            timer = _timer;
            _registration = default;
            _timer = null;
            _source = null;
            _deadline = default;
            _waitToken = default;
            _readiness.Reset();
        }

        // Cancellation can be waiting for the owner gate. Detach at arm's length
        // and only publish the owner after both cancellation and timer quiescence.
        registration.Dispose();
        if (!retain)
        {
            timer?.Dispose();
            return;
        }

        if (timer is not null)
        {
            var disposal = timer.DisposeAsync();
            if (!disposal.IsCompletedSuccessfully)
            {
                _ = ObserveDisposalAsync(disposal);
                return;
            }

            disposal.GetAwaiter().GetResult();
        }

        ReturnRetained(this);
    }

    private static async Task ObserveDisposalAsync(ValueTask disposal)
    {
        try { await disposal.ConfigureAwait(false); }
        catch { }  // The permanently discarded owner cannot affect its completed caller.
    }

    private static RetryDelayReadiness? TakeRetained()
    {
        var home = Environment.CurrentManagedThreadId & (Capacity - 1);
        for (var offset = 0; offset < Capacity; offset++)
        {
            ref var item = ref Retained[(home + offset) & (Capacity - 1)];
            if (Volatile.Read(ref item) is not null &&
                Interlocked.Exchange(ref item, null) is { } owner)
                return owner;
        }

        return null;
    }

    private static void ReturnRetained(RetryDelayReadiness owner)
    {
        var home = Environment.CurrentManagedThreadId & (Capacity - 1);
        for (var offset = 0; offset < Capacity; offset++)
        {
            ref var item = ref Retained[(home + offset) & (Capacity - 1)];
            if (Volatile.Read(ref item) is null &&
                Interlocked.CompareExchange(ref item, owner, null) is null)
                return;
        }
    }

    ValueTaskSourceStatus IValueTaskSource.GetStatus(short token)
    {
        lock (_gate)
            return _readiness.GetStatus(token);
    }

    void IValueTaskSource.GetResult(short token)
    {
        lock (_gate)
            _ = _readiness.GetResult(token);
    }

    void IValueTaskSource.OnCompleted(Action<object?> continuation, object? state,
        short token, ValueTaskSourceOnCompletedFlags flags)
    {
        lock (_gate)
            _readiness.OnCompleted(continuation, state, token, flags);
    }
}
