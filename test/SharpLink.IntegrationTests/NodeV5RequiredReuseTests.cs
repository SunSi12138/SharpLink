using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public async Task ReuseRejectsAnEarlierRequiredGrantRetiredWhileRebindingTheLastContract()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var requests = new Pipe();
        var replies = new Pipe();
        await using var remote = new DrainPipe(replies, requests);
        await using var node = SharpLinkNode.CreateBuilder()
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(requests, replies)))
            .AllowAnonymous("wire").RequireContract<INodeV5Counter>("wire").RequireContract<IJsonQuotaProbe>("wire").Build();
        var wire = new WirePeer(remote, ct);
        var first = node.ResolveContract(typeof(INodeV5Counter)).Contract;
        var last = node.ResolveContract(typeof(IJsonQuotaProbe)).Contract;
        var method = last.Methods.Single();
        await node.StartAsync(ct);
        var opening = node.ConnectAsync("wire", ct);
        byte[] hello = [.. WireHello(3), 1, 0, 0, 0, 0, 0];
        (await wire.ReadAsync(0, 0, 0)).End(hello);
        await wire.WriteAsync(1, 0, 0, hello);
        await wire.GrantAsync(0, 1, first, 0x1000001);
        await wire.GrantAsync(0, 2, last, 0x1000010);
        (await wire.ReadAsync(16, 0, 0)).End([3, 0, 0, 0, 0, 0]);
        await wire.QueryAsync(1, 0, 3, []);
        await using var peer = await opening.WaitAsync(ct);

        var view = new ContractView(first.ContractId, default, first.Methods);
        var original = await peer.Bind(view).WaitAsync(ct);
        await peer.ReleaseBindingsAsync<IJsonQuotaProbe>(ct);
        (await wire.ReadAsync(12, 0, 0)).End(I64(0x1000010));

        // Both callers have checked the cached first grant and are waiting on the same last Bind.
        var reuse = node.ConnectAsync("wire", ct);
        (await wire.ReadAsync(2, 0, 3)).End(WireView(last.ContractId, method));
        var joined = node.ConnectAsync("wire", ct);
        Check(!reuse.IsCompleted && !joined.IsCompleted && !original.Retired, "Reuse skipped a required grant.");
        await wire.WriteAsync(13, 0, 0, I64(first.ContractId));
        await wire.WriteAsync(3, 0, 3, [.. new byte[8], .. MethodBytes(method), .. I64(0x2000010)]);
        foreach (var waiter in new[] { reuse, joined })
            await ExpectAsync<SharpLinkException>(() => waiter.WaitAsync(ct), e => e.Code == SharpLinkErrorCode.Unavailable);
        Check(original.Retired && peer.IsActive && node.RegisteredSessionCount == 1,
            "Revoking one required grant should leave the transport available for rebinding.");

        // Only the first contract needs another Bind. The last grant remains usable.
        var retry = node.ConnectAsync("wire", ct);
        await wire.GrantAsync(0, 4, first, 0x2000001);
        Check(ReferenceEquals(peer, await retry.WaitAsync(ct)), "The retry opened another session.");
        var fresh = await peer.Bind(view).WaitAsync(ct);
        var retained = await peer.Bind(new(last.ContractId, default, last.Methods)).WaitAsync(ct);
        Check(!fresh.Retired && fresh.Routes[first.Methods[0].MethodId] == 0x2000001 &&
            !retained.Retired && retained.Routes[method.MethodId] == 0x2000010, "Reuse returned a stale grant.");
    }
}
