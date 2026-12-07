using SharpLink.Client;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Client;

public class RetryBackoffDelayPoolTests
{
    private static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(5);

    [Test]
    public async Task InlineConsumerShouldNotReuseTimerUntilProducerExits()
    {
        var clock = new ManualTimeProvider();
        var pool = new RetryBackoffDelayPool(clock);
        using var shutdown = new CancellationTokenSource();
        using var firstStop = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
        using var nestedStop = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
        using var nextStop = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);

        var first = pool.WaitAsync(Delay, firstStop.Token).ConfigureAwait(false).GetAwaiter();
        var nested = default(ValueTask);
        var consumed = false;
        first.UnsafeOnCompleted(() =>
        {
            first.GetResult();
            firstStop.Dispose();
            nested = pool.WaitAsync(Delay, nestedStop.Token);
            consumed = true;
        });

        clock.Advance(Delay);
        Ensure(consumed && !nested.IsCompleted && clock.CreatedTimerCount == 2,
            "an inline continuation must rent a different timer for its next wait");

        var next = pool.WaitAsync(Delay, nextStop.Token);
        Ensure(clock.CreatedTimerCount == 2 && !next.IsCompleted,
            "the first timer should be reusable after the callback and the consumer finish");
        clock.Advance(Delay);
        await nested;
        await next;
    }

    [Test]
    public async Task StopShouldRetireTheArmedTimerAndPreserveCancellationToken()
    {
        var clock = new ManualTimeProvider();
        var pool = new RetryBackoffDelayPool(clock);
        using var shutdown = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
        var pending = pool.WaitAsync(Delay, linked.Token);
        Ensure(!pending.IsCompleted && clock.ActiveTimerCount == 1, "the pending wait must own a live timer");

        shutdown.Cancel();
        TaskCanceledException? failure = null;
        try { await pending; }
        catch (TaskCanceledException error) { failure = error; }

        Ensure(failure?.CancellationToken == linked.Token && clock.ActiveTimerCount == 0,
            "stop must cancel with the original token and dispose the timer");

        using var nextStop = new CancellationTokenSource();
        var next = pool.WaitAsync(Delay, nextStop.Token);
        Ensure(clock.CreatedTimerCount == 2 && !next.IsCompleted,
            "a cancelled arm must not return to the pool");
        clock.Advance(Delay);
        await next;
    }

    [Test]
    public async Task NaturalSystemCallbackBeforeRegistrationMustWinButNotReturnItsTimer()
    {
        var limit = TimeSpan.FromSeconds(5);
        var clock = new FirstArmRegistrationGate(limit);
        var pool = new RetryBackoffDelayPool(clock);
        using var shutdown = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
        var first = Task.Run(async () => await pool.WaitAsync(Delay, linked.Token));
        try
        {
            // The real BCL callback ran, but Change has not returned to the code
            // registering the linked token. Registration will now see cancellation.
            await clock.FirstCallback.Task.WaitAsync(limit);
            shutdown.Cancel();
        }
        finally
        {
            clock.AllowRegistration.TrySetResult();
        }

        await first.WaitAsync(limit);
        using var nextStop = new CancellationTokenSource();
        await pool.WaitAsync(Delay, nextStop.Token).AsTask().WaitAsync(limit);
        Ensure(clock.Created == 2 && clock.FirstTimerDisposed,
            "a naturally completed arm that could not detach its registration must be retired");
    }

    private sealed class FirstArmRegistrationGate(TimeSpan limit) : TimeProvider
    {
        internal readonly TaskCompletionSource FirstCallback = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource AllowRegistration = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TimeSpan _limit = limit;
        private int _created;
        private int _firstDisposed;
        internal int Created => Volatile.Read(ref _created);
        internal bool FirstTimerDisposed => Volatile.Read(ref _firstDisposed) != 0;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (Interlocked.Increment(ref _created) != 1)
                return System.CreateTimer(callback, state, dueTime, period);

            var first = System.CreateTimer(s =>
            {
                callback(s);
                FirstCallback.TrySetResult();
            }, state, dueTime, period);
            return new GatedTimer(first, this);
        }

        private sealed class GatedTimer(ITimer timer, FirstArmRegistrationGate owner) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                var changed = timer.Change(dueTime, period);
                owner.AllowRegistration.Task.WaitAsync(owner._limit).GetAwaiter().GetResult();
                return changed;
            }

            public void Dispose()
            {
                timer.Dispose();
                Volatile.Write(ref owner._firstDisposed, 1);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
