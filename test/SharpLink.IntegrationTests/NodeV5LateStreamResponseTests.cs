using System.IO.Pipelines;
using System.Reflection;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public async Task LateStreamResponseCanLoseCancellationAfterTheCallSourceWasDisposed()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var incoming = new Pipe();
        var outgoing = new Pipe();
        await using var remote = new DrainPipe(outgoing, incoming);
        await using var node = SharpLinkNode.CreateBuilder()
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing))).AllowAnonymous("wire").Build();
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var contract = node.ResolveContract(typeof(INodeV5Counter)).Contract;
        var proxy = peer.GetProxy<INodeV5Counter>();
        Action<DeadlineCancellation> resume;
        DeadlineCancellation reason;
        await using (var reader = proxy.Count(1, ct).GetAsyncEnumerator(ct))
        {
            var first = reader.MoveNextAsync().AsTask();
            await wire.GrantAsync(0, 1, contract, 0x1000001);
            await wire.ReadAsync(4, 0, 1);
            (await wire.ReadAsync(9, 0, 1)).End([0, 0]);
            await wire.WriteAsync(7, 0, 1, [0, 0, .. I32(41)]);
            Check(await first.WaitAsync(ct) && reader.Current == 41, "Missing the first output.");

            // Model a response that already found the call and passed Complete's
            // cancellation check, then lost the CPU just before CancelResult.
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var call = typeof(PeerSession).GetMethod("FindCall", flags)!.Invoke(peer, [true, 1L])!;
            reason = (DeadlineCancellation)call.GetType().GetProperty("Cancellation", flags)!.GetValue(call)!;
            resume = call.GetType().GetMethod("CancelResult", flags)!.CreateDelegate<Action<DeadlineCancellation>>(call);
        }
        (await wire.ReadAsync(6, 0, 1)).End([]);
        // A flush of Cancel alone does not establish physical cleanup.
        while (true)
        {
            try { _ = reason.WaitToken; }
            catch (ObjectDisposedException) { break; }
            await Task.Delay(1, ct);
        }
        Check(reason.StoppedByOwner && peer.IsActive, "The stream must be abandoned on a live session.");
        resume(reason);

        await wire.WriteAsync(5, 0, 1, new byte[8]);
        var next = proxy.Add(41, ct).AsTask();
        await wire.ReadAsync(4, 0, 2);
        await wire.WriteAsync(5, 0, 2, [.. new byte[8], .. I32(42)]);
        Check(await next.WaitAsync(ct) == 42 && peer.IsActive && peer.ReservedStreamBytes == 0,
            "Stream cancellation affected a later call or retained its reservation.");
    }
}
