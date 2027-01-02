namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test, MatrixDataSource]
    public async Task DistinctFactoriesCannotOwnTheSameDisposable(
        [Matrix(RpcLifetime.Singleton, RpcLifetime.Session, RpcLifetime.Call)] RpcLifetime lifetime,
        [Matrix(false, true)] bool retired)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        await using var first = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api").Build();
        await using var second = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api").Build();
        var original = new Counter(2);
        var replacement = new Counter(3);
        var candidate = original;
        await using var owner = await first.CreateServiceAsync<INodeV5Counter>(_ => original, RpcLifetime.Singleton, Expose.On("api"), ct);
        await using var other = await second.CreateServiceAsync<INodeV5Counter>(_ => candidate, lifetime, Expose.On("api"), ct);
        await Task.WhenAll(first.StartAsync(ct), second.StartAsync(ct));
        var contract = first.ResolveContract(typeof(INodeV5Counter)).Contract;
        var method = contract.Methods.Single(m => m.Name == nameof(INodeV5Counter.Add)).MethodId;
        await using (var call = await owner.AcquireGatewayAsync("api", method, new("a", null), ct))
            Check(ReferenceEquals(call.Instance, original), "The first factory returned another instance.");
        if (retired) await owner.DisposeAsync();
        Check(original.Released == (retired ? 1 : 0), "The original singleton had an unexpected release count.");

        // A losing activation must return its own scope and lease, without
        // disposing the other factory's object or poisoning its own lazy cache.
        await ExpectAsync<InvalidOperationException>(async () =>
        {
            await using var duplicate = await other.AcquireGatewayAsync("api", method, new("b", null), ct);
        }, e => e is not ObjectDisposedException);
        Check(original.Released == (retired ? 1 : 0) && second.AdmissionSnapshot.Active == 0,
            "Rejection leaked a lease or disposed the original instance.");
        candidate = replacement;
        await using (var retry = await other.AcquireGatewayAsync("api", method, new("b", null), ct))
            Check(ReferenceEquals(retry.Instance, replacement) && await retry.Instance.Add(39, ct) == 42,
                "An activation failure was cached.");
        await other.CloseGatewaySessionAsync("b");
        await other.DisposeAsync();
        if (!retired)
        {
            await using var existing = await owner.AcquireGatewayAsync("api", method, new("a", null), ct);
            Check(original.Released == 0 && await existing.Instance.Add(40, ct) == 42,
                "Closing the second registration invalidated the first singleton.");
        }
        await owner.DisposeAsync();
        Check(original.Released == 1 && replacement.Released == 1, "A factory-owned instance was not released exactly once.");
    }

    [Test]
    public async Task BorrowedInstanceCanBeSharedByUnrelatedNodes()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var borrowed = new Counter(2);
        for (int i = 0; i < 2; ++i)
        {
            await using var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api").Build();
            await using var service = await node.CreateServiceAsync<INodeV5Counter>(borrowed, Expose.On("api"), ct);
            await node.StartAsync(ct);
            var method = node.ResolveContract(typeof(INodeV5Counter)).Contract.Methods.Single(m => m.Name == "Add");
            await using var call = await service.AcquireGatewayAsync("api", method.MethodId, new("a", null), ct);
            Check(ReferenceEquals(call.Instance, borrowed), "The borrowed instance was not reused.");
        }
        Check(borrowed.Released == 0, "A node disposed the caller's instance.");
        await borrowed.DisposeAsync();
        Check(borrowed.Released == 1, "The caller could not dispose its own instance.");
    }
}
