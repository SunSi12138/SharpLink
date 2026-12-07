using System.Threading;
using SharpLink.Client;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Client;

public sealed class PlainOneWayDeadlineWaiterTests
{
    [Test]
    public async Task SlotIsNotReusedBeforeCallerConsumesResult()
    {
        var clock = new ManualTimeProvider();
        using var waiter = new PlainOneWayDeadlineWaiter(clock);
        var first = Source();
        Require(Start(waiter, clock, first.Task, 10, out var wait));
        first.SetResult(true);
        Require(!Start(waiter, clock, Source().Task, 10, out _));
        await wait.AsTask().WaitAsync(TimeSpan.FromSeconds(3));

        var next = Source();
        Require(Start(waiter, clock, next.Task, 12, out var nextWait));
        next.SetResult(true);
        await nextWait.AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        Require(clock.CreatedTimerCount == 1);
    }

    [Test]
    public async Task EarlierArmCannotExpireTheNextEmission()
    {
        var clock = new ManualTimeProvider();
        using var waiter = new PlainOneWayDeadlineWaiter(clock);
        var first = Source();
        Require(Start(waiter, clock, first.Task, 5, out var firstWait));
        first.SetResult(true);
        await firstWait.AsTask().WaitAsync(TimeSpan.FromSeconds(3));

        var next = Source();
        Require(Start(waiter, clock, next.Task, 10, out var nextWait));
        clock.Advance(TimeSpan.FromSeconds(5));
        Require(!nextWait.IsCompleted);
        Require(clock.EarliestTimerTimestamp == TimeSpan.FromSeconds(10).Ticks);
        clock.Advance(TimeSpan.FromSeconds(5));
        await ExpectTimeout(nextWait);
        next.SetResult(true);
    }

    [Test]
    public async Task TimeoutKeepsSlotOwnedUntilLatePhysicalFault()
    {
        var clock = new ManualTimeProvider();
        using var waiter = new PlainOneWayDeadlineWaiter(clock);
        var emission = Source();
        Require(Start(waiter, clock, emission.Task, 5, out var wait));
        clock.Advance(TimeSpan.FromSeconds(5));
        await ExpectTimeout(wait);
        Require(!Start(waiter, clock, Source().Task, 10, out _));

        waiter.Dispose();
        Require(clock.ActiveTimerCount == 1);
        emission.SetException(new InvalidOperationException("late physical failure"));
        await clock.WaitForTimersDrainedAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Require(clock.ActiveTimerCount == 0);
    }

    [Test]
    public async Task ClosingWaiterStillForwardsActiveEmissionFailure()
    {
        var clock = new ManualTimeProvider();
        using var waiter = new PlainOneWayDeadlineWaiter(clock);
        var emission = Source();
        Require(Start(waiter, clock, emission.Task, 10, out var wait));
        waiter.Dispose();
        Require(!Start(waiter, clock, Source().Task, 5, out _));
        Require(clock.ActiveTimerCount == 1);

        var failure = new InvalidOperationException("pump closed");
        emission.SetException(failure);
        try
        {
            await wait.AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            throw new Exception("Expected the original emission failure");
        }
        catch (InvalidOperationException exception) when (ReferenceEquals(exception, failure))
        {
        }

        await clock.WaitForTimersDrainedAsync().WaitAsync(TimeSpan.FromSeconds(3));
    }

    private static TaskCompletionSource<bool> Source()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static bool Start(PlainOneWayDeadlineWaiter waiter, ManualTimeProvider clock, Task task,
        int seconds, out ValueTask wait)
        => waiter.TryWait(task, RpcDeadline.Create(TimeSpan.FromSeconds(seconds), clock), out wait);

    private static async Task ExpectTimeout(ValueTask wait)
    {
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            await wait.AsTask().WaitAsync(watchdog.Token);
            throw new Exception("Expected the active emission deadline");
        }
        catch (TimeoutException)
        {
        }
    }

    private static void Require(bool success)
    {
        if (!success)
            throw new Exception("Unexpected OneWay deadline waiter state.");
    }
}
