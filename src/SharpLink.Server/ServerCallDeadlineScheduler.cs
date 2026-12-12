using System.Buffers;
using System.Runtime.ExceptionServices;
namespace SharpLink.Server;

/// <summary>
/// Uses one timer per physical connection and scans the already bounded call table only when a
/// deadline expires. Normal response completion does not remove timer nodes or take a scheduler lock.
/// </summary>
internal sealed class ServerCallDeadlineScheduler : IDisposable
{
    private const int MinimumSnapshotCapacity = 16;
    private const int SnapshotHeadroom = 8;
    private const int MaximumSnapshotAttempts = 5;

    private readonly StripedLongMap<ServerCallCancellationState> _calls;
    private int _maxCalls;
    private readonly TimeProvider _timeProvider;
    private readonly ArrayPool<ServerCallCancellationLease> _snapshotPool;
    private readonly ITimer _timer;
    private readonly Lock _deadlineGate = new();
    private RpcDeadline _approximateEarliestDeadline;
    private long _deadlineRevision;
    private bool _hasApproximateEarliestDeadline;
    private bool _mustRetryDeadlineArm;
    private int _scanRunning;
    private int _disposed;

    internal ServerCallDeadlineScheduler(
        StripedLongMap<ServerCallCancellationState> calls,
        int maxCalls,
        TimeProvider timeProvider)
        : this(
            calls,
            maxCalls,
            timeProvider,
            ArrayPool<ServerCallCancellationLease>.Shared)
    {
    }

    internal ServerCallDeadlineScheduler(
        StripedLongMap<ServerCallCancellationState> calls,
        int maxCalls,
        TimeProvider timeProvider,
        ArrayPool<ServerCallCancellationLease> snapshotPool)
    {
        _calls = calls ?? throw new ArgumentNullException(nameof(calls));
        if (maxCalls is < 1 or > SharpLinkFlowControlOptions.MaximumConcurrentCallsPerConnection)
            throw new ArgumentOutOfRangeException(nameof(maxCalls));
        _maxCalls = maxCalls;
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _snapshotPool = snapshotPool ?? throw new ArgumentNullException(nameof(snapshotPool));
        _calls.EnableCountTracking();
        _timer = _timeProvider.CreateTimer(
            static state => ((ServerCallDeadlineScheduler)state!).ScanExpiredDeadlines(),
            this,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// Monotonically raises the scheduler snapshot ceiling before admission can expose a higher
    /// per-connection target. Shrink intentionally leaves the ceiling unchanged because calls
    /// admitted under an older, higher target remain active until natural completion.
    /// </summary>
    internal void EnsureMaxCalls(int maxCalls)
    {
        if (maxCalls is < 1 or > SharpLinkFlowControlOptions.MaximumConcurrentCallsPerConnection)
            throw new ArgumentOutOfRangeException(nameof(maxCalls));

        var current = Volatile.Read(ref _maxCalls);
        while (current < maxCalls)
        {
            var observed = Interlocked.CompareExchange(ref _maxCalls, maxCalls, current);
            if (observed == current)
                return;
            current = observed;
        }
    }

    internal void Register(ServerCallCancellationState call)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (call.Deadline.HasValue)
            UpdateEarliestDeadline(call.Deadline);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _timer.Dispose();
    }

    private void UpdateEarliestDeadline(RpcDeadline deadline)
    {
        lock (_deadlineGate)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            if (_hasApproximateEarliestDeadline &&
                _approximateEarliestDeadline.IsEarlierOrEqual(
                    deadline,
                    _timeProvider.GetTimestamp()))
            {
                // An earlier bound covers this call only if its timer didn't fail twice.
                if (!_mustRetryDeadlineArm)
                    return;
            }
            else
            {
                _approximateEarliestDeadline = deadline;
                _hasApproximateEarliestDeadline = true;
            }

            // Claim this attempt before Change can reenter with another later deadline.
            _mustRetryDeadlineArm = false;
            _deadlineRevision++;
        }

        ReconcileDeadlineTimer();
    }

