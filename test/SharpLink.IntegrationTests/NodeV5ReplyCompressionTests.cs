using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private static async Task<PeerSession> OpenCompressedWireAsync(SharpLinkNode node, WirePeer wire, CancellationToken ct)
    {
        await node.StartAsync(ct);
        var opening = node.OpenSessionAsync("wire", ct);
        byte[] hello = [.. WireHello(3), 1, 0, 0, 0, 0, 0, 2, 0, 12, 0, 0, 0, 11, .. "test.rle/v1"u8];
        (await wire.ReadAsync(0, 0, 0)).End(hello);
        await wire.WriteAsync(1, 0, 0, hello);
        (await wire.ReadAsync(16, 0, 0)).End([3, 0, 0, 0, 0, 0]);
        await wire.QueryAsync(1, 0, 3, []);
        return await opening.WaitAsync(ct);
    }

    [Test]
    [Arguments("unary")]
    [Arguments("upload")]
    [Arguments("cancel")]
    public async Task CompressedReplyOwnsInputBeforeItsWaiterResumes(string shape)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var provider = new DownloadCompressionProbe();
        byte[] Reply(byte[] raw)
        {
            var encoded = new ArrayBufferWriter<byte>();
            Check(provider.TryCompress(new ReadOnlySequence<byte>(raw), encoded, 64, ct), "Expected an RLE reply.");
            return [.. new byte[6], 1, 0, 1, 97, 1, 98, 1, .. I32(raw.Length), .. encoded.WrittenSpan];
        }

        var data = Enumerable.Repeat((byte)42, 4096).ToArray();
        var reply = Reply([.. I32(data.Length), .. data]);
        var upload = shape == "upload";
        var first = upload ? Reply(I32(42)) : reply;
        // Twelve bytes of result and headers, then a five-byte envelope.
        var held = new NodeCompressionSnapshot(0, first.Length - 17, 0, 0, 0, 0);
        Check(reply.Length - 17 == 48, "Unexpected RLE representation.");
        var incoming = new Pipe();
        var outgoing = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var remote = new DrainPipe(outgoing, incoming);
        await using var node = SharpLinkNode.CreateBuilder()
            .UseLimits(new() { MaxCompressedBytes = upload ? 48 : 64, MaxIdempotentAttempts = 3 })
            .ConfigureRuntime(b => b.Configure(o => o.Compression.Providers.Add(provider)))
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing))).AllowAnonymous("wire").Build();
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenCompressedWireAsync(node, wire, ct);
        var handle = peer.CreateProxy<IObservedRead>();
        var preparing = handle.PrepareAsync(TimeSpan.FromSeconds(5), ct).AsTask();
        await wire.GrantAsync(0, 1, node.ResolveContract(typeof(IObservedRead)).Contract, 0x1000001);
        await preparing.WaitAsync(ct);
        var proxy = handle.Service;

        // Only the first invocation carries this context. Arm the barrier
        // after submission, before sending its response. The blocked request
        // flush keeps the upload producer from starting, but cannot by itself
        // prevent either kind of reply waiter from running.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int armed = 0;
        var marker = new AsyncLocal<bool>(change =>
        {
            if (!change.ThreadContextChanged || !change.CurrentValue || Interlocked.Exchange(ref armed, 0) == 0) return;
            entered.TrySetResult();
            release.Task.Wait(TimeSpan.FromSeconds(20));
        });
        static async IAsyncEnumerable<int> Empty() { await Task.Yield(); yield break; }
        marker.Value = true;
        var load = upload ? null : proxy.Load(ct).AsTask();
        var skip = upload ? proxy.Skip(Empty(), ct).AsTask() : null;
        marker.Value = false;
        try
        {
            var request = await outgoing.Reader.ReadAsync(ct);
            outgoing.Reader.AdvanceTo(request.Buffer.Start);
            Volatile.Write(ref armed, 1);
            await wire.WriteAsync(5, 0, 1, first);
            await entered.Task.WaitAsync(ct);
            await wire.ReadAsync(4, 0, 1);
            await wire.WriteAsync(5, 0, 1, first);
            if (shape == "cancel") await wire.WriteAsync(6, 0, 1, []);
            await wire.WriteAsync(14, 1, 1, [42]);
            (await wire.ReadAsync(15, 1, 1)).End([42]);
            Check(node.CompressionSnapshot == held && provider.Decoded == 0,
                $"A pending reply must hold its input exactly once. Got {node.CompressionSnapshot}.");

            var stage = new ProbeHeaders();
            await node.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.Around(stage)], outbound: true,
                cancellationToken: ct);
            var rejected = proxy.Load(ct).AsTask();
            await wire.ReadAsync(4, 0, 2);
            await wire.WriteAsync(5, 0, 2, reply);
            await ExpectAsync<SharpLinkException>(() => rejected.WaitAsync(ct),
                e => e.Code == SharpLinkErrorCode.ResourceExhausted &&
                    e.DetailCode == SharpLinkErrorDetails.ResourceExhausted.ServerRetainedCompressedBytes && !e.FromPeerResult);
            Check(stage.Observation?.ResponseHeaders?[0].Value == "b" && node.CompressionSnapshot == held &&
                provider.Decoded == 0, "A local refusal lost the headers, decoded the result or disturbed the first reply.");
        }
        finally { release.TrySetResult(); }

        if (shape == "cancel")
            await ExpectAsync<OperationCanceledException>(() => load!.WaitAsync(ct), _ => !ct.IsCancellationRequested);
        else if (upload) Check(await skip!.WaitAsync(ct) == 42, "Lost the early upload response.");
        else Check((await load!.WaitAsync(ct)).SequenceEqual(data), "Corrupt compressed reply.");
        Check(node.CompressionSnapshot == default && provider.Decoded == (shape == "cancel" ? 0 : 1),
            "The first reply leaked a reservation or decoded more than once.");
        var next = proxy.Load(ct).AsTask();
        await wire.ReadAsync(4, 0, 3);
        await wire.WriteAsync(5, 0, 3, reply);
        Check((await next.WaitAsync(ct)).SequenceEqual(data) && node.CompressionSnapshot == default && peer.IsActive,
            "A rejected idempotent reply was replayed or exhausted the session.");
        peer.Abort();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PausedDownloadReleasesCompressedTerminalOnReadOrDisposal(bool abandon)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var provider = new DownloadCompressionProbe();
        var incoming = new Pipe();
        var outgoing = new Pipe();
        await using var remote = new DrainPipe(outgoing, incoming);
        await using var node = SharpLinkNode.CreateBuilder().UseLimits(new() { MaxCompressedBytes = 12 })
            .ConfigureRuntime(b => b.Configure(o => o.Compression.Providers.Add(provider)))
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing))).AllowAnonymous("wire").Build();
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenCompressedWireAsync(node, wire, ct);
        var output = peer.GetProxy<ICompressionService>().DownloadBytesAsync(1, 1);
        await using (var reader = output.GetAsyncEnumerator(ct))
        {
            var next = reader.MoveNextAsync().AsTask();
            await wire.GrantAsync(0, 1, node.ResolveContract(typeof(ICompressionService)).Contract, 0x1000001);
            await wire.ReadAsync(4, 0, 1);
            (await wire.ReadAsync(9, 0, 1)).End([0, 0]);
            await wire.WriteAsync(7, 0, 1, [0, 0, 0, .. I32(1), 42]);
            Check(await next.WaitAsync(ct) && reader.Current is [42], "Missing download item.");
            await wire.WriteAsync(8, 0, 1, [0, 0]);
            // A terminal must expand to an empty value. Even a bad terminal
            // retained behind the paused consumer must not bypass the budget.
            var compressed = new ArrayBufferWriter<byte>();
            Check(provider.TryCompress(new ReadOnlySequence<byte>(I32(42)), compressed, 12, ct), "Expected two runs.");
            await wire.WriteAsync(5, 0, 1, [.. new byte[8], 1, .. I32(4), .. compressed.WrittenSpan]);
            await wire.WriteAsync(14, 1, 1, [42]);
            (await wire.ReadAsync(15, 1, 1)).End([42]);
            Check(node.CompressionSnapshot == new NodeCompressionSnapshot(0, 12, 0, 0, 0, 0) && provider.Decoded == 0,
                "A paused terminal escaped accounting or ran a decoder on the reader.");
            if (!abandon)
                await ExpectAsync<SharpLinkException>(() => reader.MoveNextAsync().AsTask().WaitAsync(ct),
                    e => e.Code == SharpLinkErrorCode.ProtocolViolation);
        }
        Check(peer.IsActive && node.CompressionSnapshot == default && provider.Decoded == (abandon ? 0 : 1),
            "A terminal leaked input or decoded after abandonment.");
        peer.Abort();
    }
}
