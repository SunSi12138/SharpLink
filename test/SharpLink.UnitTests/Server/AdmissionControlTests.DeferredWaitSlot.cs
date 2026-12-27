using System.Reflection;
using SharpLink.Server;

namespace SharpLink.UnitTests.Server;

public sealed partial class AdmissionControlTests
{
    [Test]
    public async Task DisposingPinnedDeferredCallerBeforeGrantTransfersPermitToReceipt()
    {
        await using var controller = CreateDeferredWaitController();
        var limiter = controller.GlobalConcurrencyStateForTests!;
        var context = new AdmissionRequestContext(1, 2, RpcMethodKind.Unary, "conn-1", null, null, null);
        using var holder = (await controller.AcquireAsync(context, 1, false, default, default)).Lease!;
        ValueTask<AdmissionDecision> pending;
        using (var follower = RentPlainAdmissionCall(74))
        {
            pending = controller.AcquireAsync(context, 16, true, default, default, queuedPlainCall: follower);
            Ensure(!pending.IsCompleted && limiter.WaitingCount == 1 && !follower.InvocationToken.CanBeCanceled,
                "the deferred owner must be pinned while its waiter is queued");
        }

        holder.Dispose();
        var grant = await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        using (var receipt = grant.Lease)
        {
            Ensure(grant.IsAcquired && !grant.HasBoundLogicalPermit && receipt is not null &&
                   controller.ActivePermits == 1 && limiter.ActiveCount == 1 && limiter.WaitingCount == 0 &&
                   controller.QueuedCalls == 0 && controller.QueuedBytes == 0,
                "a disposed caller cannot take the permit when its final pin is released");
        }
        Ensure(controller.ActivePermits == 0 && limiter.ActiveCount == 0,
            "only the independent receipt may release the transferred permit");
    }

    [Test]
    [NotInParallel]
    public async Task CancellationBeforeDeferredAttachmentLeavesPublisherReadyForTheNextLease()
    {
        await using var controller = CreateDeferredWaitController();
        var limiter = controller.GlobalConcurrencyStateForTests!;
        var context = new AdmissionRequestContext(1, 2, RpcMethodKind.Unary, "conn-1", null, null, null);
        using var holder = (await controller.AcquireAsync(context, 1, false, default, default)).Lease!;
        ServerCallCancellationState.DeferredWaitSlot slot;
        using (var canceled = RentPlainAdmissionCall(75))
        {
            slot = IsolateDeferredWaitSlot(canceled);
            limiter.BeforeWaiterRegistrationForTests = () => canceled.TryCancel(ServerCallCancellationReason.RemoteCancel);
            try
            {
                var pending = controller.AcquireAsync(context, 16, true, default, default, queuedPlainCall: canceled);
                Ensure(pending.IsCompleted, "the installer must settle cancellation before returning");
                _ = await pending;
                throw new Exception("a cancellation that beat attachment must reach the original receipt");
            }
            catch (TaskCanceledException exception)
            {
                Ensure(exception.CancellationToken.IsCancellationRequested && slot.Spare is not null &&
                       limiter.WaitingCount == 0 && controller.QueuedBytes == 0 && limiter.ActiveCount == 1,
                    "inline cancellation must release only its own queue charge and publisher");
            }
            finally { limiter.BeforeWaiterRegistrationForTests = null; }
        }

        var spare = slot.Spare;
        using var next = RentPlainAdmissionCall(75);
        Ensure(ReferenceEquals(slot, next.GetDeferredWaitSlot()), "the same call slot must be reused");
        limiter.BeforeWaiterRegistrationForTests = holder.Dispose;
        try
        {
            var pending = controller.AcquireAsync(context, 32, true, default, default, queuedPlainCall: next);
            Ensure(pending.IsCompletedSuccessfully && (await pending).HasBoundLogicalPermit &&
                   ReferenceEquals(spare, slot.Spare) && controller.ActivePermits == 1 &&
                   limiter.ActiveCount == 1 && controller.QueuedCalls == 0 && controller.QueuedBytes == 0,
                "the canceled publisher must grant normally on its next generation");
        }
        finally { limiter.BeforeWaiterRegistrationForTests = null; }
    }

