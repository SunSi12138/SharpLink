using System.Linq;
using SharpLink.Client;
using SharpLink.Runtime;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Client;

public sealed class PlainOneWayDeadlineOverflowTests
{
    [Test]
    public async Task AvailabilityReturnsOnlyAfterCallerAndPhysicalFrameFinish()
    {
        var clock = new ManualTimeProvider();
        using var overflow = new PlainOneWayDeadlineOverflow(clock);
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(5), clock);
        var leased = new PlainOneWayDeadlineWaiter[PlainOneWayDeadlineOverflow.Capacity];
        for (var i = 0; i < leased.Length; i++)
            leased[i] = overflow.TryReserve(deadline) ?? throw new Exception("expected an unused bounded slot");
        Ensure(leased.Distinct().Count() == leased.Length && overflow.TryReserve(deadline) is null,
            "reservations are distinct and never exceed the configured bound");

        try
        {
            var first = leased[0].WaitForAcceptedFrameAsync();
            leased[1].SkipWait(frameAccepted: true);
            ((IFrameFlushCompletion)leased[0]).Complete(null);
            Ensure(overflow.TryReserve(deadline) is null, "neither partial completion returns a slot");

            await first;
            var callerLast = overflow.TryReserve(deadline);
            Ensure(ReferenceEquals(callerLast, leased[0]), "the consumed physical result returns its own slot");

            ((IFrameFlushCompletion)leased[1]).Complete(new IOException("late physical result"));
            var pumpLast = overflow.TryReserve(deadline);
            Ensure(ReferenceEquals(pumpLast, leased[1]), "abandoned wait returns its slot only after physical completion");
            Ensure(clock.CreatedTimerCount == leased.Length, "renting recycled slots does not allocate another timer");
        }
        finally
        {
            // At success, every item is reserved but has no queued frame attached.
            foreach (var slot in leased)
                slot.SkipWait(frameAccepted: false);
        }
    }

    [Test]
    public async Task CloseDisposesIdleTimersButLetsLatePhysicalFailureSettleAnActiveSlot()
    {
        var clock = new ManualTimeProvider();
        using var overflow = new PlainOneWayDeadlineOverflow(clock);
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(5), clock);
        var inFlight = overflow.TryReserve(deadline) ?? throw new Exception("expected a first slot");
        var idle = overflow.TryReserve(deadline) ?? throw new Exception("expected a second slot");
        idle.SkipWait(frameAccepted: false);
        var physical = inFlight.WaitForAcceptedFrameAsync();
        overflow.Dispose();
        Ensure(overflow.TryReserve(deadline) is null && clock.ActiveTimerCount == 1 && !physical.IsCompleted,
            "closure forbids new reservations and does not end an owned frame");

        var failure = new IOException("physical send fault");
        ((IFrameFlushCompletion)inFlight).Complete(failure);
        try
        {
            await physical;
            throw new Exception("an accepted request must retain its physical fault");
        }
        catch (IOException exception) when (ReferenceEquals(exception, failure)) { }

        await clock.WaitForTimersDrainedAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Ensure(clock.ActiveTimerCount == 0, "closure drains the last timer after both owners are done");
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }
}
