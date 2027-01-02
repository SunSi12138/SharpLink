using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task LargeBusinessFrameTransfersOnlyItsOwnFragmentsAcrossBackpressure(bool request)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pool = new CountingPayloadPool();
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 512, resumeWriterThreshold: 256));
        byte[] data = new byte[PeerPayload.Threshold + (request ? 0 : 1)];
        new Random(123).NextBytes(data);
        var bytes = new ArrayBufferWriter<byte>();
        var op = request ? PeerOp.Request : PeerOp.Response;
        new PeerFrame(op, 1, 1, data).Write(bytes);
        new PeerFrame(PeerOp.Ping, 0, 2, [10, 9]).Write(bytes);

        async Task ProduceAsync()
        {
            var source = bytes.WrittenMemory[(request ? 1 : 0)..];
            while (!source.IsEmpty)
            {
                int take = Math.Min(783, source.Length);
                await pipe.Writer.WriteAsync(source[..take], ct);
                source = source[take..];
            }
            await pipe.Writer.CompleteAsync();
        }

        // Exercise both parse paths. Do not rely on the scheduler to split a header.
        if (request) await pipe.Writer.WriteAsync(bytes.WrittenMemory[..1], ct);
        var reading = PeerFrame.ReadAsync(pipe.Reader, data.Length, ct, pool);
        var sending = ProduceAsync();
        var frame = await reading;
        Check(frame.Kind == op && frame.Body.Length == 0 && frame.BodySize == data.Length,
            "The negotiated payload limit must count the entire leased frame.");
        var owner = frame.Tail ?? throw new InvalidOperationException("Large payload was not leased.");
        owner.Retain();
        owner.Dispose();
        var next = await PeerFrame.ReadAsync(pipe.Reader, data.Length, ct, pool);
        await sending;
        await pipe.Reader.CompleteAsync();
        Check(next.Kind == PeerOp.Ping && next.Body.AsSpan().SequenceEqual(new byte[] { 10, 9 }) &&
            pool.Returns == 0 && owner.Bytes.Span.SequenceEqual(data), "A fragment or the next frame escaped its bounds.");
        owner.Dispose();
        Check(pool.Returns == 1, "Reader and consumer did not transfer a single reference.");
    }

    [Test]
    [Arguments("cancel")]
    [Arguments("token")]
    [Arguments("eof")]
    [Arguments("oversize")]
    public async Task IncompleteLargeResponseReturnsItsLeaseWithoutAdvancingUnwrittenData(string reason)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = new Pipe();
        var pool = new CountingPayloadPool();
        const int size = PeerPayload.Threshold;
        byte[] fragment = [0x8B, 5, 0, 1, .. I32(size), .. I64(1), 42, 43];
        await pipe.Writer.WriteAsync(fragment, ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var read = PeerFrame.ReadAsync(pipe.Reader, reason == "oversize" ? size - 1 : size, stop.Token, pool).AsTask();
        if (reason == "token")
        {
            stop.Cancel();
            await ExpectAsync<OperationCanceledException>(() => read, e => !ct.IsCancellationRequested);
        }
        if (reason == "cancel")
        {
            Check(!read.IsCompleted && pool.Returns == 0, "Partial frame returned its lease while filling.");
            pipe.Reader.CancelPendingRead();
        }
        await pipe.Writer.CompleteAsync();
        if (reason == "oversize")
            await ExpectAsync<SharpLinkException>(() => read, e => e.Code == SharpLinkErrorCode.ProtocolViolation);
        else if (reason != "token")
            await ExpectAsync<EndOfStreamException>(() => read, _ => true);
        Check(pool.Returns == (reason == "oversize" ? 0 : 1), "Invalid declaration rented a buffer or an interrupted read leaked it.");
        await pipe.Reader.CompleteAsync();
    }

    [Test]
    public async Task LargeControlsAndStreamItemsAndSmallRequestsKeepIndependentArrays()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 0));
        var pool = new CountingPayloadPool();
        const int size = PeerPayload.Threshold;
        foreach (var kind in new[] { PeerOp.Control, PeerOp.Item, PeerOp.Request, PeerOp.Response })
        {
            var data = new byte[kind is PeerOp.Control or PeerOp.Item ? size : size - 1];
            data[^1] = 9;
            await new PeerFrame(kind, 1, 1, data).FlushAsync(pipe.Writer, ct);
            var read = await PeerFrame.ReadAsync(pipe.Reader, size, ct, pool);
            Check(read.Tail == null && read.Body.AsSpan().SequenceEqual(data), "Unexpected borrowed storage.");
        }
        await pipe.Writer.CompleteAsync();
        await pipe.Reader.CompleteAsync();
        Check(pool.Returns == 0, "Unrelated frame families borrowed large payloads.");
    }

    private sealed class ObserveLargeReply : ISharpLinkInterceptor
    {
        internal SharpLinkInvocationObservation? Response;
        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(TRequest request,
            SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            Response = next.Observe();
            return next.InvokeAsync(request, null);
        }
    }

    [Test]
    public async Task LargeWireRepliesPreserveMetadataAndIgnoreDuplicateAndRetiredFrames()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var requests = new Pipe();
        var replies = new Pipe();
        await using var remote = new DrainPipe(replies, requests);
        await using var node = SharpLinkNode.CreateBuilder().Dial("wire", () => new DrainPipeFactory(
            new DrainPipe(requests, replies))).AllowAnonymous("wire").Build();
        var stage = new ObserveLargeReply();
        await node.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.Around(stage)], outbound: true,
            cancellationToken: ct);
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var contract = node.ResolveContract(typeof(ICompressionService)).Contract;
        var route = 0x1000001 + contract.Methods.TakeWhile(m => m.Name != "EchoBytesAsync").Count();
        var proxy = peer.GetProxy<ICompressionService>();
        byte[] tag = [1, 0, 3, .. "tag"u8, 3, .. "one"u8];
        var saved = new List<byte[]>();
        for (int i = 1; i <= 6; ++i)
        {
            byte[] payload = new byte[PeerPayload.Threshold + i];
            payload.AsSpan().Fill((byte)i);
            var pending = proxy.EchoBytesAsync(payload).AsTask();
            if (i == 1) await wire.GrantAsync(0, 1, contract, 0x1000001);
            var request = await wire.ReadAsync(4, 0, i);
            request.Request(route);
            Check(request.Int() == request.Remaining, "Incorrect generated argument width.");
            byte[] result = [.. new byte[6], .. tag, .. request.Take(request.Remaining)];
            await wire.WriteAsync(5, 0, i, result);
            result[^1] = 99;
            await wire.WriteAsync(5, 0, i, result);
            saved.Add(await pending.WaitAsync(ct));
            Check(stage.Response?.ResponseHeaders?[0].Value == "one", "Metadata was lost on a split response.");
            await wire.WriteAsync(5, 0, i, result);
        }
        await wire.WriteAsync(14, 1, 1, [42]);
        (await wire.ReadAsync(15, 1, 1)).End([42]);
        for (int i = 1; i <= saved.Count; ++i)
            Check(saved[i - 1].Length == PeerPayload.Threshold + i && !saved[i - 1].AsSpan().ContainsAnyExcept((byte)i),
                "A duplicate result or subsequent pool reuse overwrote the decoded array.");
    }
}
