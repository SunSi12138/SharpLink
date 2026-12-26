using System.IO.Pipelines;
using SharpLink.Server;

namespace SharpLink.UnitTests.Server;

public partial class SharpLinkServerInvocationTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AdmissionDefersInvocationTokensAndConsumesQueuedResultsOnce(bool oneWay)
    {
        var output = new Pipe();
        var stub = new AdmissionProbeStub(oneWay);
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024);
        var calls = harness.Connection.CallCancellations;
        var flags = ProtocolV2FrameFlags.Cancellable;
        if (oneWay)
            flags |= ProtocolV2FrameFlags.OneWay;

        var selections = 0;
        var deferred = 0;
        harness.Server.EnableAdmissionControl(options =>
        {
            options.QueueOneWayCalls = true;
            options.MaxQueuedCalls = 1;
            options.MaxQueuedBytes = 1024;
            options.MaxQueueDelay = TimeSpan.FromSeconds(10);
            options.UsePartition(_ =>
            {
                // Selection runs synchronously after call tracking, before any grant or wait.
                if (calls.TryGetValue(++selections, out var state) && !state.InvocationToken.CanBeCanceled)
                    deferred++;
                return "same-partition";
            }, partition => partition.UseConcurrency(1));
        });
        var program = harness.Server.CurrentAdmissionProgramForTests!;
        var controller = program.Controller;
        var timeout = TimeSpan.FromSeconds(5);
        var holder = harness.Dispatch(1, flags).AsTask();
        Task follower;
        CancellationToken followerToken;
        try
        {
            Ensure(!holder.IsCompleted && calls.TryGetValue(1, out var active) &&
                   active.InvocationToken.CanBeCanceled && active.InvocationToken == stub.FirstToken,
                "the immediate grant must supply a fresh token to its handler");
            var canceled = harness.Dispatch(2, flags).AsTask();
            Ensure(calls.TryGetValue(2, out var waiting), "the waiting request must stay tracked");
            var canceledToken = waiting.InvocationToken;
            Ensure(!canceled.IsCompleted && canceledToken.CanBeCanceled && controller.QueuedCalls == 1,
                "the actual wait must be cancellable before a handler can run");
            await harness.Dispatch(3, flags).AsTask().WaitAsync(timeout);
            Ensure(selections == 3 && deferred == 3 && !calls.TryGetValue(3, out _) &&
                   controller.QueuedCalls == 1 && controller.ActivePermits == 1 && stub.Invocations == 1,
                "queue-full rejection must leave the holder and waiter intact");
            var cancelLease = waiting.CaptureLease(2);
            Ensure(cancelLease.TryAcquire(), "the cancellation frame must pin this generation");
            try { Ensure(cancelLease.State.TryCancel(ServerCallCancellationReason.RemoteCancel), "queued cancel must win"); }
            finally { cancelLease.ReleaseUse(); }
            await canceled.WaitAsync(timeout);
            Ensure(canceledToken.IsCancellationRequested && !stub.FirstToken.IsCancellationRequested &&
                   controller.QueuedCalls == 0 && controller.QueuedBytes == 0 && !calls.TryGetValue(2, out _),
                "canceling the waiter must release only its queue charge and call state");

            follower = harness.Dispatch(4, flags).AsTask();
            Ensure(calls.TryGetValue(4, out var queued), "the next waiter must own its call state");
            followerToken = queued.InvocationToken;
            Ensure(!follower.IsCompleted && followerToken.CanBeCanceled && followerToken != canceledToken &&
                   followerToken != stub.FirstToken && !followerToken.IsCancellationRequested,
                "a new wait must never reuse an earlier invocation source");
        }
        finally
        {
            stub.Holder.Complete();
        }

        await Task.WhenAll(holder, follower).WaitAsync(timeout);
        Ensure(stub.Invocations == 2 && stub.SecondToken == followerToken &&
               stub.Holder.Consumptions == 1 && stub.Follower.Consumptions == 1,
            "both the suspended and already-completed handler results must be consumed once");
        Ensure(controller.ActivePermits == 0 && controller.QueuedCalls == 0 && controller.QueuedBytes == 0 &&
               program.ActiveUses == 0 && harness.GlobalActiveCalls == 0 && harness.Connection.ActiveCalls == 0 &&
               harness.Connection.PreparedBindings.Snapshot().Users == 0,
            "all dispatch, binding, program and admission owners must be released");
        await harness.Session.FlushSendQueueAsync().AsTask().WaitAsync(timeout);
        await output.Reader.CompleteAsync();
    }

    [Test]
    public void QueueBudgetRejectionsReuseExactWireMessages()
    {
        foreach (var reason in new[] { "queue_count", "queue_bytes" })
        {
            var message = SharpLinkServer.GetAdmissionRejectionMessage("admission_queue", "queue", reason);
            Ensure(message == $"Server admission rejected the call (admission_queue; queue/{reason})." &&
                   ReferenceEquals(message, SharpLinkServer.GetAdmissionRejectionMessage("admission_queue", "queue", reason)),
                "queue budget errors must reuse their exact wire message");
        }
        Ensure(SharpLinkServer.GetAdmissionRejectionMessage("admission_concurrency", "method", "concurrency") ==
               "Server admission rejected the call (admission_concurrency; method/concurrency).",
            "limiter rejections must retain the original scope and reason");
    }

    private sealed class AdmissionProbeStub(bool oneWay) : IRpcStub
    {
        public long InterfaceHash => 802;
        internal int Invocations { get; private set; }
        internal CancellationToken FirstToken { get; private set; }
        internal CancellationToken SecondToken { get; private set; }
        internal PayloadCompletionSource Holder { get; } = new();
        internal PayloadCompletionSource Follower { get; } = new();

        public bool TryPrepareMethod(long methodId, out RpcGeneratedPreparedMethod method)
        {
            method = methodId == 1
                ? new(new RpcMethodDescriptor(InterfaceHash, methodId,
                    oneWay ? RpcMethodKind.OneWay : RpcMethodKind.Unary, false, false, false, null)
                { SupportsCancellation = true }, Execute)
                : default;
            return methodId == 1;
        }

        private ValueTask Execute(object service, IRpcGeneratedServerBridge bridge, in RpcMethodDescriptor method,
            long requestId, ReadOnlySequence<byte> args, IBufferWriter<byte>? output,
            CancellationToken cancellationToken, in RpcGeneratedEntryDeadline entryDeadline)
        {
            if (++Invocations == 1)
            {
                FirstToken = cancellationToken;
                return Holder.Task;
            }
            SecondToken = cancellationToken;
            Follower.Complete();
            return Follower.Task;
        }
    }
}
