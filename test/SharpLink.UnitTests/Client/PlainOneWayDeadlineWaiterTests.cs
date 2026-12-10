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
        var wait = Start(waiter, clock, 10);
        Complete(waiter);
        Require(!Reserve(waiter, clock, 10));
        await wait.AsTask().WaitAsync(TimeSpan.FromSeconds(3));

        var nextWait = Start(waiter, clock, 12);
        Complete(waiter);
        await nextWait.AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        Require(clock.CreatedTimerCount == 1);
    }

    [Test]
    public async Task EarlierArmCannotExpireTheNextEmission()
    {
        var clock = new ManualTimeProvider();
        using var waiter = new PlainOneWayDeadlineWaiter(clock);
        var firstWait = Start(waiter, clock, 5);
        Complete(waiter);
        await firstWait.AsTask().WaitAsync(TimeSpan.FromSeconds(3));

        var nextWait = Start(waiter, clock, 10);
        clock.Advance(TimeSpan.FromSeconds(5));
        Require(!nextWait.IsCompleted);
        Require(clock.EarliestTimerTimestamp == TimeSpan.FromSeconds(10).Ticks);
        clock.Advance(TimeSpan.FromSeconds(5));
        await ExpectTimeout(nextWait);
        Complete(waiter);
    }

    [Test]
    public async Task TimeoutKeepsSlotOwnedUntilLatePhysicalFault()
    {
        var clock = new ManualTimeProvider();
        using var waiter = new PlainOneWayDeadlineWaiter(clock);
        var wait = Start(waiter, clock, 5);
        clock.Advance(TimeSpan.FromSeconds(5));
        await ExpectTimeout(wait);
        Require(!Reserve(waiter, clock, 10));

        waiter.Dispose();
        Require(clock.ActiveTimerCount == 1);
        Complete(waiter, new InvalidOperationException("late physical failure"));
        await clock.WaitForTimersDrainedAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Require(clock.ActiveTimerCount == 0);
    }

    [Test]
    public async Task ClosingWaiterStillForwardsActiveEmissionFailure()
    {
        var clock = new ManualTimeProvider();
        using var waiter = new PlainOneWayDeadlineWaiter(clock);
        var wait = Start(waiter, clock, 10);
        waiter.Dispose();
        Require(!Reserve(waiter, clock, 5));
        Require(clock.ActiveTimerCount == 1);

        var failure = new InvalidOperationException("pump closed");
        Complete(waiter, failure);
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

    [Test]
    public void RejectedReservationDoesNotArmATimerOrLeaveTheSlotOwned()
    {
        var clock = new ManualTimeProvider();
        using var waiter = new PlainOneWayDeadlineWaiter(clock);

        Require(Reserve(waiter, clock, 5));
        Require(clock.EarliestTimerTimestamp == long.MaxValue);
        clock.Advance(TimeSpan.FromSeconds(5));
        waiter.SkipWait(frameAccepted: false);

        Require(Reserve(waiter, clock, 10));
        waiter.SkipWait(frameAccepted: false);
        Require(clock.CreatedTimerCount == 1);
    }

    [Test]
    public void AcceptedFrameAbandonedBeforeWaitRetainsTheSlotUntilPhysicalCompletion()
    {
        var clock = new ManualTimeProvider();
        using var waiter = new PlainOneWayDeadlineWaiter(clock);

        Require(Reserve(waiter, clock, 5));
        clock.Advance(TimeSpan.FromSeconds(5));
        waiter.SkipWait(frameAccepted: true);
        Require(!Reserve(waiter, clock, 10));
        Complete(waiter, new InvalidOperationException("transport closed"));
        Require(Reserve(waiter, clock, 10));
        waiter.SkipWait(frameAccepted: false);
    }

    [Test]
    public async Task PhysicalCompletionBeforeWaitPreservesTheResultUntilItIsConsumed()
    {
        var clock = new ManualTimeProvider();
        using var waiter = new PlainOneWayDeadlineWaiter(clock);
        Require(Reserve(waiter, clock, 5));
        var failure = new IOException("pump faulted before the client began awaiting");
        Complete(waiter, failure);
        Require(!Reserve(waiter, clock, 10));

        var wait = waiter.WaitForAcceptedFrameAsync();
        Require(wait.IsCompleted);
        try
        {
            await wait;
            throw new Exception("Expected the already-observed transport fault");
        }
        catch (IOException exception) when (ReferenceEquals(exception, failure))
        {
        }

        Require(Reserve(waiter, clock, 10));
        waiter.SkipWait(frameAccepted: false);
        Require(clock.EarliestTimerTimestamp == long.MaxValue);
    }

    private static bool Reserve(PlainOneWayDeadlineWaiter waiter, ManualTimeProvider clock, int seconds)
        => waiter.TryReserve(RpcDeadline.Create(TimeSpan.FromSeconds(seconds), clock));

    private static ValueTask Start(PlainOneWayDeadlineWaiter waiter, ManualTimeProvider clock, int seconds)
    {
        Require(Reserve(waiter, clock, seconds));
        return waiter.WaitForAcceptedFrameAsync();
    }

    private static void Complete(PlainOneWayDeadlineWaiter waiter, Exception? exception = null)
        => ((IFrameFlushCompletion)waiter).Complete(exception);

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
