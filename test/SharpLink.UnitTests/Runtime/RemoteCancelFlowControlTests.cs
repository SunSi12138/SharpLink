namespace SharpLink.UnitTests.Runtime;

public sealed class RemoteCancelFlowControlTests
{
    [Test]
    [Arguments((int)ProtocolV2CancelReason.Unspecified, (int)SharpLinkErrorCode.Cancelled,
        "Remote caller cancelled the RPC stream.")]
    [Arguments((int)ProtocolV2CancelReason.UserCancellation, (int)SharpLinkErrorCode.Cancelled,
        "Remote caller cancelled the RPC stream.")]
    [Arguments((int)ProtocolV2CancelReason.DeadlineExceeded, (int)SharpLinkErrorCode.DeadlineExceeded,
        "Remote RPC deadline exceeded.")]
    [Arguments((int)ProtocolV2CancelReason.ConsumerAbandoned, (int)SharpLinkErrorCode.Cancelled,
        "Remote consumer abandoned the RPC stream.")]
    [Arguments(byte.MaxValue, (int)SharpLinkErrorCode.Cancelled, "Remote caller cancelled the RPC stream.")]
    public async Task RemoteCancelSharesOneTerminalAndRefundsCreditInOrder(
        int reason, int expectedCode, string expectedMessage)
    {
        var controller = new StreamFlowController(4, 8, 16);
        try
        {
            Ensure(controller.TryAcquireSendCredit(1, 1, 4) && controller.TryAcquireSendCredit(1, 2, 4),
                "two output streams must have outstanding credit");
            var first = controller.AcquireSendCreditAsync(1, 1, 4, CancellationToken.None).AsTask();
            var second = controller.AcquireSendCreditAsync(1, 2, 4, CancellationToken.None).AsTask();
            var unrelated = controller.AcquireSendCreditAsync(2, 1, 4, CancellationToken.None).AsTask();
            Ensure(!first.IsCompleted && !second.IsCompleted && !unrelated.IsCompleted, "credit waiters must be pending");

            controller.AbortSendStreams(99, (ProtocolV2CancelReason)reason);
            Ensure(!first.IsCompleted && !second.IsCompleted && !unrelated.IsCompleted && controller.SendConnectionCredit == 0,
                "a cancellation for a request with no output must not affect other requests");

            controller.AbortSendStreams(1, (ProtocolV2CancelReason)reason);
            var failure = await ReceiveFault(first);
            Ensure(ReferenceEquals(failure, await ReceiveFault(second)), "both waits must observe the same terminal");
            Ensure(failure.Code == (SharpLinkErrorCode)expectedCode && failure.Message == expectedMessage,
                "the remote error code and message must flow to the waiter");
            await unrelated.WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(controller.SendConnectionCredit == 4, "the unrelated waiter should use exactly four refunded bytes");
            controller.ApplyWindowUpdate(1, 1, 4);
            controller.ReturnUnsentCredit(1, 2, 4);
            Ensure(controller.SendConnectionCredit == 4, "late credits from the cancelled call cannot refund twice");
        }
        finally
        {
            controller.Complete(new InvalidOperationException("test cleanup"));
        }
    }

    [Test]
    public async Task RemoteCancelAlsoRejectsAWaiterWhichDoesNotYetOwnASendState()
    {
        var controller = new StreamFlowController(4, 4, 16, maxConcurrentStreams: 1);
        try
        {
            Ensure(controller.TryAcquireSendCredit(1, 1, 4), "retained stream must own old credit");
            controller.CompleteSendStream(1, 1);
            var waiter = controller.AcquireSendCreditAsync(2, 1, 4, CancellationToken.None).AsTask();
            Ensure(!waiter.IsCompleted, "the second request must wait for a send-state slot");
            controller.AbortSendStreams(2, ProtocolV2CancelReason.ConsumerAbandoned);
            Ensure((await ReceiveFault(waiter)).Message == "Remote consumer abandoned the RPC stream.",
                "the waiter alone must receive the mapped terminal");
            controller.ApplyWindowUpdate(1, 1, 4);
            Ensure(controller.TryAcquireSendCredit(3, 1, 4), "aborting the unadmitted request must release its waiter slot");
        }
        finally
        {
            controller.Complete(new InvalidOperationException("test cleanup"));
        }
    }

