using System.IO.Pipelines;
using System.Reflection;
using SharpLink.Client;

namespace SharpLink.UnitTests.Client;

public partial class ClientStreamProducerDeadlineTests
{
    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task CancellationJoinsTheCurrentDeliveryCredit(bool duplex, bool overflow)
    {
        var timeout = TimeSpan.FromSeconds(10);
        await using var owner = ClientBuilderTestHelper.Build(new TestClientTransportFactory());
        var context = (SharpLinkRuntimeContext)owner.RuntimeContext;
        var input = new Pipe();
        var output = new Pipe();
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "delivery-credit", input.Reader, output.Writer,
            RpcSessionTestFixture.ClientOptions(context), completeHandshake: false);
        RpcSessionTestFixture.CompleteHandshake(session,
            ProtocolV2Capabilities.FlowControl | ProtocolV2Capabilities.CancellationReason,
            streamReceiveWindowBytes: 32768, connectionReceiveWindowBytes: 32768);
        using var lifetime = new CancellationTokenSource();
        await using var connection = new ClientConnection(owner, session, lifetime, 8, context);
        using var caller = new CancellationTokenSource();
        var table = connection.PendingCalls;
        var dispatcher = PooledAsyncStreamDispatcher<int>.Rent(default, Int32Codec.Instance);
        var generation = dispatcher.CapturePhysicalLeaseGeneration();
        var kind = duplex ? PendingCallKind.DuplexStreaming : PendingCallKind.ServerStreaming;
        var id = table.RegisterStream(kind, dispatcher, default, caller.Token);
        dispatcher.SetConsumerAbandonedCallback(connection.ConsumerAbandonedCallback, id);
        session.StreamManager.Register(id, 0, dispatcher);
        var reader = dispatcher.GetAsyncEnumerator();
        var payload = new ReadOnlySequence<byte>(new byte[sizeof(int)]);
        using var dispatched = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool>? move = null;
        Task? close = null;
        Task? cancel = null;
        try
        {
            PublishFixtureRequest(session, table, id, default, TimeProvider.System);
            const int limit = 4096;
            if (overflow)
            {
                for (var i = 0; i <= limit; i++)
                    await session.StreamManager.DispatchChunkAsync(id, 0, payload);
                for (var i = 1; i < limit; i++)
                    Ensure(await reader.MoveNextAsync(), "the admitted buffer must survive overflow");
            }

            // Pause after dequeue, before the session records the last four bytes.
            // Ordinary disposal reenters on the suspended read's own continuation.
            var credit = (Action<long, ushort, int>)dispatcher.GetType()
                .GetField("_bytesConsumed", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(dispatcher)!;
            dispatcher.SetBytesConsumedCallback((request, stream, bytes) =>
            {
                if (!overflow)
                {
                    if (!dispatched.Wait(timeout))
                        throw new TimeoutException("the dispatch lease was not released");
                    close = reader.DisposeAsync().AsTask();
                }
                entered.TrySetResult();
                if (!release.Wait(timeout))
                    throw new TimeoutException("delivery credit was not resumed");
                credit(request, stream, bytes);
            }, id, 0);

            if (overflow)
                move = LongRunningTestWorker.RunAsync(() => reader.MoveNextAsync().AsTask());
            else
            {
                move = reader.MoveNextAsync().AsTask();
                Ensure(!move.IsCompleted, "the initial read must suspend");
                await session.StreamManager.DispatchChunkAsync(id, 0, payload);
                dispatched.Set();
            }
            await entered.Task.WaitAsync(timeout);
            if (overflow)
            {
                cancel = LongRunningTestWorker.Run(caller.Cancel);
                await cancel.WaitAsync(timeout);
            }
            else
                Ensure(close is { IsCompleted: false }, "reentrant disposal must join the current delivery");

            long returned = 0;
            var before = await FlushAndReadDisposalFramesAsync(session, output, onCredit: bytes => returned += bytes);
            Ensure(!before.Exists(frame => frame.Type == ProtocolV2FrameType.Cancel),
                "Cancel cannot overtake a delivery that already owns its credit callback");
            release.Set();
            Ensure(await move.WaitAsync(timeout), "the current delivery must finish");
            if (close is not null)
                await close.WaitAsync(timeout);
            await SharpLinkClientLifecycleSharedSupport.WaitUntilAsync(
                () => connection.ActiveCallCount == 0, timeout: timeout);
            if (overflow)
            {
                var failure = await CaptureDisposalFailureAsync(reader.MoveNextAsync().AsTask());
                Ensure(failure is SharpLinkException { Code: SharpLinkErrorCode.ResourceExhausted },
                    "the original receive terminal must survive cancellation");
                await reader.DisposeAsync();
            }
            var reason = overflow ? ProtocolV2CancelReason.UserCancellation : ProtocolV2CancelReason.ConsumerAbandoned;
            var after = await FlushAndReadDisposalFramesAsync(session, output, reason, bytes => returned += bytes);
            Ensure(after.Count == 2 && after[0].Type == ProtocolV2FrameType.WindowUpdate &&
                after[1].Type == ProtocolV2FrameType.Cancel &&
                after.TrueForAll(frame => frame.RequestId == unchecked((ulong)id)) &&
                returned == (overflow ? limit + 1 : 1) * sizeof(int),
                "the final delivery must return all credit exactly once before a single Cancel");
        }
        finally
        {
            dispatched.Set();
            release.Set();
            if (move is not null)
                await LongRunningTestWorker.JoinAsync(move, timeout);
            if (close is not null)
                await LongRunningTestWorker.JoinAsync(close, timeout);
            if (cancel is not null)
                await LongRunningTestWorker.JoinAsync(cancel, timeout);
            table.TryComplete(id, PendingCallCompletionReason.ConsumerAbandoned);
            await dispatcher.DisposeCapturedLeaseAsync(generation);
            await output.Reader.CompleteAsync();
            await input.Writer.CompleteAsync();
        }
    }
}