    private void ScanExpiredDeadlines()
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            Interlocked.CompareExchange(ref _scanRunning, 1, 0) != 0)
        {
            return;
        }

        try
        {
            lock (_deadlineGate)
            {
                _approximateEarliestDeadline = default;
                _hasApproximateEarliestDeadline = false;
                _mustRetryDeadlineArm = false;
                _deadlineRevision++;
            }

            var maxCalls = Volatile.Read(ref _maxCalls);
            var activeHint = Math.Min(maxCalls, _calls.Count);
            if (activeHint == 0)
                return;

            var requestedCapacity = GetInitialSnapshotCapacity(activeHint, maxCalls);
            for (var attempt = 0; attempt < MaximumSnapshotAttempts; attempt++)
            {
                maxCalls = Volatile.Read(ref _maxCalls);
                var snapshot = _snapshotPool.Rent(requestedCapacity);
                var capturedCount = 0;
                try
                {
                    var usableCapacity = Math.Min(snapshot.Length, maxCalls);
                    if (_calls.TryCopyEntries(
                            snapshot.AsSpan(0, usableCapacity),
                            static (requestId, state) => state.CaptureLease(requestId),
                            out capturedCount))
                    {
                        ScanSnapshot(snapshot, capturedCount);
                        return;
                    }
                }
                finally
                {
                    if (capturedCount != 0)
                        Array.Clear(snapshot, 0, capturedCount);
                    _snapshotPool.Return(snapshot, clearArray: false);
                }

                var latestMaxCalls = Volatile.Read(ref _maxCalls);
                if (latestMaxCalls > maxCalls)
                {
                    maxCalls = latestMaxCalls;
                    requestedCapacity = GetNextSnapshotCapacity(
                        requestedCapacity,
                        attempt,
                        Math.Min(maxCalls, _calls.Count),
                        maxCalls);
                    continue;
                }

                if (requestedCapacity >= maxCalls)
                    break;

                requestedCapacity = GetNextSnapshotCapacity(
                    requestedCapacity,
                    attempt,
                    Math.Min(maxCalls, _calls.Count),
                    maxCalls);
            }

            // Reaching the configured upper bound without fitting means admission/map invariants
            // were violated. Keep the timer callback bounded and retry later rather than dropping
            // deadline processing or spinning indefinitely.
            ScheduleInvariantRetry();
        }
        finally
        {
            Volatile.Write(ref _scanRunning, 0);
            ReconcileDeadlineTimer();
        }
    }

    private static int GetInitialSnapshotCapacity(int activeHint, int maxCalls)
        => Math.Min(
            maxCalls,
            Math.Max(
                Math.Min(MinimumSnapshotCapacity, maxCalls),
                SaturatingAdd(activeHint, SnapshotHeadroom)));

    private static int GetNextSnapshotCapacity(
        int currentCapacity,
        int attempt,
        int activeHint,
        int maxCalls)
    {
        if (attempt == MaximumSnapshotAttempts - 2)
            return maxCalls;

        var doubled = currentCapacity > maxCalls / 2
            ? maxCalls
            : currentCapacity * 2;
        var hinted = Math.Min(maxCalls, SaturatingAdd(activeHint, SnapshotHeadroom));
        return Math.Max(doubled, hinted);
    }

    private static int SaturatingAdd(int value, int addend)
        => value > int.MaxValue - addend ? int.MaxValue : value + addend;

    private void ScanSnapshot(
        ServerCallCancellationLease[] snapshot,
        int count)
    {
        for (var index = 0; index < count; index++)
        {
            var callLease = snapshot[index];
            if (!callLease.TryAcquire())
                continue;
            try
            {
                var call = callLease.State;
                var deadline = call.Deadline;
                if (!deadline.HasValue)
                    continue;
                if (deadline.IsExpired(_timeProvider))
                    call.TryCancel(ServerCallCancellationReason.DeadlineExceeded);
                else
                    UpdateEarliestDeadline(deadline);
            }
            finally
            {
                callLease.ReleaseUse();
            }
        }
    }

    private void ScheduleInvariantRetry()
        => UpdateEarliestDeadline(RpcDeadline.Create(TimeSpan.FromSeconds(1), _timeProvider));

    private void ReconcileDeadlineTimer()
    {
        ExceptionDispatchInfo? originalFailure = null;
        while (Volatile.Read(ref _disposed) == 0)
        {
            RpcDeadline next;
            long revision;
            lock (_deadlineGate)
            {
                if (Volatile.Read(ref _disposed) != 0 || !_hasApproximateEarliestDeadline)
                    break;
                next = _approximateEarliestDeadline;
                revision = _deadlineRevision;
            }

            try
            {
                ArmDeadlineTimer(next);
            }
            catch (Exception error)
            {
                if (originalFailure is null)
                {
                    // A provider can reenter and then change the timer before throwing.
                    // Retry once with the latest bound, never with our stale snapshot.
                    originalFailure = ExceptionDispatchInfo.Capture(error);
                    continue;
                }

                lock (_deadlineGate)
                {
                    // The timer's physical state is uncertain, even if another registration
                    // succeeded during Change. Keep the current minimum, not the failed one.
                    if (Volatile.Read(ref _disposed) == 0 && _hasApproximateEarliestDeadline)
                    {
                        _mustRetryDeadlineArm = true;
                        _deadlineRevision++;
                    }
                }
                break;
            }

            lock (_deadlineGate)
            {
                if (Volatile.Read(ref _disposed) != 0 || !_hasApproximateEarliestDeadline)
                    break;
                if (revision == _deadlineRevision)
                {
                    _mustRetryDeadlineArm = false;
                    break;
                }
            }
        }

        originalFailure?.Throw();
    }

    private void ArmDeadlineTimer(RpcDeadline deadline)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        var delay = deadline.GetRemaining(_timeProvider);
        if (delay > SharpLinkTimer.MaximumDelay)
            delay = SharpLinkTimer.MaximumDelay;
        try
        {
            _timer.Change(delay, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
        {
        }
    }
}
