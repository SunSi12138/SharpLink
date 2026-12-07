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

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
