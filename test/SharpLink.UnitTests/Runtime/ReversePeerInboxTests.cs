using System.IO.Pipelines;
using System.Reflection;

namespace SharpLink.UnitTests.Runtime;

public sealed class ReversePeerInboxTests
{
    private const int FrameLimit = 64 * 1024;
    private const int SendBudget = 32 * 1024;
    private const int Window = 1024;
    private const int HighWatermark = FrameLimit + SendBudget + Window;

    [Test]
    public async Task ReverseBurstPublishesLastFrameAndLetsForwardResponsePassBeforeDraining()
    {
        using var context = CreateContext();
        await using var physical = CreateDialer(context);
        await using var reverse = physical.OpenReverseTransport()!;
        using var batch = Burst();
        var reverseLength = batch.WrittenCount;
        using (batch.BeginPacketScope(ProtocolV2FrameType.Response, ProtocolV2FrameFlags.None, 1)) { }

        // Feed four reverse requests and a forward response in one physical
        // buffer. No reader can lower the reverse watermark until we do so here.
        var buffer = new ReadOnlySequence<byte>(batch.WrittenMemory);
        Ensure(physical.TryReadInboundFrame(ref buffer, context.Protocol, out var header, out _) &&
               header.Type == ProtocolV2FrameType.Response && header.RequestId == 1 && buffer.IsEmpty,
            "the paused reverse inbox blocked the forward response");
        ReadExactBatch(reverse, batch.WrittenMemory[..reverseLength]);

        using var next = new PooledByteBufferWriter();
        WriteRequest(next, 10, 8);
        Forward(reverse, next);
        ReadExactBatch(reverse, next.WrittenMemory);
        Ensure(physical.IsConnected, "draining the inbox must resume the same physical connection");
    }

    [Test]
    public async Task AtTheWatermarkAnotherCompleteReverseFrameFailsBeforeWritingAnyBytes()
    {
        using var context = CreateContext();
        await using var physical = CreateDialer(context);
        await using var reverse = physical.OpenReverseTransport()!;
        using var batch = Burst(stopAtWatermark: true);
        Forward(reverse, batch);

        using var next = new PooledByteBufferWriter();
        WriteRequest(next, 10, 8);
        var partial = new ReadOnlySequence<byte>(next.WrittenMemory[..^1]);
        Ensure(reverse.TryForward(ref partial, out var incomplete) && incomplete &&
               partial.Length == next.WrittenCount - 1,
            "a partial frame must stay with the physical reader");
        ExpectRejection(reverse, next, SharpLinkErrorCode.ResourceExhausted);
        ReadExactBatch(reverse, batch.WrittenMemory);
    }

