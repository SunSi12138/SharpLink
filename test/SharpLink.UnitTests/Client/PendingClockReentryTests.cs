using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Reflection;
using SharpLink.Client;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Client;

// Hold the global pending pool quiet so cancellation can immediately rent
// the exact same object on the GetTimestamp thread.
[NotInParallel]
public sealed class PendingClockReentryTests
{
    [Test]
    [Arguments("publish")]
    [Arguments("response")]
    [Arguments("complete")]
    [Arguments("transport")]
    [Arguments("transport-throw")]
    [Arguments("scan")]
    [Arguments("start")]
    [Arguments("progress")]
    public async Task ClockCancellationCannotTransferDecisionToNextCall(string path)
    {
        var input = new Pipe();
        var output = new Pipe();
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "clock-reentry", input.Reader, output.Writer, RpcSessionTestFixture.ClientOptions());
        var clock = new ReentrantClock();
        using var table = PendingRequestTableTestFixture.Create(1, timeProvider: clock);
        using var cancellation = new CancellationTokenSource();
        var deadline = RpcDeadline.Create(TimeSpan.FromHours(1), clock);
        var first = table.Rent(Int32Codec.Instance, PendingCallKind.ClientStreaming,
            deadline, cancellation.Token, out var id);
        var original = PendingRequestTableTestFixture.CaptureSinglePendingCall(table);
        var producer = table.RetainInputProducer(id) ?? throw new InvalidOperationException("Missing producer");
        RpcRequestOperation<int>? next = null;
        long nextId = 0;
        var accepted = false;
        try
        {
            if (path != "publish" && !Publish(session, table, id))
                throw new InvalidOperationException("Initial frame rejected");
            if (path == "progress" && !table.TryStartInputProducer(id, producer))
                throw new InvalidOperationException("Producer did not start");
            var clockFailure = new InvalidOperationException("clock failed after cancellation");
            clock.OnSample = () =>
            {
                cancellation.Cancel();
                next = table.Rent(Int32Codec.Instance, PendingCallKind.ClientStreaming,
                    default, default, out nextId);
                if (nextId == id || !ReferenceEquals(original, PendingRequestTableTestFixture.CaptureSinglePendingCall(table)))
                    throw new InvalidOperationException("Clock did not reuse the original pending object");
                if (path == "transport-throw")
                    throw clockFailure;
            };

            var payload = new ReadOnlySequence<byte>(new byte[sizeof(int)]);
            switch (path)
            {
                case "publish": accepted = Publish(session, table, id); break;
                case "response": accepted = table.Dispatch(id, ref payload); break;
                case "complete": accepted = table.TryComplete(id, PendingCallCompletionReason.SendFailure); break;
                case "transport":
                case "transport-throw":
                    try { ((IRequestEmissionFailureObserver)table).OnRequestEmissionFailure(id, new IOException()); }
                    catch (Exception error) when (ReferenceEquals(error, clockFailure)) { accepted = true; }
                    break;
                case "scan":
                    // The scan first reads a deadline hint. Reenter only on the
                    // authoritative sample taken under the completion gate.
                    clock.Now = deadline.Timestamp;
                    var reenter = clock.OnSample;
                    clock.OnSample = () => clock.OnSample = reenter;
                    typeof(PendingRequestTable).GetMethod("ScanExpiredDeadlines",
                        BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(table, null);
                    break;
                case "start": accepted = table.TryStartInputProducer(id, producer); break;
                case "progress": accepted = table.TryAcceptProducerProgress(id, deadline); break;
                default: throw new ArgumentOutOfRangeException(nameof(path));
            }
        }
        finally { table.ReleaseInputProducer(producer); }

        if (next is null)
            throw new InvalidOperationException("Clock was not sampled");
        if (path == "scan")
        {
            try
            {
                await first.AsValueTask().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                throw new InvalidOperationException("Expired request completed successfully");
            }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.DeadlineExceeded) { }
        }
        else
            await ExpectCancellation(first, cancellation.Token);
        if (accepted || !table.Contains(nextId) || table.ActiveCount != 1)
            throw new InvalidOperationException($"STALE_CLOCK_DECISION_{path}");
        var replacement = table.RetainInputProducer(nextId) ?? throw new InvalidOperationException("Missing replacement");
        try
        {
            if (replacement.RequestPublished || replacement.Started || replacement.ProducerToken.IsCancellationRequested)
                throw new InvalidOperationException($"STALE_CLOCK_PRODUCER_{path}");
        }
        finally { table.ReleaseInputProducer(replacement); }
        if (!table.TryComplete(nextId, PendingCallCompletionReason.UserCancellation) ||
            table.ActiveCount != 0 || table.ActiveInputProducerCount != 0)
            throw new InvalidOperationException("Replacement did not release independently");
        await ExpectCancellation(next, default);
        await session.FlushSendQueueAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await input.Writer.CompleteAsync();
        await output.Reader.CompleteAsync();
    }

    [Test]
    public async Task ClockCancellationCannotTransferAResponseToAReboundPage()
    {
        var clock = new ReentrantClock();
        using var table = PendingRequestTableTestFixture.Create(1024, timeProvider: clock);
        using var cancellation = new CancellationTokenSource();
        var inline = table.Rent<int>(out var inlineId);
        var first = table.Rent(Int32Codec.Instance, PendingCallKind.Unary,
            RpcDeadline.Create(TimeSpan.FromHours(1), clock), cancellation.Token, out var id);
        var payload = new ReadOnlySequence<byte>(new byte[sizeof(int)]);
        // Keep the inline call live so its return cannot occupy the local pool's
        // fast slot before the cancellation below returns the original paged call.
        var page = PendingRequestTableTestFixture.CapturePage(table, 0);
        var original = page?.GetValue(2);
        RpcRequestOperation<int>? next = null;
        long nextId = 0;
        clock.OnSample = () =>
        {
            cancellation.Cancel();
            for (var skip = 0; skip < 255; skip++)
                table.AllocateRequestId();
            next = table.Rent<int>(out nextId);
        };

        if (table.Dispatch(id, ref payload) || next is null || nextId != id + 256 || !table.Contains(nextId))
            throw new InvalidOperationException("The old response reached the new request at the same offset");
        if (page is null || original is null || !ReferenceEquals(page, PendingRequestTableTestFixture.CapturePage(table, 1)) ||
            !ReferenceEquals(original, page.GetValue(2)))
            throw new InvalidOperationException("Expected both the physical array and call to be reused");
        await ExpectCancellation(first, cancellation.Token);
        if (!table.Dispatch(inlineId, ref payload))
            throw new InvalidOperationException("Failed to retire the inline call");
        _ = await inline.AsValueTask();
        if (!table.Dispatch(nextId, ref payload) || await next.AsValueTask() != 0 || table.ActiveCount != 0)
            throw new InvalidOperationException("The new call must still own its own response");
    }

    [Test]
    public async Task DetachedProducerLookupsShouldNotWaitForTheInlineCall()
    {
        var clock = new ReentrantClock();
        using var table = PendingRequestTableTestFixture.Create(512, timeProvider: clock);
        var inline = table.Rent(Int32Codec.Instance, PendingCallKind.Unary,
            RpcDeadline.Create(TimeSpan.FromHours(1), clock), default, out var inlineId);
        using var cancellation = new CancellationTokenSource();
        var stream = table.Rent(Int32Codec.Instance, PendingCallKind.ClientStreaming,
            default, cancellation.Token, out var id);
        var producer = table.RetainInputProducer(id) ?? throw new InvalidOperationException("Missing producer");
        try
        {
            cancellation.Cancel();
            await ExpectCancellation(stream, cancellation.Token);
            for (var skip = 0; skip < 253; skip++)
                table.AllocateRequestId();
            var next = table.Rent<int>(out var nextId);
            if (nextId != 256 || PendingRequestTableTestFixture.CapturePage(table, 0) is not null)
                throw new InvalidOperationException("Expected the cancelled upload page to be detached.");

            // Dispatch holds the inline completion gate during the clock sample.
            // A producer exiting on another thread must be able to finish first.
            Exception? failure = null;
            var worker = new Thread(() =>
            {
                try
                {
                    if (!table.GetProducerCancellationToken(id).IsCancellationRequested ||
                        table.RetainInputProducer(id) is not null || table.TryStartInputProducer(id, producer))
                        throw new InvalidOperationException("An expired producer lookup matched a live call.");
                }
                catch (Exception error) { failure = error; }
            })
            { IsBackground = true };
            var finishedUnderGate = false;
            var timeout = TimeSpan.FromSeconds(5);
            clock.OnSample = () =>
            {
                worker.Start();
                finishedUnderGate = worker.Join(timeout);
            };
            var payload = new ReadOnlySequence<byte>(new byte[sizeof(int)]);
            if (!table.Dispatch(inlineId, ref payload) || !worker.Join(timeout) || !finishedUnderGate || failure is not null)
                throw new InvalidOperationException("The detached upload waited for the inline request.", failure);
            _ = await inline.AsValueTask();
            if (!table.Dispatch(nextId, ref payload) || await next.AsValueTask() != 0 || table.ActiveCount != 0)
                throw new InvalidOperationException("The replacement page must complete independently.");
        }
        finally { table.ReleaseInputProducer(producer); }
    }

    [Test]
    public void StreamDataCannotSurviveClockCancellation()
    {
        var clock = new ReentrantClock();
        using var table = PendingRequestTableTestFixture.Create(1, timeProvider: clock);
        using var cancellation = new CancellationTokenSource();
        var id = table.RegisterStream(PendingCallKind.ServerStreaming, new Sink(),
            RpcDeadline.Create(TimeSpan.FromHours(1), clock), cancellation.Token);
        var original = PendingRequestTableTestFixture.CaptureSinglePendingCall(table);
        long nextId = 0;
        clock.OnSample = () =>
        {
            cancellation.Cancel();
            nextId = table.RegisterStream(PendingCallKind.ServerStreaming, new Sink(), default, default);
        };
        var accepted = table.TryAcceptStreamData(id);
        if (nextId == 0 || nextId == id || !table.Contains(nextId) ||
            !ReferenceEquals(original, PendingRequestTableTestFixture.CaptureSinglePendingCall(table)))
            throw new InvalidOperationException("Stream did not recycle the original slot");
        if (accepted || !table.TryAcceptStreamData(nextId))
            throw new InvalidOperationException("STALE_CLOCK_DECISION_stream");
    }

    [Test]
    public async Task ClockCancellationAloneLeavesWireEmpty()
    {
        var clock = new ReentrantClock();
        await using var client = ClientBuilderTestHelper.Build(
            new TestClientTransportFactory(), builder => builder.UseTimeProvider(clock));
        var context = (SharpLinkRuntimeContext)client.RuntimeContext;
        var input = new Pipe();
        var output = new Pipe();
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport("clock-cancel",
            input.Reader, output.Writer, RpcSessionTestFixture.ClientOptions(context), completeHandshake: false);
        RpcSessionTestFixture.CompleteHandshake(session, ProtocolV2Capabilities.CancellationReason);
        using var lifetime = new CancellationTokenSource();
        await using var connection = new ClientConnection(client, session, lifetime, 1, context);
        using var cancellation = new CancellationTokenSource();
        var table = connection.PendingCalls;
        var first = table.Rent(Int32Codec.Instance, PendingCallKind.Unary,
            RpcDeadline.Create(TimeSpan.FromHours(1), clock), cancellation.Token, out var id);
        var prepared = PrepareRequest(session, id);
        clock.OnSample = cancellation.Cancel;
        var published = Publish(session, table, id, prepared);
        await ExpectCancellation(first, cancellation.Token);
        await session.FlushSendQueueAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        long bytes = 0;
        if (output.Reader.TryRead(out var read))
        {
            bytes = read.Buffer.Length;
            output.Reader.AdvanceTo(read.Buffer.End);
        }
        await input.Writer.CompleteAsync();
        await output.Reader.CompleteAsync();
        if (published || bytes != 0 || session.QueuedSendBytes != 0 || connection.ActiveCallCount != 0)
            throw new InvalidOperationException($"STALE_CLOCK_DECISION_cancel_only published={published}, bytes={bytes}");
    }

    private sealed class Sink : IStreamDispatcher
    {
        public ValueTask DispatchAsync(ReadOnlySequence<byte> payload) => ValueTask.CompletedTask;
        public void Complete(bool isError, string? errorMessage) { }
        public void Complete(Exception? exception) { }
    }

    private static IRpcByteBufferWriter PrepareRequest(RpcSession session, long id)
    {
        var writer = session.RentFrameWriter();
        using (writer.BeginPacketScope(ProtocolV2FrameType.Request, ProtocolV2FrameFlags.Cancellable, (ulong)id))
        {
            var prefix = writer.GetSpan(ProtocolV2Constants.RequestPrefixBytes);
            BinaryPrimitives.WriteInt64LittleEndian(prefix, 1);
            BinaryPrimitives.WriteInt64LittleEndian(prefix[8..], 1);
            writer.Advance(ProtocolV2Constants.RequestPrefixBytes);
        }
        return session.PrepareOutboundFrame(writer, default);
    }

    private static bool Publish(RpcSession session, PendingRequestTable table, long id,
        IRpcByteBufferWriter? prepared = null)
    {
        var frame = prepared ?? PrepareRequest(session, id);
        if (table.TryPublishRequest(id, session, frame, false, default, table, out _, out var rejection))
            return true;
        if (rejection is not null)
            throw rejection;
        session.RuntimeContext.Buffers.Return(frame);
        return false;
    }

    private static async Task ExpectCancellation(RpcRequestOperation<int> operation, CancellationToken token)
    {
        try { await operation.AsValueTask().AsTask().WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (OperationCanceledException exception) when (exception.CancellationToken == token) { return; }
        throw new InvalidOperationException("Expected the original cancellation");
    }

    private sealed class ReentrantClock : TimeProvider
    {
        internal Action? OnSample;
        internal long Now;

        public override long GetTimestamp()
        {
            Interlocked.Exchange(ref OnSample, null)?.Invoke();
            return Now;
        }
    }
}
