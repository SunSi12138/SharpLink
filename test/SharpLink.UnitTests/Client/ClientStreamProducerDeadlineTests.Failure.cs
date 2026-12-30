using System.IO.Pipelines;
using SharpLink.Client;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Client;

public partial class ClientStreamProducerDeadlineTests
{
    [Test]
    [Arguments("ordinary")]
    [Arguments("callback")]
    [Arguments("oversized")]
    [Arguments("reentrant")]
    public async Task PublishedProducerFailureOrdersOneCancelAfterTheInputError(string scenario)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = guard.Token;
        var oversized = scenario == "oversized";
        await using var owner = ClientBuilderTestHelper.Build(new TestClientTransportFactory(),
            builder => builder.UseRuntime(static options => options.FlowControl.MaxSendQueueBytes = 64 * 1024));
        var runtime = (SharpLinkRuntimeContext)owner.RuntimeContext;
        var input = new Pipe();
        var output = new Pipe();
        var gate = new BackpressuredSendOwnershipTests.GatePipeWriter(output.Writer);
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "ordered-producer-failure", input.Reader, gate,
            RpcSessionTestFixture.ClientOptions(runtime), completeHandshake: false);
        RpcSessionTestFixture.CompleteHandshake(session, ProtocolV2Capabilities.CancellationReason);
        using var lifetime = new CancellationTokenSource();
        await using var connection = new ClientConnection(owner, session, lifetime, 8, runtime);
        var table = connection.PendingCalls;
        var codec = runtime.Codecs.GetCodec<int>();
        var operation = table.Rent(codec, PendingCallKind.ClientStreaming, default, CancellationToken.None,
            out var id, hasResponsePayload: true, responseNullable: false);
        var outcome = operation.AsValueTask().AsTask();
        var admission = table.RetainInputProducer(id) ?? throw new InvalidOperationException("Missing producer.");
        var producer = new GatedDisposalStream(emitItem: !oversized);
        try
        {
            PublishFixtureRequest(session, table, id, default, TimeProvider.System);
            await gate.FirstFlushEntered.Task.WaitAsync(ct);
            Ensure(table.TryStartInputProducer(id, admission), "the request must be published");
            var send = connection.SendClientStreamAsync(id, 1, producer, codec, admission.ProducerToken);
            await producer.DisposalEntered.Task.WaitAsync(ct);
            var reentered = false;
            var cancelledAtEntry = false;
            Exception error = scenario switch
            {
                "oversized" => new SharpLinkException(SharpLinkErrorCode.Internal, new string('x', 65536)),
                "reentrant" => new ReentrantInputFailure(() =>
                {
                    // User code can resume a sibling blocked in MoveNext here.
                    if (!reentered)
                        cancelledAtEntry = admission.ProducerToken.IsCancellationRequested;
                    reentered = true;
                    table.TryComplete(id, PendingCallCompletionReason.UserCancellation);
                }),
                _ => new InvalidOperationException("input disposal failed")
            };
            if (scenario == "callback")
            {
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var release = new ManualResetEventSlim();
                using var registration = admission.ProducerToken.Register(() =>
                {
                    entered.TrySetResult();
                    release.Wait(ct);
                });
                try
                {
                    producer.Release.TrySetException(error);
                    await entered.Task.WaitAsync(ct);
                    Ensure(ReferenceEquals(await CaptureDisposalFailureAsync(outcome), error),
                        "the call should report its failure while the producer callback is blocked");
                    Ensure(!send.IsCompleted, "the failing writer must join its producer callback");
                }
                finally { release.Set(); }
            }
            else
            {
                producer.Release.TrySetException(error);
            }
            Ensure(ReferenceEquals(await CaptureDisposalFailureAsync(send), error), "lost the sink failure");
            // As in the generated runner, offer the writer failure to the original slot.
            table.TryComplete(id, PendingCallCompletionReason.SendFailure, error);
            Ensure(ReferenceEquals(await CaptureDisposalFailureAsync(outcome), error),
                "the local failure must be visible even with the pump suspended");

            if (oversized)
                Ensure(connection.ActiveCallCount == 1,
                    "a rejected tail must not leave a queue-wide fence waiting on unrelated writes");
            if (scenario == "reentrant")
            {
                Ensure(reentered, "the error message must be read outside the pending gate");
                Ensure(cancelledAtEntry, "a sibling could publish a new item while encoding the input failure");
            }

            // Both bulk frames are queued behind a blocked request. An ordinary
            // high priority Cancel would overtake them when the pump resumes.
            gate.Release();
            while (connection.ActiveCallCount != 1)
                await Task.Delay(1, ct);
            var frames = await FlushAndReadDisposalFramesAsync(session, output, ProtocolV2CancelReason.ConsumerAbandoned);
            if (oversized)
            {
                Ensure(frames.Count == 2 && frames.TrueForAll(f => f.RequestId == unchecked((ulong)id)) &&
                    frames[0].Type == ProtocolV2FrameType.Request &&
                    frames[1].Type == ProtocolV2FrameType.Cancel, "the rejected tail still owes exactly one Cancel");
                return;
            }
            Ensure(frames.Count == 4 && frames.TrueForAll(f => f.RequestId == unchecked((ulong)id)) &&
                frames[0].Type == ProtocolV2FrameType.Request &&
                frames[1].Type == ProtocolV2FrameType.StreamData &&
                frames[2].Type == ProtocolV2FrameType.StreamComplete &&
                (frames[2].Flags & ProtocolV2FrameFlags.Error) != 0 &&
                frames[3].Type == ProtocolV2FrameType.Cancel, "unexpected upload terminal order or request ID");
        }
        finally
        {
            gate.Release();
            producer.Release.TrySetResult();
            table.TryComplete(id, PendingCallCompletionReason.ConsumerAbandoned);
            table.ReleaseInputProducer(admission);
            _ = await CaptureDisposalFailureAsync(outcome);
            await output.Reader.CompleteAsync();
            await input.Writer.CompleteAsync();
        }
    }

    private sealed class ReentrantInputFailure(Action onRead)
        : SharpLinkException(SharpLinkErrorCode.Internal, "input stopped")
    {
        public override string Message
        {
            get
            {
                onRead();
                return base.Message;
            }
        }
    }
}