    [Test]
    [NotInParallel]
    public async Task LateCancellationCannotReplaceDeferredPublisherFromNewCallLease()
    {
        await using var controller = CreateDeferredWaitController();
        var limiter = controller.GlobalConcurrencyStateForTests!;
        var context = new AdmissionRequestContext(1, 2, RpcMethodKind.Unary, "conn-1", null, null, null);
        var timeout = TimeSpan.FromSeconds(5);
        using var holder = (await controller.AcquireAsync(context, 1, false, default, default)).Lease!;
        ServerCallCancellationState.DeferredWaitSlot slot;
        ServerCallCancellationLease oldLease;
        IDeferredAdmissionCancellation late;
        using (var first = RentPlainAdmissionCall(71))
        {
            oldLease = first.CaptureLease(first.RequestId);
            slot = IsolateDeferredWaitSlot(first);

            // IsCompleted alone can precede the producer's final acknowledgement.
            // Observe the publisher leaving its captured context before consuming.
            var published = 0;
            var marker = new AsyncLocal<bool>(change =>
            {
                if (change.ThreadContextChanged && change.PreviousValue && !change.CurrentValue)
                    Volatile.Write(ref published, 1);
            });
            marker.Value = true;
            ValueTask<AdmissionDecision> pending;
            try { pending = controller.AcquireAsync(context, 16, true, default, default, queuedPlainCall: first); }
            finally { marker.Value = false; }
            late = first.TakeDeferredAdmissionCancellationForTests();
            Ensure(first.TryCancel(ServerCallCancellationReason.RemoteCancel), "the first caller must win");
            holder.Dispose();
            Ensure(SpinWait.SpinUntil(() => Volatile.Read(ref published) != 0, timeout) && pending.IsCompleted,
                "the canceled grant must settle");
            try
            {
                _ = await pending;
                throw new Exception("the delayed notification must not turn cancellation into a grant");
            }
            catch (OperationCanceledException) { }
            Ensure(Volatile.Read(ref slot.Spare) is null && controller.ActivePermits == 0,
                "publication and consumption alone cannot recycle a claimed notification");
        }

        // Return and rent on the same thread to force immediate reuse from its shard.
        using var next = RentPlainAdmissionCall(71);
        Ensure(ReferenceEquals(slot, next.GetDeferredWaitSlot()) &&
               next.CaptureLease(next.RequestId).Generation != oldLease.Generation,
            "the same slot must be exercised by a new lease with the same request ID");
        using var nextHolder = (await controller.AcquireAsync(context, 1, false, default, default)).Lease!;
        limiter.BeforeWaiterRegistrationForTests = nextHolder.Dispose;
        try
        {
            var grant = controller.AcquireAsync(context, 32, true, default, default, queuedPlainCall: next);
            Ensure(grant.IsCompletedSuccessfully && (await grant).HasBoundLogicalPermit,
                "a second publisher must settle inline while the old notification is outstanding");
        }
        finally { limiter.BeforeWaiterRegistrationForTests = null; }

        var spare = Volatile.Read(ref slot.Spare);
        Ensure(spare is not null && !ReferenceEquals(spare, late), "the new lease must fill its own empty slot");
        late.CancelFromDeferredCaller();
        var retired = (ResizableConcurrencyState.IReservedWaiter)late;
        Ensure(retired.State.Owner is null,
            "the late publisher must clear the old limiter even when the slot is occupied");
        Ensure(ReferenceEquals(Volatile.Read(ref slot.Spare), spare) &&
               next.Reason == ServerCallCancellationReason.None && controller.ActivePermits == 1 &&
               limiter.ActiveCount == 1 && limiter.WaitingCount == 0 && controller.QueuedBytes == 0,
            "a late return must not displace the new publisher or cancel the current permit");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task UnconsumedCanceledDecisionShouldReleaseTheLimiterAfterTheLastNotification(bool cancelFirst)
    {
        await using var controller = CreateDeferredWaitController();
        var limiter = controller.GlobalConcurrencyStateForTests!;
        var context = new AdmissionRequestContext(1, 2, RpcMethodKind.Unary, "conn-1", null, null, null);
        using var holder = (await controller.AcquireAsync(context, 1, false, default, default)).Lease!;
        using var call = RentPlainAdmissionCall(77);
        var slot = call.GetDeferredWaitSlot();
        var pending = controller.AcquireAsync(context, 16, true, default, default, queuedPlainCall: call);
        var notification = call.TakeDeferredAdmissionCancellationForTests();
        var waiter = (ResizableConcurrencyState.IReservedWaiter)notification;
        Ensure(call.TryCancel(ServerCallCancellationReason.RemoteCancel), "the caller must cancel");
        if (cancelFirst)
            notification.CancelFromDeferredCaller();
        holder.Dispose();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!pending.IsCompleted)
            await Task.Delay(1, timeout.Token);
        if (!cancelFirst)
        {
            Ensure(ReferenceEquals(waiter.State.Owner, limiter), "a late callback must still see its limiter");
            notification.CancelFromDeferredCaller();
        }

        Ensure(waiter.State.Owner is null && !ReferenceEquals(Volatile.Read(ref slot.Spare), notification),
            "an unread decision must not retain the limiter or recycle the pending result");
        try
        {
            _ = await pending;
            throw new Exception("the grant must not replace the cancellation");
        }
        catch (OperationCanceledException) { }
    }

