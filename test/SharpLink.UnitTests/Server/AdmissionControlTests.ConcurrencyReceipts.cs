using SharpLink.Server;

namespace SharpLink.UnitTests.Server;

public sealed partial class AdmissionControlTests
{
    [Test]
    public async Task MixedConcurrencyQueuePreservesFifoAfterHeadAndMiddleCancellation()
    {
        var options = QueuedConcurrencyOptions(TimeSpan.FromSeconds(30));
        options.MaxQueuedCalls = 4;
        await using var controller = SharpLinkAdmissionController.Create(options, []);
        var context = CreateContext();
        using var head = RentPlainAdmissionCall(1);
        using var middle = RentPlainAdmissionCall(3);
        using var tail = RentPlainAdmissionCall(4);
        using var caller = new CancellationTokenSource();
        using var holder = (await controller.AcquireAsync(context, 1, false, default)).Lease!;
        var timeout = TimeSpan.FromSeconds(5);

        var headWait = controller.AcquireAsync(context, 8, true, default, default, head).AsTask();
        var firstWait = controller.AcquireAsync(context, 16, true, default).AsTask();
        var middleWait = controller.AcquireAsync(context, 32, true, default, caller.Token, middle).AsTask();
        var tailWait = controller.AcquireAsync(context, 64, true, default, default, tail).AsTask();
        try
        {
            Ensure(controller.QueuedCalls == 4 && controller.QueuedBytes == 120, "all four calls must queue");
            Ensure(head.TryCancel(ServerCallCancellationReason.RemoteCancel), "the head must accept remote cancellation");
            caller.Cancel();
            try { await Task.WhenAll(headWait, middleWait).WaitAsync(timeout); }
            catch (OperationCanceledException) { }
            Ensure(headWait.IsCanceled && middleWait.IsCanceled && controller.ActivePermits == 1 &&
                   controller.QueuedCalls == 2 && controller.QueuedBytes == 80,
                "both cancellations must retire only their own queue charges");

            holder.Dispose();
            using var first = (await firstWait.WaitAsync(timeout)).Lease;
            Ensure(first is not null && !tailWait.IsCompleted && controller.ActivePermits == 1 &&
                   controller.QueuedCalls == 1 && controller.QueuedBytes == 64,
                "the ordinary lease must precede the surviving bound call");
            first!.Dispose();
            var last = await tailWait.WaitAsync(timeout);
            using var unexpectedLease = last.Lease;
            Ensure(last.HasBoundLogicalPermit && controller.ActivePermits == 1 &&
                   controller.QueuedCalls == 0 && controller.QueuedBytes == 0,
                "the tail must inherit the only permit and release the last queue charge");
            tail.ReleaseBoundLogicalAdmission();
            Ensure(controller.ActivePermits == 0, "the final owner must return the permit");
        }
        finally
        {
            controller.StopAccepting();
        }
    }

    [Test]
    public async Task BoundConcurrencyWaitExpiresOnTheSystemQueueTimer()
    {
        var options = QueuedConcurrencyOptions(TimeSpan.FromMilliseconds(600));
        options.MaxQueuedCalls = 2;
        await using var controller = SharpLinkAdmissionController.Create(options, []);
        var context = CreateContext();
        var limiter = controller.GlobalConcurrencyStateForTests!;
        var timeout = TimeSpan.FromSeconds(5);
        using var holder = (await controller.AcquireAsync(context, 1, false, default)).Lease!;
        using var call = RentPlainAdmissionCall(1);
        using var urgent = RentPlainAdmissionCall(2);
        var pending = controller.AcquireAsync(context, 32, true, default, default, call);
        Ensure(!pending.IsCompleted && controller.QueuedCalls == 1 && controller.QueuedBytes == 32,
            "the waiter must enter the queue before the timer expires");

        // The shorter RPC deadline replaces the original timer arm. Keep the
        // holder and FIFO untouched after that wake so only a rearm can expire the head.
        var deadline = RpcDeadline.Create(TimeSpan.FromMilliseconds(100), TimeProvider.System);
        var earlier = controller.AcquireAsync(context, 16, true, deadline, default, urgent);
        Ensure(!earlier.IsCompleted && limiter.WaitingCount == 2 && controller.QueuedBytes == 48,
            "both waiters must share the same FIFO before the first expiry");
        var firstExpiry = await earlier.AsTask().WaitAsync(timeout);
        using var unexpectedUrgentLease = firstExpiry.Lease;
        Ensure(deadline.IsExpired(TimeProvider.System) &&
               firstExpiry == AdmissionDecision.Reject("deadline", SharpLinkErrorCode.DeadlineExceeded) &&
               !pending.IsCompleted && limiter.WaitingCount == 1 && controller.QueuedCalls == 1 &&
               controller.QueuedBytes == 32 && controller.ActivePermits == 1,
            "the first wake must expire only the urgent tail and retain the original queue charge");

        var expired = await pending.AsTask().WaitAsync(timeout);
        using var unexpectedLease = expired.Lease;
        Ensure(expired == AdmissionDecision.Reject("concurrency", "global") &&
               limiter.WaitingCount == 0 && controller.ActivePermits == 1 &&
               controller.QueuedCalls == 0 && controller.QueuedBytes == 0,
            "the rearmed queue timer must expire the head and preserve the holder");

        holder.Dispose();
        using var recovered = (await controller.AcquireAsync(context, 1, false, default)).Lease;
        Ensure(recovered is not null, "the expired waiter must not take the next permit");
    }

    [Test]
    public async Task UnconsumedBoundGrantSurvivesTheNextQueueGeneration()
    {
        var options = QueuedConcurrencyOptions(TimeSpan.FromSeconds(30));
        await using var controller = SharpLinkAdmissionController.Create(options, []);
        var context = CreateContext();
        using var holder = (await controller.AcquireAsync(context, 1, false, default)).Lease!;
        using var caller = new CancellationTokenSource();
        using var previous = RentPlainAdmissionCall(1);
        using var next = RentPlainAdmissionCall(2);

        // Observe publication without consuming the receipt until another call has queued.
        var receipt = controller.AcquireAsync(context, 16, true, default, caller.Token, previous)
            .ConfigureAwait(false).GetAwaiter();
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        receipt.UnsafeOnCompleted(published.SetResult);
        holder.Dispose();
        await published.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var pending = controller.AcquireAsync(context, 32, true, default, default, next).AsTask();
        caller.Cancel();
        var original = receipt.GetResult();
        using var originalLease = original.Lease;
        Ensure(original.HasBoundLogicalPermit && !pending.IsCompleted &&
               controller.ActivePermits == 1 && controller.QueuedCalls == 1 && controller.QueuedBytes == 32,
            "late cancellation must affect neither the old receipt nor the new queue entry");
        previous.ReleaseBoundLogicalAdmission();
        var grant = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        using var nextLease = grant.Lease;
        Ensure(grant.HasBoundLogicalPermit && controller.ActivePermits == 1 &&
               controller.QueuedCalls == 0 && controller.QueuedBytes == 0,
            "the new call must receive its own grant after the previous owner releases");
    }
}
