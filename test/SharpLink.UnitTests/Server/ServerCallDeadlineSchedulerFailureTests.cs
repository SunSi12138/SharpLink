using System.Buffers;
using System.Threading;
using SharpLink.Server;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Server;

public class ServerCallDeadlineSchedulerFailureTests
{
    [Test]
    public void DisposeDuringScanShouldLeaveTimerDisarmed()
    {
        var timeProvider = new ManualTimeProvider();
        var calls = new StripedLongMap<ServerCallCancellationState>(new RuntimeConcurrencyOptions());
        var pool = new FailureTrackingLeasePool();
        var scheduler = new ServerCallDeadlineScheduler(calls, maxCalls: 8, timeProvider, pool);
        var state = CreateState(1, TimeSpan.FromSeconds(1), timeProvider);
        calls.Set(state.RequestId, state);
        scheduler.Register(state);
        pool.OnRent = scheduler.Dispose;

        timeProvider.Advance(TimeSpan.FromSeconds(1));

        Ensure(timeProvider.ActiveTimerCount == 0,
            "disposing during a scan must prevent the callback from re-arming its timer");
        Ensure(pool.RentCount == 1, "the in-flight scan should complete at most one rent");
        Ensure(!pool.SawLiveLeaseOnReturn,
            "disposing during a scan must not leave a captured lease in the returned array");

        _ = calls.TryRemove(state.RequestId, state);
        state.Dispose();
    }

    [Test]
    public void ReturnExceptionShouldStillRearmFutureDeadline()
    {
        var timeProvider = new ManualTimeProvider();
        var calls = new StripedLongMap<ServerCallCancellationState>(new RuntimeConcurrencyOptions());
        var pool = new FailureTrackingLeasePool { ThrowOnNextReturn = true };
        using var scheduler = new ServerCallDeadlineScheduler(calls, maxCalls: 8, timeProvider, pool);
        var first = CreateState(10, TimeSpan.FromSeconds(1), timeProvider);
        var second = CreateState(11, TimeSpan.FromSeconds(2), timeProvider);
        calls.Set(first.RequestId, first);
        calls.Set(second.RequestId, second);
        scheduler.Register(first);
        scheduler.Register(second);

        try
        {
            timeProvider.Advance(TimeSpan.FromSeconds(1));
            throw new Exception("the injected pool return failure should escape the deterministic timer callback");
        }
        catch (InvalidOperationException exception) when (exception.Message == "injected return failure")
        {
        }

        Ensure(first.Reason == ServerCallCancellationReason.DeadlineExceeded,
            "the expired entry must be processed before the injected return failure");
        Ensure(second.Reason == ServerCallCancellationReason.None,
            "the later deadline must remain live after the failed scan cleanup");
        Ensure(timeProvider.ActiveTimerCount == 1,
            "the outer scan finally must re-arm the later deadline even when pool return throws");

        timeProvider.Advance(TimeSpan.FromSeconds(1));

        Ensure(second.Reason == ServerCallCancellationReason.DeadlineExceeded,
            "the re-armed timer must process the future deadline after the prior scan exception");
        Ensure(!pool.SawLiveLeaseOnReturn,
            "partial/failing cleanup must not return a snapshot retaining a live lease");

        Cleanup(calls, first);
        Cleanup(calls, second);

        // Also verify re-arming when Change itself fails, before any scan can run.
        VerifyTimerChangeFailures();
    }

