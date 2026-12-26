using System.Threading;
using SharpLink.Abstractions;
using SharpLink.Runtime;
using SharpLink.Server;

namespace SharpLink.UnitTests.Server;

public sealed partial class AdmissionControlTests
{
    [Test]
    public async Task SystemAdmissionQueueCancellationReusesUncanceledInstancesAndDisposesCanceledOnes()
    {
        await using var kernel = new AdmissionStateKernel(TimeProvider.System);
        using var callState = ServerCallCancellationState.Rent(
            requestId: 1,
            deadline: default,
            timeProvider: TimeProvider.System,
            connectionClosedToken: CancellationToken.None,
            serverStoppingToken: CancellationToken.None,
            supportsCooperativeCancellation: false);

        var first = kernel.RentQueueCancellation();
        first.Arm(TimeSpan.FromSeconds(5), CancellationToken.None, kernel.DrainingToken, callState);
        Ensure(!first.IsCancellationRequested, "fresh queue cancellation should stay active while armed");
        first.Release(kernel);

        var second = kernel.RentQueueCancellation();
        Ensure(ReferenceEquals(first, second), "uncanceled queue cancellation should return to the kernel pool");
        second.Arm(TimeSpan.FromSeconds(5), CancellationToken.None, kernel.DrainingToken, callState);

        Ensure(callState.TryCancel(ServerCallCancellationReason.RemoteCancel), "call cancellation should claim terminal state");
        Ensure(second.IsCancellationRequested && second.IsDeferredCallerCanceled,
            "canceling the deferred call state must cancel the armed queue wait");
        second.Release(kernel);

        var third = kernel.RentQueueCancellation();
        Ensure(!ReferenceEquals(second, third), "canceled queue cancellation must dispose instead of returning to the pool");
        third.Release(kernel);
    }

    [Test]
    public async Task SingleSlotConcurrencyAdmissionBindsDirectlyToCallStateOnImmediateAndQueuedPaths()
    {
        var options = new SharpLinkAdmissionControlOptions
        {
            MaxQueuedCalls = 2,
            MaxQueuedBytes = 1024,
            MaxQueueDelay = TimeSpan.FromSeconds(5)
        };
        options.Global.UseConcurrency(1);
        await using var controller = SharpLinkAdmissionController.Create(options, []);

        var context = new AdmissionRequestContext(1, 2, RpcMethodKind.Unary, "conn-1", null, null, null);
        var holderState = ServerCallCancellationState.Rent(
            requestId: 10,
            deadline: default,
            timeProvider: TimeProvider.System,
            connectionClosedToken: CancellationToken.None,
            serverStoppingToken: CancellationToken.None,
            supportsCooperativeCancellation: false);
        var followerState = ServerCallCancellationState.Rent(
            requestId: 11,
            deadline: default,
            timeProvider: TimeProvider.System,
            connectionClosedToken: CancellationToken.None,
            serverStoppingToken: CancellationToken.None,
            supportsCooperativeCancellation: false);
        try
        {
            var holderDecision = await controller.AcquireAsync(
                context, retainedBytes: 16, allowQueue: true, deadline: default,
                cancellationToken: holderState.InvocationToken, queuedPlainCall: holderState);
            Ensure(holderDecision.IsAcquired && holderDecision.HasBoundLogicalPermit && holderDecision.Lease is null,
                "immediate single-slot concurrency admission should bind directly without allocating AdmissionLease");
            Ensure(controller.ActivePermits == 1 && controller.GlobalConcurrencyStateForTests!.ActiveCount == 1,
                "immediate bound permit must own both logical and physical concurrency permits");

            var followerTask = controller.AcquireAsync(
                context, retainedBytes: 16, allowQueue: true, deadline: default,
                cancellationToken: followerState.InvocationToken, queuedPlainCall: followerState);
            Ensure(!followerTask.IsCompleted && controller.QueuedCalls == 1 && controller.QueuedBytes == 16,
                "follower must enter the native concurrency queue");

            var holderToDispose = holderState;
            holderState = null;
            holderToDispose.Dispose();
            var followerDecision = await followerTask;
            Ensure(followerDecision.IsAcquired && followerDecision.HasBoundLogicalPermit && followerDecision.Lease is null,
                "queued single-slot concurrency admission should bind directly without allocating AdmissionLease");
            Ensure(controller.ActivePermits == 1 && controller.QueuedCalls == 0 && controller.QueuedBytes == 0,
                "queued bound permit must take over the single concurrency permit and drain queue accounting");

            var followerToDispose = followerState;
            followerState = null;
            followerToDispose.Dispose();
            Ensure(controller.ActivePermits == 0 && controller.GlobalConcurrencyStateForTests!.ActiveCount == 0,
                "disposing the bound call state must release both logical and physical concurrency permits");
        }
        finally
        {
            holderState?.Dispose();
            followerState?.Dispose();
        }
    }