    [Test]
    public void CancelBeforeFirstUnsizedOutputRejectsTheCreditProbe()
    {
        var controller = new StreamFlowController(4, 4, 16);
        var stop = new OutputStop { IsStopped = true };
        controller.AbortSendStreams(2, ProtocolV2CancelReason.ConsumerAbandoned);
        try
        {
            controller.TryAcquireSendCredit(2, 0, 4, stop);
            throw new InvalidOperationException("The stopped stream probed for new credit.");
        }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.Cancelled) { }
        Ensure(controller.RetainedSendStreamCount == 0 && controller.SendConnectionCredit == 4,
            "the probe cannot leave an unreturnable debit");
    }

    [Test]
    public async Task CancelBetweenProbeAndWaitDoesNotInstallAnOrphanedWaiter()
    {
        var controller = new StreamFlowController(4, 4, 16, maxConcurrentStreams: 1);
        Ensure(controller.TryAcquireSendCredit(1, 0, 4), "reserve the only stream slot");
        controller.CompleteSendStream(1, 0);
        var stop = new OutputStop();
        var registration = new CancelOnLookup(controller, stop);
        try
        {
            await controller.AcquireSendCreditAsync(2, 0, 4, CancellationToken.None, false, registration, stop)
                .AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            throw new InvalidOperationException("The cancelled output acquired credit.");
        }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.Cancelled) { }
        Ensure(stop.IsStopped && controller.PendingSendCreditWaiterCount == 0,
            "the retry must see the cancellation that swept the queue");
        controller.ApplyWindowUpdate(1, 0, 4);
        Ensure(controller.RetainedSendStreamCount == 0 && controller.SendConnectionCredit == 4,
            "the other stream must still recover its credit");
    }

    [Test]
    public async Task RemoteCancelCoversExistingAndLateSerializedBudgetWaiters()
    {
        var budget = new PreCreditSerializedBudget(4, 5);
        await budget.AcquireAsync(1, 0, 4, CancellationToken.None);
        var stop = new OutputStop();
        var first = budget.AcquireAsync(2, 0, 4, CancellationToken.None, stop).AsTask();
        var other = budget.AcquireAsync(3, 0, 4, CancellationToken.None).AsTask();
        var second = budget.AcquireAsync(2, 1, 4, CancellationToken.None, stop).AsTask();
        Ensure(budget.WaiterCount == 3, "the occupied budget must force contention");
        stop.IsStopped = true;
        budget.AbortRequest(2, ProtocolV2CancelReason.DeadlineExceeded);
        var late = budget.AcquireAsync(2, 2, 4, CancellationToken.None, stop).AsTask();
        Ensure((await ReceiveFault(first)).Code == SharpLinkErrorCode.DeadlineExceeded &&
               (await ReceiveFault(second)).Code == SharpLinkErrorCode.DeadlineExceeded &&
               (await ReceiveFault(late)).Code == SharpLinkErrorCode.Cancelled,
            "the cancelled request must not wait for a token callback");
        Ensure(!other.IsCompleted && budget.WaiterCount == 1, "another request owns the remaining waiter");
        budget.Release(4);
        await other.WaitAsync(TimeSpan.FromSeconds(5));
        budget.Release(4);
        Ensure(budget.ReservedBytes == 0 && budget.WaiterCount == 0, "all byte charges must retire");
    }

    private sealed class OutputStop : IGeneratedOutputStop
    {
        public bool IsStopped { get; set; }
    }

    private sealed class CancelOnLookup(StreamFlowController controller, OutputStop stop) : IGeneratedOutputCreditRegistration
    {
        public bool IsStaticRegistration
        {
            get
            {
                stop.IsStopped = true;
                controller.AbortSendStreams(2, ProtocolV2CancelReason.ConsumerAbandoned);
                return true;
            }
        }
    }

    private static async Task<SharpLinkException> ReceiveFault(Task waiter)
    {
        try { await waiter.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (SharpLinkException exception) { return exception; }
        throw new InvalidOperationException("Expected a remote abort error.");
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