    [Test]
    public async Task ClosingWithAPausedWriterJoinsItsOnlyFlushWithoutAReader()
    {
        using var context = CreateContext();
        await using var physical = CreateDialer(context);
        await using var reverse = physical.OpenReverseTransport()!;
        using var batch = Burst();
        Forward(reverse, batch);
        await reverse.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(!physical.IsConnected, "disposing the reverse transport must notify the physical owner");
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task ClosedOrCanceledFlushMustBeObservedBeforeAcceptingAnotherFrame(bool pause, bool cancel)
    {
        using var context = CreateContext();
        await using var physical = CreateDialer(context);
        await using var reverse = physical.OpenReverseTransport()!;
        if (pause)
        {
            using var batch = Burst();
            Forward(reverse, batch);
        }

        if (cancel)
        {
            // Only the transport owns this writer. Exercise the real Pipe's
            // cancellation result both before a flush and while paused.
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var inbox = (Pipe)typeof(ReversePeerTransport).GetField("_inbox", flags)!.GetValue(reverse)!;
            inbox.Writer.CancelPendingFlush();
        }
        else
        {
            await reverse.Input.CompleteAsync();
        }
        using var next = new PooledByteBufferWriter();
        WriteRequest(next, 10, 8);
        ExpectRejection(reverse, next, SharpLinkErrorCode.ConnectionClosed);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ReaderFailureIsPropagatedOnceEvenWhenTheFlushWasPaused(bool pause)
    {
        using var context = CreateContext();
        await using var physical = CreateDialer(context);
        await using var reverse = physical.OpenReverseTransport()!;
        if (pause)
        {
            using var batch = Burst();
            Forward(reverse, batch);
        }

        var failure = new IOException("reverse reader failed");
        await reverse.Input.CompleteAsync(failure);
        using var next = new PooledByteBufferWriter();
        WriteRequest(next, 10, 8);
        var buffer = new ReadOnlySequence<byte>(next.WrittenMemory);
        try
        {
            reverse.TryForward(ref buffer, out _);
            throw new InvalidOperationException("the reverse reader failure was lost");
        }
        catch (IOException error) when (ReferenceEquals(error, failure))
        {
            Ensure(buffer.Length == next.WrittenCount, "a faulted write must not consume the next frame");
        }
        // Disposal must not attempt to consume the failed flush a second time.
        await reverse.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static SharpLinkRuntimeContext CreateContext()
        => new SharpLinkRuntimeContextBuilder().Configure(options =>
        {
            options.FlowControl.StreamReceiveWindowBytes = Window;
            options.FlowControl.ConnectionReceiveWindowBytes = Window;
            options.FlowControl.MaxSendQueueBytes = SendBudget;
        }).Build(includeGeneratedAssemblyCatalog: false);

    private static RpcSession CreateDialer(SharpLinkRuntimeContext context)
    {
        var transport = RpcSessionTestFixture.Transport("reverse-inbox",
            PipeReader.Create(Stream.Null), PipeWriter.Create(Stream.Null));
        var physical = new RpcSession(transport, RpcSessionTestFixture.ClientOptions(context));
        physical.OfferPeerRpc([]);
        RpcSessionTestFixture.CompleteHandshake(physical,
            ProtocolV2Capabilities.PeerBidirectionalRpc | ProtocolV2Capabilities.FlowControl,
            maxFramePayloadBytes: FrameLimit);
        return physical;
    }

    private static PooledByteBufferWriter Burst(bool stopAtWatermark = false)
    {
        const int argumentBytes = 32 * 1024;
        var batch = new PooledByteBufferWriter();
        for (ulong id = 2; id <= 6; id += 2)
            WriteRequest(batch, id, argumentBytes);
        Ensure(batch.WrittenCount < HighWatermark, "the first three requests must fit below the threshold");
        var last = stopAtWatermark
            ? HighWatermark - batch.WrittenCount - ProtocolV3Constants.HeaderBytes - ProtocolV3Constants.RequestPrefixBytes
            : argumentBytes;
        WriteRequest(batch, 8, last);
        Ensure(stopAtWatermark ? batch.WrittenCount == HighWatermark : batch.WrittenCount > HighWatermark,
            "the fourth request must trigger pipe backpressure");
        return batch;
    }

    private static void WriteRequest(PooledByteBufferWriter batch, ulong id, int argumentBytes)
    {
        using var frame = batch.BeginPacketScope(ProtocolV2FrameType.Request, ProtocolV2FrameFlags.HasReturn, id);
        RpcSessionTestFixture.WriteRequestRoute(batch);
        batch.GetSpan(argumentBytes)[..argumentBytes].Fill((byte)id);
        batch.Advance(argumentBytes);
    }

    private static void Forward(ReversePeerTransport reverse, PooledByteBufferWriter batch)
    {
        var buffer = new ReadOnlySequence<byte>(batch.WrittenMemory);
        while (!buffer.IsEmpty)
        {
            var before = buffer.Length;
            Ensure(reverse.TryForward(ref buffer, out var incomplete) && !incomplete && buffer.Length < before,
                "the reverse pipe must accept each complete frame exactly once");
        }
    }

    private static void ReadExactBatch(ReversePeerTransport reverse, ReadOnlyMemory<byte> expected)
    {
        Ensure(reverse.Input.TryRead(out var read), "the reverse frames must already be published");
        try
        {
            Ensure(expected.Span.SequenceEqual(read.Buffer.ToArray()),
                "the inbox changed, lost, duplicated or reordered a reverse frame");
        }
        finally
        {
            reverse.Input.AdvanceTo(read.Buffer.End);
        }
    }

    private static void ExpectRejection(
        ReversePeerTransport reverse, PooledByteBufferWriter next, SharpLinkErrorCode expected)
    {
        var buffer = new ReadOnlySequence<byte>(next.WrittenMemory);
        try
        {
            reverse.TryForward(ref buffer, out _);
        }
        catch (SharpLinkException error) when (error.Code == expected)
        {
            Ensure(buffer.Length == next.WrittenCount, "a rejected frame must remain with the physical reader");
            return;
        }
        throw new InvalidOperationException($"expected a reverse inbox failure with code {expected}");
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
