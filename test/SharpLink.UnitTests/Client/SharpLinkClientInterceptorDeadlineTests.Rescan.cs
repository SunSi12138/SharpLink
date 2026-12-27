using System.Threading;
using SharpLink.Client;
using SharpLink.Sdk;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Client;

public partial class SharpLinkClientInterceptorDeadlineTests
{
    [Test]
    public async Task ExpiringRefillsMustNotStarveAnAlreadyExpiredSlot()
    {
        const int capacity = UnaryInterceptorDeadlineScheduler.ShardCapacity;
        var clock = new RescanClock();
        using var scheduler = new UnaryInterceptorDeadlineScheduler(clock, shardCount: 1);
        var pool = new UnaryInterceptorDeadlineRace.RetainedPool(clock, scheduler);
        var owners = new UnaryInterceptorDeadlineRace.Receipt<SharpLinkClientInvocationResult>[capacity + 2];
        var sources = new PendingShortCircuitInterceptor[owners.Length];
        var ready = new ValueTask[owners.Length];
        var tick = TimeSpan.FromTicks(1);

        void Register(int index)
        {
            var source = sources[index] = new PendingShortCircuitInterceptor(sourceBacked: true);
            owners[index] = pool.Rent(source.CreateInvocation(), RpcDeadline.Create(tick, clock));
            ready[index] = owners[index].WaitForReadyAsync();
        }

        Register(0);
        Register(1);
        var next = 2;
        scheduler.BeforeNotifyForTests = () =>
        {
            if (next == owners.Length)
                return;
            // Refill the popped slot and let it expire before the next pop.
            Register(next++);
            clock.Inner.AdvanceWithoutRunningTimers(tick);
        };
        var originalPairNotified = false;
        clock.AfterFirstCallback = () => originalPairNotified = ready[0].IsCompleted && ready[1].IsCompleted;
        clock.Inner.Advance(TimeSpan.FromTicks(capacity + 1));
        scheduler.BeforeNotifyForTests = null;
        Ensure(next == owners.Length && clock.Inner.CreatedTimerCount == 1,
            "every pop in the first callback must be followed by a refill of the same shard");

        var late = new InvalidOperationException("late result");
        for (var i = 0; i < owners.Length; i++)
        {
            Ensure(ready[i].IsCompleted, "the immediate rescan must drain the last refills");
            await ready[i];
            Ensure(!owners[i].TryClaim(out _), "the expired receipt cannot claim a result");
            owners[i].Dispose();
            sources[i].Publish(1, late, default);
            await sources[i].Consumed.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Ensure(originalPairNotified, "both original slots must be notified within one full scan despite refills");
    }

    [Test]
    public async Task FullDeadlineScanMustNotLetLaterRegistrationsPostponeSurvivors()
    {
        await VerifyFullScanAsync(1);
        await VerifyFullScanAsync(UnaryInterceptorDeadlineScheduler.ShardCapacity);
    }

    private static async Task VerifyFullScanAsync(int refillAt)
    {
        const int capacity = UnaryInterceptorDeadlineScheduler.ShardCapacity;
        var clock = new RescanClock();
        using var scheduler = new UnaryInterceptorDeadlineScheduler(clock, shardCount: 1);
        var pool = new UnaryInterceptorDeadlineRace.RetainedPool(clock, scheduler);
        var owners = new UnaryInterceptorDeadlineRace.Receipt<SharpLinkClientInvocationResult>[capacity + 2];
        var sources = new PendingShortCircuitInterceptor[owners.Length];
        var ready = new Task[owners.Length];
        var second = TimeSpan.FromSeconds(1);

        void Register(int index, TimeSpan timeout)
        {
            var source = sources[index] = new PendingShortCircuitInterceptor(sourceBacked: true);
            owners[index] = pool.Rent(source.CreateInvocation(), RpcDeadline.Create(timeout, clock));
            ready[index] = owners[index].WaitForReadyAsync().AsTask();
        }

        for (var i = 0; i < capacity; i++)
            Register(i, second);

        // Refill a popped slot while the first callback is notifying expired owners.
        var notifications = 0;
        scheduler.BeforeNotifyForTests = () =>
        {
            if (++notifications == refillAt)
                Register(capacity, second);
        };
        // Register the long wait after the callback yields but before its immediate rescan.
        clock.AfterFirstCallback = () => Register(capacity + 1, TimeSpan.FromHours(1));
        clock.Inner.Advance(second);
        scheduler.BeforeNotifyForTests = null;
        Ensure(notifications == capacity && clock.Inner.CreatedTimerCount == 1,
            "the first callback must exhaust its budget on a single shared shard");
        Ensure(!ready[capacity].IsCompleted && !ready[^1].IsCompleted &&
            clock.Inner.EarliestTimerTimestamp == 2 * second.Ticks,
            "the rescan must preserve the shorter deadline after the longer registration");

        clock.Inner.Advance(second);
        var late = new InvalidOperationException("late result");
        for (var i = 0; i <= capacity; i++)
        {
            await ready[i].WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(!owners[i].TryClaim(out _), "only the deadline may claim an expired receipt");
            owners[i].Dispose();
            sources[i].Publish(1, late, default);
            await sources[i].Consumed.WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(sources[i].Consumptions == 1, "each late source must be consumed exactly once");
        }

        Ensure(!ready[^1].IsCompleted, "the long wait must remain independent");
        sources[^1].Publish(0, late, default, value: 73);
        await ready[^1].WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(owners[^1].TryClaim(out var value) && value.GetValue<int>() == 73,
            "the surviving owner must receive its original value");
        owners[^1].Dispose();
    }

    private sealed class RescanClock : TimeProvider
    {
        internal readonly ManualTimeProvider Inner = new();
        internal Action? AfterFirstCallback;
        public override long TimestampFrequency => Inner.TimestampFrequency;
        public override long GetTimestamp() => Inner.GetTimestamp();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => Inner.CreateTimer(timerState =>
            {
                callback(timerState);
                Interlocked.Exchange(ref AfterFirstCallback, null)?.Invoke();
            }, state, dueTime, period);
    }
}
