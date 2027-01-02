using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments("consume")]
    [Arguments("cancel")]
    [Arguments("reject")]
    public async Task FirstCompressedItemReservesInputBeforeItsCreditFlushCompletes(string outcome)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = new CancellationTokenSource();
        var ct = guard.Token;
        var data = Enumerable.Repeat((byte)42, 4096).ToArray();
        byte[] raw = [.. I32(data.Length), .. data];
        var compressed = new ArrayBufferWriter<byte>();
        var provider = new TestCompressionProvider();
        Check(provider.TryCompress(new ReadOnlySequence<byte>(raw), compressed, raw.Length, ct), "Expected an RLE item.");
        var size = compressed.WrittenCount;
        var limits = new NodeLimits { MaxCompressedBytes = outcome == "reject" ? size - 1 : size };
        var options = new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1);
        var incoming = new Pipe(options);
        var outgoing = new Pipe(options);
        await using var remote = new DrainPipe(outgoing, incoming);
        await using var node = SharpLinkNode.CreateBuilder().UseLimits(limits)
            .ConfigureRuntime(b => b.Configure(o => o.Compression.Providers.Add(provider)))
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing))).AllowAnonymous("wire").Build();
        var wire = new WirePeer(remote, ct);
        await node.StartAsync(ct);
        var opening = node.OpenSessionAsync("wire", ct);
        byte[] hello = [.. WireHello(3), 1, 0, 0, 0, 0, 0, 2, 0, 12, 0, 0, 0, 11, .. "test.rle/v1"u8];
        (await wire.ReadAsync(0, 0, 0)).End(hello);
        await wire.WriteAsync(1, 0, 0, hello);
        (await wire.ReadAsync(16, 0, 0)).End([3, 0, 0, 0, 0, 0]);
        await wire.QueryAsync(1, 0, 3, []);
        await using var peer = await opening.WaitAsync(ct);
        var contract = node.ResolveContract(typeof(ICompressionService)).Contract;
        var output = peer.GetProxy<ICompressionService>().DownloadBytesAsync(1, data.Length);
        await using var reader = output.GetAsyncEnumerator(caller.Token);
        var next = reader.MoveNextAsync().AsTask();
        await wire.GrantAsync(0, 1, contract, 0x1000001);
        var read = await outgoing.Reader.ReadAsync(ct);
        var reserved = peer.ReservedStreamBytes;
        outgoing.Reader.AdvanceTo(read.Buffer.Start);
        // Both pipes pause at one byte. Reading End proves the session has
        // already dispatched Item, while the original write is still blocked.
        await wire.WriteAsync(7, 0, 1, [0, 0, 1, .. I32(raw.Length), .. compressed.WrittenSpan]);
        await wire.WriteAsync(8, 0, 1, [0, 0]);
        var queued = node.CompressionSnapshot;
        var waiting = !next.IsCompleted;
        if (outcome == "cancel")
        {
            await caller.CancelAsync();
            await ExpectAsync<OperationCanceledException>(() => next.WaitAsync(ct), e => e.CancellationToken == caller.Token);
        }
        var beforeFlush = node.CompressionSnapshot;
        var creditHeld = peer.ReservedStreamBytes > 0;
        await wire.ReadAsync(4, 0, 1);
        (await wire.ReadAsync(9, 0, 1)).End([0, 0]);
        if (outcome == "consume")
        {
            await wire.WriteAsync(5, 0, 1, new byte[9]);
            Check(await next.WaitAsync(ct) && reader.Current.SequenceEqual(data) && !await reader.MoveNextAsync(),
                "The queued item could not decode at its exact input limit.");
        }
        if (outcome == "reject")
            await ExpectAsync<SharpLinkException>(() => next.WaitAsync(ct),
                e => e.Code == SharpLinkErrorCode.ResourceExhausted &&
                    e.DetailCode == SharpLinkErrorDetails.ResourceExhausted.ServerRetainedCompressedBytes);
        Check(peer.IsActive && peer.ReservedStreamBytes == 0 && node.CompressionSnapshot == default,
            "The early item leaked capacity or closed the session.");
        peer.Abort();
        var held = new NodeCompressionSnapshot(0, size, 0, 0, 0, 0);
        Check(reserved > 0 && waiting && creditHeld == (outcome == "consume") &&
            queued == (outcome == "reject" ? default : held) &&
            beforeFlush == (outcome == "consume" ? held : default),
            $"Unexpected item reservation. Queued {queued}, before flush {beforeFlush}.");
    }
}