    [Test]
    public async Task NativeAdmissionDefersTokenUntilQueueReservationAndPreservesPriorCancellation()
    {
        var options = new SharpLinkAdmissionControlOptions
        {
            MaxQueuedCalls = 1,
            MaxQueuedBytes = 16,
            MaxQueueDelay = TimeSpan.FromSeconds(5)
        };
        options.Global.UseConcurrency(1);
        await using var controller = SharpLinkAdmissionController.Create(options, []);
        var context = new AdmissionRequestContext(1, 2, RpcMethodKind.Unary, "conn-1", null, null);
        var holder = await controller.AcquireAsync(context, 16, false, default, default);
        using var lease = holder.Lease!;
        using var rejected = RentCall(2);
        var rejection = await controller.AcquireAsync(context, 17, true, default, default,
            queuedPlainCall: rejected, deferredInvocation: rejected);
        Ensure(rejection.Reason == "queue_bytes" && !rejected.InvocationToken.CanBeCanceled &&
               controller.QueuedCalls == 0 && controller.QueuedBytes == 0,
            "a queue budget rejection must not allocate a private invocation source");

        using var canceled = RentCall(3);
        Ensure(canceled.TryCancel(ServerCallCancellationReason.ModuleDraining),
            "module drain can win before the queue reservation");
        var sawCancellation = false;
        try
        {
            _ = await controller.AcquireAsync(context, 16, true, default, default,
                queuedPlainCall: canceled, deferredInvocation: canceled);
        }
        catch (OperationCanceledException)
        {
            sawCancellation = true;
        }

        Ensure(sawCancellation && canceled.InvocationToken.IsCancellationRequested &&
               canceled.Reason == ServerCallCancellationReason.ModuleDraining &&
               controller.QueuedCalls == 0 && controller.QueuedBytes == 0 && controller.ActivePermits == 1,
            "the deferred token must reflect the original winner and unwind the native wait");

        static ServerCallCancellationState RentCall(long id)
            => ServerCallCancellationState.Rent(id, default, TimeProvider.System, default, default,
                supportsCooperativeCancellation: false);
    }

    [Test]
    public async Task DeferredPlainUnaryQueueCancellationPropagatesRemoteCancelWithoutInvocationToken()
    {
        var options = new SharpLinkAdmissionControlOptions
        {
            MaxQueuedCalls = 2,
            MaxQueuedBytes = 1024,
            MaxQueueDelay = TimeSpan.FromSeconds(5)
        };
        options.Global.UseConcurrency(1);
        await using var controller = SharpLinkAdmissionController.Create(options, []);

        var context = new AdmissionRequestContext(1, 2, RpcMethodKind.Unary, "conn-1", null, null, null);
        var holderState = ServerCallCancellationState.Rent(
            requestId: 20,
            deadline: default,
            timeProvider: TimeProvider.System,
            connectionClosedToken: CancellationToken.None,
            serverStoppingToken: CancellationToken.None,
            supportsCooperativeCancellation: false);
        using var canceledFollower = ServerCallCancellationState.Rent(
            requestId: 21,
            deadline: default,
            timeProvider: TimeProvider.System,
            connectionClosedToken: CancellationToken.None,
            serverStoppingToken: CancellationToken.None,
            supportsCooperativeCancellation: false);
        try
        {
            var holder = await controller.AcquireAsync(
                context, retainedBytes: 16, allowQueue: true, deadline: default,
                cancellationToken: holderState.InvocationToken, queuedPlainCall: holderState);
            Ensure(holder.IsAcquired && holder.HasBoundLogicalPermit, "holder should acquire immediately");

            var followerTask = controller.AcquireAsync(
                context, retainedBytes: 16, allowQueue: true, deadline: default,
                cancellationToken: canceledFollower.InvocationToken, queuedPlainCall: canceledFollower);
            Ensure(!followerTask.IsCompleted && !canceledFollower.InvocationToken.CanBeCanceled,
                "plain unary queued call should not allocate an invocation CancellationTokenSource");

            Ensure(canceledFollower.TryCancel(ServerCallCancellationReason.RemoteCancel),
                "remote cancel should transition the queued call state");

            var sawCanceled = false;
            try
            {
                _ = await followerTask;
            }
            catch (OperationCanceledException)
            {
                sawCanceled = true;
            }

            Ensure(sawCanceled, "deferred caller cancellation must surface as OperationCanceledException");
            Ensure(controller.QueuedCalls == 0 && controller.QueuedBytes == 0 && controller.ActivePermits == 1,
                "canceling the queued follower must release queue charges while keeping the holder active");

            var holderToDispose = holderState;
            holderState = null;
            holderToDispose.Dispose();
            Ensure(controller.ActivePermits == 0 && controller.GlobalConcurrencyStateForTests!.ActiveCount == 0,
                "disposing the holder must drain all permits");
        }
        finally
        {
            holderState?.Dispose();
        }
    }
}
