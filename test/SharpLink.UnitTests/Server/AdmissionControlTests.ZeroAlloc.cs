using System.Buffers;
using System.Diagnostics.Metrics;
using System.Reflection;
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
    [NotInParallel]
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
        var holderState = RentPlainAdmissionCall(10);
        var followerState = RentPlainAdmissionCall(11);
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

            Ensure(controller.GlobalConcurrencyStateForTests!.RetainedAdmissionWaitersForTests == 0,
                "a bound grant should not need a second lease receipt from the limiter");
            await VerifyBoundWaitRegistrationRacesAsync(controller, context);
            await VerifyNativeDeadlineOrderingAsync(controller, context);
            await VerifyClaimedCancellationRetirementAsync(controller, context);
            await VerifyNativeCallerCancellationAsync(controller, context);
            VerifyCanonicalAdmissionRejectionErrorRoundTrip();
        }
        finally
        {
            holderState?.Dispose();
            followerState?.Dispose();
        }
    }

    private static async Task VerifyBoundWaitRegistrationRacesAsync(
        SharpLinkAdmissionController controller, AdmissionRequestContext context)
    {
        var limiter = controller.GlobalConcurrencyStateForTests!;
        var failure = new InvalidOperationException("registration failed");
        foreach (var grantFirst in new[] { false, true })
        {
            using var holder = (await controller.AcquireAsync(context, 1, false, default, default)).Lease!;
            using var follower = RentPlainAdmissionCall(21);
            limiter.BeforeWaiterRegistrationForTests = () =>
            {
                if (grantFirst)
                    holder.Dispose();
                throw failure;
            };
            try
            {
                var pending = controller.AcquireAsync(context, 16, true, default, default, queuedPlainCall: follower);
                _ = await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                throw new Exception("the registration failure must reach the original waiter");
            }
            catch (InvalidOperationException exception) when (ReferenceEquals(exception, failure))
            {
                Ensure(controller.QueuedCalls == 0 && controller.QueuedBytes == 0 && limiter.WaitingCount == 0 &&
                       controller.ActivePermits == (grantFirst ? 0 : 1) && limiter.ActiveCount == controller.ActivePermits,
                    "a failed registration must retire its own queue charge and any grant that beat it");
            }
            finally { limiter.BeforeWaiterRegistrationForTests = null; }
        }

        await VerifyBoundWaitContextAsync(controller, context, limiter, reuseNode: true);
        await VerifyBoundWaitContextAsync(controller, context, limiter, reuseNode: false);
    }

    private static async Task VerifyBoundWaitContextAsync(
        SharpLinkAdmissionController controller, AdmissionRequestContext context,
        ResizableConcurrencyState limiter, bool reuseNode)
    {
        var ambient = new AsyncLocal<int>();
        var observed = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = static (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == "SharpLink" && instrument.Name == "sharplink.admission.queue.duration")
                meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((_, _, _, _) =>
        {
            if (ambient.Value == 0)
                return;
            Volatile.Write(ref observed, ambient.Value);
            ambient.Value = -1;
        });
        listener.Start();

        using var first = (await controller.AcquireAsync(context, 1, false, default, default)).Lease!;
        using var early = RentPlainAdmissionCall(22);
        using var caller = new CancellationTokenSource();
        var head = typeof(ResizableConcurrencyState).GetField(
            "_waiterHead", BindingFlags.Instance | BindingFlags.NonPublic)!;
        object? earlyNode = null;
        limiter.BeforeWaiterRegistrationForTests = () =>
        {
            earlyNode = head.GetValue(limiter);
            first.Dispose();
        };
        ambient.Value = 22;
        ValueTask<AdmissionDecision> grant;
        try { grant = controller.AcquireAsync(context, 16, true, default, caller.Token, queuedPlainCall: early); }
        finally { limiter.BeforeWaiterRegistrationForTests = null; }

        Ensure(grant.IsCompletedSuccessfully && (await grant).HasBoundLogicalPermit &&
               controller.QueuedCalls == 0 && controller.ActivePermits == 1,
            "a grant that beats registration may publish once the installer has retired");
        Ensure(Volatile.Read(ref observed) == 22 && ambient.Value == 22,
            "early grant metrics must not overwrite the dispatch context");
        using var next = RentPlainAdmissionCall(23);
        using var nextCaller = new CancellationTokenSource();
        ambient.Value = 23;
        var queued = controller.AcquireAsync(context, 32, true, default,
            reuseNode ? nextCaller.Token : default, queuedPlainCall: next);
        ambient.Value = 24;
        if (reuseNode)
            Ensure(earlyNode is not null && ReferenceEquals(earlyNode, head.GetValue(limiter)),
                "the second explicit token must be registered on the same recycled FIFO node");
        caller.Cancel();
        Ensure(!queued.IsCompleted && limiter.WaitingCount == 1 && controller.QueuedBytes == 32,
            "a late cancellation from the early grant must not detach the next waiter");

        early.ReleaseBoundLogicalAdmission();
        Ensure(SpinWait.SpinUntil(() => queued.IsCompleted, TimeSpan.FromSeconds(5)) &&
               controller.QueuedCalls == 0 && controller.QueuedBytes == 0 && controller.ActivePermits == 1,
            "the publisher must settle all queue accounting even with no registered consumer");
        Ensure((await queued).HasBoundLogicalPermit && limiter.ActiveCount == 1,
            "the unobserved decision must still deliver its bound permit once");
        Ensure(Volatile.Read(ref observed) == 23 && ambient.Value == 24,
            "delayed grant metrics must run in the queued context and leave the releaser alone");
    }

    private static ServerCallCancellationState RentPlainAdmissionCall(long id)
        => ServerCallCancellationState.Rent(id, default, TimeProvider.System, default, default,
            supportsCooperativeCancellation: false);

    private static void VerifyCanonicalAdmissionRejectionErrorRoundTrip()
    {
        var cases = new (string ExhaustionReason, string Scope, string Reason, ushort Detail)[]
        {
            (SharpLinkResourceExhaustion.AdmissionQueue, "queue", "queue_count", SharpLinkErrorDetails.ResourceExhausted.AdmissionQueue),
            (SharpLinkResourceExhaustion.AdmissionQueue, "queue", "queue_bytes", SharpLinkErrorDetails.ResourceExhausted.AdmissionQueue),
            (SharpLinkResourceExhaustion.AdmissionConcurrency, "global", "concurrency", SharpLinkErrorDetails.ResourceExhausted.AdmissionConcurrency),
            (SharpLinkResourceExhaustion.AdmissionRate, "global", "rate", SharpLinkErrorDetails.ResourceExhausted.AdmissionRate),
            (SharpLinkResourceExhaustion.AdmissionPartitionCapacity, "partition", "partition_capacity", SharpLinkErrorDetails.ResourceExhausted.AdmissionPartitionCapacity),
            (SharpLinkResourceExhaustion.ServerPreAdmissionStreamBytes, "server", "pre_admission_stream_bytes", SharpLinkErrorDetails.ResourceExhausted.ServerPreAdmissionStreamBytes),
        };

        var writer = new ArrayBufferWriter<byte>(256);
        foreach (var entry in cases)
        {
            var expected = $"Server admission rejected the call ({entry.ExhaustionReason}; {entry.Scope}/{entry.Reason}).";
            var formatted = SharpLinkResourceExhaustion.FormatAdmissionRejectionMessage(
                entry.ExhaustionReason, entry.Scope, entry.Reason);
            Ensure(formatted == expected, $"formatted message mismatch: {formatted}");

            writer.Clear();
            ProtocolV2PayloadCodec.WriteError(
                writer, SharpLinkErrorCode.ResourceExhausted, entry.Detail, formatted, 4096, out var truncated);
            Ensure(!truncated, "canonical admission message must not truncate");
            var decoded = ProtocolV2PayloadCodec.ReadError(
                new ReadOnlySequence<byte>(writer.WrittenMemory), ProtocolV2FrameFlags.Error, 4096);
            Ensure(decoded.Code == SharpLinkErrorCode.ResourceExhausted &&
                   decoded.DetailCode == entry.Detail &&
                   ReferenceEquals(decoded.Message, formatted),
                $"canonical admission error should reuse static string instance for {entry.Scope}/{entry.Reason}");
        }

        writer.Clear();
        ProtocolV2PayloadCodec.WriteError(
            writer, SharpLinkErrorCode.ResourceExhausted, SharpLinkErrorDetails.ResourceExhausted.AdmissionQueue,
            "Custom non-canonical admission rejection", 4096, out _);
        var custom = ProtocolV2PayloadCodec.ReadError(
            new ReadOnlySequence<byte>(writer.WrittenMemory), ProtocolV2FrameFlags.Error, 4096);
        Ensure(custom.Message == "Custom non-canonical admission rejection",
            "non-canonical ResourceExhausted messages must decode verbatim");

        // Invalid UTF-8 under a known detail code must still fail strict UTF-8 validation.
        var badUtf8 = new byte[]
        {
            (byte)SharpLinkErrorCode.ResourceExhausted, 0,
            (byte)SharpLinkErrorDetails.ResourceExhausted.AdmissionQueue, 0,
            2, 0xFF, 0xFE
        };
        var rejectedInvalidUtf8 = false;
        try
        {
            _ = ProtocolV2PayloadCodec.ReadError(
                new ReadOnlySequence<byte>(badUtf8), ProtocolV2FrameFlags.Error, 4096);
        }
        catch (SharpLinkException ex) when (ex.Code == SharpLinkErrorCode.ProtocolViolation)
        {
            rejectedInvalidUtf8 = true;
        }
        Ensure(rejectedInvalidUtf8, "invalid UTF-8 error payload must still throw ProtocolViolation");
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
        using var rejected = RentPlainAdmissionCall(2);
        var rejection = await controller.AcquireAsync(context, 17, true, default, default,
            queuedPlainCall: rejected, deferredInvocation: rejected);
        Ensure(rejection.Reason == "queue_bytes" && !rejected.InvocationToken.CanBeCanceled &&
               controller.QueuedCalls == 0 && controller.QueuedBytes == 0,
            "a queue budget rejection must not allocate a private invocation source");

        using var canceled = RentPlainAdmissionCall(3);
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
        var holderState = RentPlainAdmissionCall(20);
        using var canceledFollower = RentPlainAdmissionCall(21);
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
            catch (TaskCanceledException exception)
            {
                sawCanceled = exception.CancellationToken.IsCancellationRequested;
            }

            Ensure(sawCanceled, "deferred caller cancellation must surface with the canceled wait token");
            Ensure(controller.QueuedCalls == 0 && controller.QueuedBytes == 0 && controller.ActivePermits == 1,
                "canceling the queued follower must release queue charges while keeping the holder active");

            using var expired = RentPlainAdmissionCall(22);
            var deadline = RpcDeadline.Create(TimeSpan.Zero, TimeProvider.System);
            var timeout = await controller.AcquireAsync(context, 16, true, deadline, default, queuedPlainCall: expired);
            Ensure(timeout == AdmissionDecision.Reject("deadline", SharpLinkErrorCode.DeadlineExceeded) &&
                   controller.QueuedCalls == 0 && controller.QueuedBytes == 0 && controller.ActivePermits == 1,
                "an expired native waiter must return its deadline decision after releasing the queue");

            using var draining = RentPlainAdmissionCall(23);
            var pending = controller.AcquireAsync(context, 16, true, default, default, queuedPlainCall: draining);
            Ensure(!pending.IsCompleted && controller.QueuedCalls == 1, "drain must reach a pending native waiter");
            controller.StopAccepting();
            var rejection = await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(rejection == AdmissionDecision.Reject("draining", SharpLinkErrorCode.Unavailable) &&
                   controller.QueuedCalls == 0 && controller.QueuedBytes == 0 && controller.ActivePermits == 1 &&
                   controller.GlobalConcurrencyStateForTests!.WaitingCount == 0,
                "drain must map cancellation without stealing the active permit or leaving a queued node");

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
