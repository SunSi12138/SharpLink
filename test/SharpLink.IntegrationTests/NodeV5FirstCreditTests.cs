using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public async Task OutputRequestAndFirstCreditShareAFlushAndKeepAnEarlyErrorPrefix()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var incoming = new Pipe();
        var outgoing = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var remote = new DrainPipe(outgoing, incoming);
        await using var node = SharpLinkNode.CreateBuilder()
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing))).AllowAnonymous("wire").Build();
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var contract = node.ResolveContract(typeof(INodeV5Counter)).Contract;
        var proxy = peer.GetProxy<INodeV5Counter>();
        await using var reader = proxy.Count(1, ct).GetAsyncEnumerator(ct);
        var next = reader.MoveNextAsync().AsTask();
        await wire.GrantAsync(0, 1, contract, 0x1000001);
        // Leave the physical flush blocked while inspecting the independent frames.
        var read = await outgoing.Reader.ReadAsync(ct);
        var bytes = read.Buffer.Length;
        var reserved = peer.ReservedStreamBytes;
        outgoing.Reader.AdvanceTo(read.Buffer.Start);
        var combined = bytes == 16 + 18 + 4 + 16 + 2;
        if (combined) await ReplyAsync();
        var request = await wire.ReadAsync(4, 0, 1);
        request.Request(0x1000001 + contract.Methods.TakeWhile(m => m.Name != "Count").Count());
        request.End(I32(1));
        (await wire.ReadAsync(9, 0, 1)).End([0, 0]);
        if (!combined) await ReplyAsync();
        Check(await next.WaitAsync(ct) && reader.Current == 42,
            "The early reply lost a charged item.");
        await ExpectAsync<SharpLinkException>(() => reader.MoveNextAsync().AsTask().WaitAsync(ct),
            error => error.Code == SharpLinkErrorCode.ResourceExhausted && error.DetailCode == 3);
        Check(peer.ReservedStreamBytes == 0 && peer.IsActive, "The stream retained its first grant.");
        peer.Abort();
        Check(combined && reserved > 0, $"The first output credit missed the request flush ({bytes} bytes).");

        async Task ReplyAsync()
        {
            await wire.WriteAsync(7, 0, 1, [0, 0, .. I32(42)]);
            await wire.WriteAsync(5, 0, 1, [9, 0, 0, 0, 3, 0, 0, 0]);
        }
    }

    [Test]
    public async Task CancellingAnUnflushedFirstCreditDiscardsItsReservationBeforeTheWriterResumes()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = new CancellationTokenSource();
        var ct = guard.Token;
        var incoming = new Pipe();
        var outgoing = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var remote = new DrainPipe(outgoing, incoming);
        await using var node = SharpLinkNode.CreateBuilder()
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing))).AllowAnonymous("wire").Build();
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var contract = node.ResolveContract(typeof(INodeV5Counter)).Contract;
        var proxy = peer.GetProxy<INodeV5Counter>();
        await using var reader = proxy.Count(1, caller.Token).GetAsyncEnumerator(caller.Token);
        var next = reader.MoveNextAsync().AsTask();
        await wire.GrantAsync(0, 1, contract, 0x1000001);
        var read = await outgoing.Reader.ReadAsync(ct);
        var reserved = peer.ReservedStreamBytes;
        outgoing.Reader.AdvanceTo(read.Buffer.Start);
        await caller.CancelAsync();
        await ExpectAsync<OperationCanceledException>(() => next.WaitAsync(ct), e => e.CancellationToken == caller.Token);
        var retained = peer.ReservedStreamBytes;
        await wire.ReadAsync(4, 0, 1);
        if (reserved != 0) (await wire.ReadAsync(9, 0, 1)).End([0, 0]);
        (await wire.ReadAsync(6, 0, 1)).End([]);
        await wire.WriteAsync(7, 0, 1, [0, 0, .. I32(42)]);
        await wire.WriteAsync(14, 1, 1, [42]);
        (await wire.ReadAsync(15, 1, 1)).End([42]);
        peer.Abort();
        Check(reserved > 0 && retained == 0, $"First credit reserved {reserved} bytes, retained {retained} on cancellation.");
    }

    private sealed class BlockingOutput(ManualResetEventSlim release) : INodeV5OutputLifecycle
    {
        internal readonly TaskCompletionSource Blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<int> RangeAsync(int count, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield return 1;
            yield return 2;
            Blocked.TrySetResult();
            release.Wait(token);
            yield return 3;
        }

        public IAsyncEnumerable<int> JoinAsync(IAsyncEnumerable<int> left, IAsyncEnumerable<int> right,
            CancellationToken token) => throw new NotSupportedException();
    }

    [Test]
    public async Task SynchronouslyBlockedProducerCannotDelayAnItemInItsOpenWindow()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var release = new ManualResetEventSlim();
        var instance = new BlockingOutput(release);
        var pipe = "n5-synchronous-output-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var service = await server.CreateServiceAsync<INodeV5OutputLifecycle>(instance, Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub").Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.OpenSessionAsync("hub", ct);
        await using var reader = peer.GetProxy<INodeV5OutputLifecycle>().RangeAsync(3, ct).GetAsyncEnumerator(ct);
        Check(await reader.MoveNextAsync() && reader.Current == 1, "Missing the first output.");
        var second = reader.MoveNextAsync().AsTask();
        try
        {
            await instance.Blocked.Task.WaitAsync(ct);
            Check(await second.WaitAsync(ct) && reader.Current == 2, "A later MoveNext held the second output.");
        }
        finally { release.Set(); }
        Check(await reader.MoveNextAsync() && reader.Current == 3 && !await reader.MoveNextAsync() &&
            peer.ReservedStreamBytes == 0, "The resumed output lost its tail or reservation.");
    }
}