    [Test]
    [NotInParallel]
    public void OneHundredThousandScansShouldReturnEveryStateToItsPool()
    {
        const int iterations = 100_000;
        var timeProvider = new ManualTimeProvider();
        var calls = new StripedLongMap<ServerCallCancellationState>(new RuntimeConcurrencyOptions());
        var pool = new FailureTrackingLeasePool();
        using var scheduler = new ServerCallDeadlineScheduler(calls, maxCalls: 1, timeProvider, pool);

        for (var iteration = 0; iteration < iterations; iteration++)
        {
            var state = CreateState(iteration + 100, TimeSpan.FromTicks(1), timeProvider);
            calls.Set(state.RequestId, state);
            scheduler.Register(state);

            timeProvider.Advance(TimeSpan.FromTicks(1));

            Ensure(state.Reason == ServerCallCancellationReason.DeadlineExceeded,
                "every repeated scan must still acquire and release its generation-bound lease");
            Ensure(calls.TryRemove(state.RequestId, state), "repeated scan cleanup");
            state.Dispose();

            var reused = CreateState(1_000_000L + iteration, TimeSpan.FromSeconds(1), timeProvider);
            Ensure(ReferenceEquals(state, reused),
                "disposed scan state must be immediately reusable, proving no lease use count remains");
            reused.Dispose();
        }

        Ensure(pool.RentCount == iterations,
            "each isolated exact-deadline scan should perform one bounded snapshot rent");
        Ensure(!pool.SawLiveLeaseOnReturn,
            "100k repeated scans must not return any snapshot retaining a live lease reference");
    }

    private static void VerifyTimerChangeFailures()
    {
        VerifyFailedArm(failures: 1, earlierReentrantCall: false);
        VerifyFailedArm(failures: 2, earlierReentrantCall: false);
        VerifyFailedArm(failures: 1, earlierReentrantCall: true);

        var time = new FailingClock { Failures = 1 };
        var calls = new StripedLongMap<ServerCallCancellationState>(new RuntimeConcurrencyOptions());
        using var scheduler = new ServerCallDeadlineScheduler(calls, maxCalls: 8, time);
        var state = CreateState(24, TimeSpan.FromSeconds(1), time.Clock);
        time.DuringFailure = scheduler.Dispose;
        calls.Set(state.RequestId, state);
        try
        {
            scheduler.Register(state);
            throw new Exception("dispose hid the original failure");
        }
        catch (InvalidOperationException e) when (ReferenceEquals(e, time.Original)) { }
        finally { Cleanup(calls, state); }
        Ensure(time.Changes == 1 && time.Clock.ActiveTimerCount == 0, "do not arm after dispose");
    }

    private static void VerifyFailedArm(int failures, bool earlierReentrantCall)
    {
        var time = new FailingClock();
        var calls = new StripedLongMap<ServerCallCancellationState>(new RuntimeConcurrencyOptions());
        using var scheduler = new ServerCallDeadlineScheduler(calls, maxCalls: 8, time);
        var failed = CreateState(20, TimeSpan.FromSeconds(1), time.Clock);
        var delay = TimeSpan.FromMilliseconds(earlierReentrantCall ? 500 : 2000);
        var live = CreateState(21, delay, time.Clock);
        var later = CreateState(22, TimeSpan.FromSeconds(4), time.Clock);
        var previous = CreateState(23, TimeSpan.FromSeconds(10), time.Clock);
        try
        {
            if (failures == 2)
            {
                calls.Set(previous.RequestId, previous);
                scheduler.Register(previous);
            }

            time.Changes = 0;
            time.Failures = failures;
            time.WriteAfterReentry = earlierReentrantCall;
            time.DuringFailure = () =>
            {
                calls.Set(live.RequestId, live);
                scheduler.Register(live);
            };
            calls.Set(failed.RequestId, failed);
            try
            {
                scheduler.Register(failed);
                throw new Exception("tracking failure was lost");
            }
            catch (InvalidOperationException e) when (ReferenceEquals(e, time.Original)) { }
            Ensure(calls.TryRemove(failed.RequestId, failed), "remove only the failed owner");
            Ensure(time.Changes == (earlierReentrantCall ? 3 : 2), "one recovery plus any earlier registration");

            if (failures == 2)
            {
                // The old 10s timer cannot cover the 2s call which joined the failed arm.
                calls.Set(later.RequestId, later);
                time.DuringSuccess = () => scheduler.Register(later);
                scheduler.Register(later);
                Ensure(time.DuringSuccess is null, "the recovery should exercise reentrant registration");
                Ensure(time.Changes == 3, "later registration must retry a failed arm");
            }

            time.Clock.Advance(delay - TimeSpan.FromTicks(1));
            Ensure(live.Reason == ServerCallCancellationReason.None, "a shared bound must not expire the call early");
            time.Clock.Advance(TimeSpan.FromTicks(1));
            Ensure(live.Reason == ServerCallCancellationReason.DeadlineExceeded, "the surviving call must expire on time");
            if (failures == 2)
            {
                time.Clock.Advance(TimeSpan.FromSeconds(2));
                Ensure(later.Reason == ServerCallCancellationReason.DeadlineExceeded, "retry trigger lost its own deadline");
                time.Clock.Advance(TimeSpan.FromSeconds(6));
                Ensure(previous.Reason == ServerCallCancellationReason.DeadlineExceeded, "original timer's call was lost");
            }
        }
        finally
        {
            Cleanup(calls, failed);
            Cleanup(calls, live);
            Cleanup(calls, later);
            Cleanup(calls, previous);
        }
    }

