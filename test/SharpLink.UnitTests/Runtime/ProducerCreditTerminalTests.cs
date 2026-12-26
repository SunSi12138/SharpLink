namespace SharpLink.UnitTests.Runtime;

public sealed class ProducerCreditTerminalTests
{
    [Test]
    public async Task ProducerCancellationAndAbortMustSettleExactlyOnce()
    {
        foreach (var useSlot in new[] { false, true })
        {
            var flow = new StreamFlowController(8, 8, maxFramePayloadBytes: 8 + sizeof(ushort));
            await flow.AcquireSendCreditAsync(1, 1, 8, default);
            using var cancellation = new CancellationTokenSource();
            var wait = flow.TryAcquireSendCreditAsync(1, 1, 8, cancellation.Token, useSlot);
            Check(!wait.IsCompleted, "credit must be exhausted");
            var abort = new InvalidOperationException("remote abort");
            var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancel = Task.Run(async () => { await go.Task; cancellation.Cancel(); });
            var stop = Task.Run(async () => { await go.Task; flow.AbortSendStreams(1, abort); });
            go.SetResult();
            await Task.WhenAll(cancel, stop).WaitAsync(TimeSpan.FromSeconds(5));
            try
            {
                Check(!await wait.AsTask().WaitAsync(TimeSpan.FromSeconds(5)),
                    "the cancellation winner must report no reservation");
            }
            catch (Exception failure) when (ReferenceEquals(failure, abort)) { }
            flow.CompleteSendStream(1, 1);
            Check(flow.PendingSendCreditWaiterCount == 0 && flow.SendConnectionCredit == 8 &&
                flow.RetainedSendStreamCount == 0, "the original debit must be refunded exactly once");
        }
    }

    [Test]
    public async Task ProducerWaiterKeepsTheWinningGrantOrFailureAcrossLateCancellation()
    {
        foreach (var useSlot in new[] { false, true })
        {
            var flow = new StreamFlowController(8, 8, maxFramePayloadBytes: 8 + sizeof(ushort));
            await flow.AcquireSendCreditAsync(1, 1, 8, default);
            using var first = new CancellationTokenSource();
            var granted = flow.TryAcquireSendCreditAsync(1, 1, 8, first.Token, useSlot);
            flow.ReturnUnsentCredit(1, 1, 8);
            first.Cancel();
            Check(await granted && flow.SendConnectionCredit == 0, "a grant still belongs to its caller");

            using var second = new CancellationTokenSource();
            var rejected = flow.TryAcquireSendCreditAsync(1, 1, 8, second.Token, useSlot);
            var error = new OperationCanceledException("remote producer failure");
            flow.AbortSendStreams(1, error);
            second.Cancel();
            Exception? observed = null;
            try { _ = await rejected; }
            catch (Exception failure) { observed = failure; }
            Check(ReferenceEquals(observed, error), "a remote cancellation is a fault, not a local early exit");
            flow.ReturnUnsentCredit(1, 1, 8);
            flow.CompleteSendStream(1, 1);
            Check(flow.SendConnectionCredit == 8 && flow.PendingSendCreditWaiterCount == 0,
                "returning an aborted grant must not create credit");
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
