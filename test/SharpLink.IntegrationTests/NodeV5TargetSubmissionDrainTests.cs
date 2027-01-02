using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task TargetRetainsAcknowledgedRequestUntilFlushAndRejectsQueuedSuccessor(bool upload)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var incoming = new Pipe();
        var outgoing = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var remote = new DrainPipe(outgoing, incoming);
        var node = SharpLinkNode.CreateBuilder()
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing))).AllowAnonymous("wire").Build();
        await using var cleanup = new ChangeCleanup(node);
        await node.StartAsync(ct);
        var target = await node.CreateTargetAsync("owner", new(["wire"]), ct);
        await using var targetCleanup = new ChangeCleanup(target);
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenDrainPeerAsync(ReadyAsync(), wire, 3, ct);
        var proxy = target.CreateProxy<INodeV5Counter>();
        var preparing = proxy.PrepareAsync(TimeSpan.FromSeconds(10), ct).AsTask();
        await wire.GrantAsync(0, 1, node.ResolveContract(typeof(INodeV5Counter)).Contract, 0x1000001);
        await preparing.WaitAsync(ct);

        // Let a complete reply win while the independent peer still holds
        // the request bytes. The same writer cannot submit a second call yet.
        var first = upload
            ? proxy.Service.Sum(AsyncEnumerable.Empty<int>(), AsyncEnumerable.Empty<int>(), ct).AsTask()
            : proxy.Service.Add(41, ct).AsTask();
        var length = upload ? 34 : 38;
        var read = await outgoing.Reader.ReadAtLeastAsync(length, ct);
        Task<int> queued;
        Retirement retirement;
        try
        {
            var bytes = read.Buffer.ToArray();
            Check(bytes.Length == length && bytes[1] == 4 && bytes[2] == 0 &&
                BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(8)) == 1, "The request missed its transport turn.");
            await wire.WriteAsync(5, 0, 1, [.. new byte[8], .. I32(42)]);
            Check(await first.WaitAsync(ct) == 42, "A pending flush delayed the logical response.");
            queued = proxy.Service.Add(42, ct).AsTask();
            retirement = (await target.RemoveAsync(cancellationToken: ct)).Retirement;
            Check(!queued.IsCompleted && target.Statistics.Selections == 1 && retirement.RemainingCalls == 1 &&
                retirement.RemainingStreams == (upload ? 1 : 0) && !await retirement.DrainAsync(TimeSpan.Zero, ct) &&
                !retirement.WhenReleased.IsCompleted, "Retirement counted a queued call or lost the pending receipt.");
        }
        finally { outgoing.Reader.AdvanceTo(read.Buffer.End); }

        (await wire.ReadAsync(10, 1, 0)).End(I64(0));
        await wire.WriteAsync(10, 0, 0, I64(1));
        (await wire.ReadAsync(11, 1, 0)).End([]);
        await ExpectAsync<RpcDeliveryException>(() => queued.WaitAsync(ct), error => !error.OutcomeUnknown);
        Check(target.Statistics.Selections == 1 && retirement is { RemainingCalls: 0, RemainingStreams: 0 } &&
            !retirement.WhenReleased.IsCompleted, "The queued call escaped or GoAway acknowledged itself.");
        await wire.WriteAsync(11, 0, 0, []);
        await retirement.WaitAsync(ct);
        Check(retirement.ReferencesReleased && peer.Completion.IsCompletedSuccessfully,
            "The final peer acknowledgement failed to release the old target.");

        async Task<PeerSession> ReadyAsync()
        {
            await target.WaitForReadyAsync(Timeout.InfiniteTimeSpan, ct);
            return node.Peers.Sessions.Single();
        }
    }
}