    private sealed class FailingClock : TimeProvider
    {
        internal ManualTimeProvider Clock { get; } = new();
        internal InvalidOperationException Original { get; } = new("first arm failure");
        internal Action? DuringFailure;
        internal Action? DuringSuccess;
        internal bool WriteAfterReentry;
        internal int Changes;
        internal int Failures;

        public override long TimestampFrequency => Clock.TimestampFrequency;
        public override long GetTimestamp() => Clock.GetTimestamp();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => new FailingTimer(this, Clock.CreateTimer(callback, state, dueTime, period));

        private sealed class FailingTimer(FailingClock owner, ITimer inner) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                owner.Changes++;
                if (owner.Failures == 0)
                {
                    var onSuccess = owner.DuringSuccess;
                    owner.DuringSuccess = null;
                    onSuccess?.Invoke();
                    return inner.Change(dueTime, period);
                }

                owner.Failures--;
                var hook = owner.DuringFailure;
                owner.DuringFailure = null;
                hook?.Invoke();
                if (owner.WriteAfterReentry)
                    inner.Change(dueTime, period); // Simulate overwriting a newer successful Change before failing.
                throw hook is not null ? owner.Original : new InvalidOperationException("second arm failure");
            }

            public void Dispose() => inner.Dispose();
            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }

    private static ServerCallCancellationState CreateState(
        long requestId,
        TimeSpan deadlineAfter,
        ManualTimeProvider timeProvider)
        => ServerCallCancellationState.Rent(
            requestId,
            RpcDeadline.Create(deadlineAfter, timeProvider),
            timeProvider,
            CancellationToken.None,
            CancellationToken.None,
            supportsCooperativeCancellation: false);

    private static void Cleanup(
        StripedLongMap<ServerCallCancellationState> calls,
        ServerCallCancellationState state)
    {
        _ = calls.TryRemove(state.RequestId, state);
        state.Dispose();
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }

    private sealed class FailureTrackingLeasePool : ArrayPool<ServerCallCancellationLease>
    {
        internal Action? OnRent { get; set; }
        internal bool ThrowOnNextReturn { get; set; }
        internal bool SawLiveLeaseOnReturn { get; private set; }
        internal int RentCount { get; private set; }

        public override ServerCallCancellationLease[] Rent(int minimumLength)
        {
            RentCount++;
            OnRent?.Invoke();
            return new ServerCallCancellationLease[minimumLength];
        }

        public override void Return(ServerCallCancellationLease[] array, bool clearArray = false)
        {
            for (var index = 0; index < array.Length; index++)
            {
                if (!array[index].TryAcquire())
                    continue;
                SawLiveLeaseOnReturn = true;
                array[index].ReleaseUse();
            }

            if (!ThrowOnNextReturn)
                return;

            ThrowOnNextReturn = false;
            throw new InvalidOperationException("injected return failure");
        }
    }
}
