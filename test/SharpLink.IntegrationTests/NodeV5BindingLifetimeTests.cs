using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task RetiringAnOutstandingBindReleasesItsLateGrantExactlyOnce(bool invalidated)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var requests = new Pipe();
        var replies = new Pipe();
        await using var remote = new DrainPipe(replies, requests);
        await using var node = SharpLinkNode.CreateBuilder()
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(requests, replies)))
            .AllowAnonymous("wire").UseLimits(new() { MaxRoutes = 5 }).Build();
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var contract = node.ResolveContract(typeof(INodeV5Counter)).Contract;
        var method = contract.Methods[0];
        var view = new ContractView(contract.ContractId, default, contract.Methods);
        var transaction = 1L;

        BoundRoutes? old = null;
        if (invalidated)
        {
            // The previous generation had a live, narrower view. Its publisher
            // has already returned that slot before sending Invalidate.
            var earlier = peer.Bind(new(contract.ContractId, default, [method]));
            (await wire.ReadAsync(2, 0, transaction)).End(WireView(contract.ContractId, method));
            await wire.WriteAsync(3, 0, transaction++, [.. new byte[8], .. MethodBytes(method), .. I64(0x1000001)]);
            old = await earlier.WaitAsync(ct);
        }

        var late = peer.Bind(view);
        Check(ReferenceEquals(late, peer.Bind(view)), "Concurrent prepares did not share the transaction.");
        (await wire.ReadAsync(2, 0, transaction)).End(WireView(contract.ContractId, contract.Methods.ToArray()));
        Task? releasing = null;
        if (invalidated)
        {
            await wire.WriteAsync(13, 0, 0, I64(contract.ContractId));
            await wire.WriteAsync(14, 1, 1, [42]);
            (await wire.ReadAsync(15, 1, 1)).End([42]);
            Check(old!.Retired, "Invalidation missed the previous grant.");
        }
        else
        {
            releasing = peer.ReleaseBindingsAsync<INodeV5Counter>(ct).AsTask();
            Check(!releasing.IsCompleted, "Release ignored its in-flight transaction.");
        }

        // These routes were issued after the old grant was retired. No later
        // Prepare can use them, but the publisher still charges their slots.
        var grant = new List<byte>(new byte[8]);
        var expected = new List<byte>();
        long slot = 0x2000001;
        foreach (var entry in contract.Methods)
        {
            grant.AddRange(MethodBytes(entry));
            var key = I64(slot++);
            grant.AddRange(key);
            expected.AddRange(key);
        }
        await wire.WriteAsync(3, 0, transaction++, grant.ToArray());
        Check((await late.WaitAsync(ct)).Retired, "A discarded view became eligible for a call.");
        (await wire.ReadAsync(12, 0, 0)).End(expected.ToArray());
        if (releasing != null) await releasing.WaitAsync(ct);

        // Any duplicate Release would be read in place of the next Bind.
        await peer.ReleaseBindingsAsync<INodeV5Counter>(ct);
        var rebound = peer.Bind(view);
        await wire.GrantAsync(0, transaction, contract, 0x3000001);
        var ready = await rebound.WaitAsync(ct);
        Check(peer.IsActive && !ready.Retired && ready.Routes[method.MethodId] == 0x3000001,
            "The replacement generation did not become eligible.");
    }

    [Test]
    public async Task WithdrawingARequiredBindingObserverLeavesTheSharedExchangeIntact()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var observer = new CancellationTokenSource();
        var requests = new Pipe();
        var replies = new Pipe();
        await using var remote = new DrainPipe(replies, requests);
        await using var node = SharpLinkNode.CreateBuilder()
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(requests, replies)))
            .AllowAnonymous("wire").Build();
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var contract = node.ResolveContract(typeof(INodeV5Counter)).Contract;
        var required = new[] { typeof(INodeV5Counter) };
        var withdrawn = peer.VerifyRequiredAsync(required, observer.Token);
        (await wire.ReadAsync(2, 0, 1)).End(WireView(contract.ContractId, contract.Methods.ToArray()));
        var joined = peer.VerifyRequiredAsync(required, ct);
        await observer.CancelAsync();
        await ExpectAsync<OperationCanceledException>(() => withdrawn.WaitAsync(ct),
            error => error.CancellationToken == observer.Token);
        Check(!joined.IsCompleted, "Cancellation terminated another binding observer.");
        await wire.WriteAsync(3, 0, 1, [14, 0, 0, 0, 0, 0, 0, 0]);
        await ExpectAsync<SharpLinkException>(() => joined.WaitAsync(ct),
            error => error.Code == SharpLinkErrorCode.NotFound);
        var recovered = peer.VerifyRequiredAsync(required, ct);
        await wire.GrantAsync(0, 2, contract, 0x1000001);
        Check(ReferenceEquals(peer, await recovered.WaitAsync(ct)), "A retry returned another session.");
    }
}
