using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public async Task UnaryWithdrawalAndPeerCancellationKeepIndependentTokensAndReceipts()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = new CancellationTokenSource();
        var ct = guard.Token;
        var incoming = new Pipe();
        var outgoing = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var remote = new DrainPipe(outgoing, incoming);
        await using var node = SharpLinkNode.CreateBuilder()
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing)))
            .AllowAnonymous("wire").Build();
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var contract = node.ResolveContract(typeof(INodeV5Counter)).Contract;
        var proxy = peer.CreateProxy<INodeV5Counter>();
        var preparing = proxy.PrepareAsync(TimeSpan.FromSeconds(10), ct).AsTask();
        await wire.GrantAsync(0, 1, contract, 0x1000001);
        await preparing.WaitAsync(ct);
        var route = 0x1000001 + contract.Methods.TakeWhile(m => m.Name != "Add").Count();

        // Occupy the pump before enqueueing an attempt. Its logical
        // cancellation must complete while the writer still owns the frame.
        await wire.WriteAsync(14, 1, 1, [41]);
        var held = await outgoing.Reader.ReadAtLeastAsync(17, ct);
        try
        {
            var queued = proxy.Service.Add(9, caller.Token).AsTask();
            await caller.CancelAsync();
            await ExpectAsync<OperationCanceledException>(() => queued.WaitAsync(ct),
                error => error.CancellationToken == caller.Token);
        }
        finally { outgoing.Reader.AdvanceTo(held.Buffer.End); }

        // The withdrawal must not consume a request ID or emit a Cancel.
        // Submitted calls can also receive a Cancel from the peer. Neither
        // the logical budget nor another attempt owns that private token.
        CancellationToken previous = default;
        for (int id = 1; id <= 2; id++)
        {
            var pending = proxy.Service.Add(id).AsTask();
            var request = await wire.ReadAsync(4, 0, id);
            request.Request(route);
            request.End(I32(id));
            await wire.WriteAsync(6, 0, id, []);
            await ExpectAsync<OperationCanceledException>(() => pending.WaitAsync(ct), error =>
            {
                var token = error.CancellationToken;
                if (!token.IsCancellationRequested || token == previous || token == caller.Token || token == ct)
                    return false;
                previous = token;
                return true;
            });
            (await wire.ReadAsync(6, 0, id)).End([]);
            await wire.WriteAsync(5, 0, id, [.. new byte[8], .. I32(-1)]);
        }

        var final = proxy.Service.Add(41).AsTask();
        var next = await wire.ReadAsync(4, 0, 3);
        next.Request(route);
        next.End(I32(41));
        await wire.WriteAsync(5, 0, 3, [.. new byte[8], .. I32(42)]);
        Check(await final.WaitAsync(ct) == 42 && peer.IsActive, "A previous cancellation affected the next request.");
    }
}