    [Test]
    public async Task DeferredPublisherRetiresBeforeReissuingAnExhaustedToken()
    {
        await using var controller = CreateDeferredWaitController();
        var limiter = controller.GlobalConcurrencyStateForTests!;
        var context = new AdmissionRequestContext(1, 2, RpcMethodKind.Unary, "conn-1", null, null, null);
        using var holder = RentPlainAdmissionCall(72);
        using var follower = RentPlainAdmissionCall(73);
        var slot = IsolateDeferredWaitSlot(follower);
        limiter.BeforeWaiterRegistrationForTests = holder.ReleaseBoundLogicalAdmission;
        try
        {
            // The first receipt uses version zero. Force every real FIFO grant to
            // complete inline so both acknowledgements precede each slot check.
            await GrantAsync();
            var original = slot.Spare;
            Ensure(original is not null, "the first grant must populate the private slot");
            for (var token = 1; token < short.MaxValue; token++)
            {
                await GrantAsync();
                Ensure(ReferenceEquals(original, slot.Spare), "each safe token must reuse the same publisher");
            }
            await GrantAsync();
            Ensure(slot.Spare is null, "the last token must retire the source without wrapping it into the slot");
            await GrantAsync();
            Ensure(slot.Spare is not null && !ReferenceEquals(original, slot.Spare) &&
                   controller.ActivePermits == 0 && limiter.ActiveCount == 0 &&
                   controller.QueuedCalls == 0 && controller.QueuedBytes == 0,
                "the next request must start a fresh source with all prior charges settled");
        }
        finally { limiter.BeforeWaiterRegistrationForTests = null; }

        async ValueTask GrantAsync()
        {
            var held = await controller.AcquireAsync(context, 1, false, default, default, queuedPlainCall: holder);
            Ensure(held.HasBoundLogicalPermit, "the holder must own the only permit");
            var grant = controller.AcquireAsync(context, 16, true, default, default, queuedPlainCall: follower);
            Ensure(grant.IsCompletedSuccessfully && (await grant).HasBoundLogicalPermit,
                "the queued grant must settle before the next generation");
            follower.ReleaseBoundLogicalAdmission();
        }
    }

    private static ServerCallCancellationState.DeferredWaitSlot IsolateDeferredWaitSlot(
        ServerCallCancellationState call)
    {
        // A publisher from an older lease can still return to its original
        // slot after the call is rented. Clearing only Spare leaves that race open.
        typeof(ServerCallCancellationState).GetField("_waitSlot", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(call, null);
        return call.GetDeferredWaitSlot();
    }

    private static SharpLinkAdmissionController CreateDeferredWaitController()
    {
        var options = new SharpLinkAdmissionControlOptions
        {
            MaxQueuedCalls = 1,
            MaxQueuedBytes = 64,
            MaxQueueDelay = TimeSpan.FromSeconds(30)
        };
        options.Global.UseConcurrency(1);
        return SharpLinkAdmissionController.Create(options, []);
    }
}
