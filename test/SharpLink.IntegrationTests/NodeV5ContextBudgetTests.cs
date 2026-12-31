namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class SnapshotShell : IRpcSizedCodecSnapshot { }

    [Test]
    [Arguments(0)]
    [Arguments(1024 * 1024)]
    public async Task TwoNodesAndThreeBidirectionalSessionsShareOneSnapshotBudget(int budget)
    {
        const int fieldBytes = 256 * 1024;
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        using var runtime = new SharpLinkRuntimeContextBuilder().Configure(o => o.MaxPooledDtoSnapshotBytes = budget).Build();
        var pipe = "n5-snapshots-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().UseRuntimeContext(runtime)
            .ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var client = SharpLinkNode.CreateBuilder().UseRuntimeContext(runtime)
            .DialPipe("hub", pipe).AllowAnonymous("hub").Build();
        using var left = server.RuntimeContext.CreateModuleProvider();
        using var right = client.RuntimeContext.CreateModuleProvider();
        var root = ((IRpcSnapshotPoolProvider)runtime.Codecs).SnapshotPools;
        var first = RpcGeneratedSnapshotPool.Create(left, fieldBytes);
        var second = RpcGeneratedSnapshotPool.Create(right, fieldBytes);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int active = 0;
        async ValueTask<int> UseSnapshot(RpcGeneratedSnapshotPool? pool, int value, CancellationToken token)
        {
            var shell = pool?.TryRent() ?? new SnapshotShell();
            if (Interlocked.Increment(ref active) == 6) reached.TrySetResult();
            try { await reached.Task.WaitAsync(token); }
            finally
            {
                Interlocked.Decrement(ref active);
                pool?.Return(shell);
            }
            return value;
        }
        await using var forward = await server.CreateServiceAsync<INodeV5Counter>(
            new Counter(1) { Nested = (x, token) => UseSnapshot(first, x, token) }, Expose.On("api"), ct);
        await using var reverse = await client.CreateServiceAsync<INodeV5Counter>(
            new Counter(2) { Nested = (x, token) => UseSnapshot(second, x, token) }, Expose.On("hub"), ct);
        runtime.Dispose();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var clients = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => client.OpenSessionAsync("hub", ct)));
        while (server.Peers.Sessions.Count < 3) await Task.Delay(1, ct);
        var calls = clients.Select(p => p.GetProxy<INodeV5Counter>().Add(41, ct).AsTask())
            .Concat(server.Peers.Sessions.Select(p => p.GetProxy<INodeV5Counter>().Add(40, ct).AsTask()));
        Check((await Task.WhenAll(calls)).All(value => value == 42) && active == 0, "Bidirectional wave failed.");
        if (budget == 0)
        {
            Check(root == null && first == null && second == null, "Disabled retention allocated a module pool.");
            return;
        }
        // Activation is non-blocking. Re-offer sequentially to fill slots dropped
        // by racing first returns before checking the exact shared ceiling.
        for (int i = 0; i < 3; ++i)
        {
            first!.Return(new SnapshotShell());
            second!.Return(new SnapshotShell());
        }
        var remaining = root!.Remaining;
        var borrowed = new List<IRpcSizedCodecSnapshot>();
        foreach (var pool in new[] { first, second })
            while (pool!.TryRent() is { } shell) borrowed.Add(shell);
        Check(borrowed.Count == 3, "Six live snapshots may retain only three idle shells in 1 MiB.");
        Check(root.Remaining - remaining == borrowed.Count * (fieldBytes + 32), "Rented shells remained charged.");
        left.Dispose();
        right.Dispose();
        first!.Return(borrowed[0]);
        Check(root.Remaining == budget && first.TryRent() == null, "Module retirement or a late return leaked capacity.");
    }
}
