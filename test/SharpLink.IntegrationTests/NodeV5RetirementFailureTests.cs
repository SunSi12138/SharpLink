namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class FailingRetirement(IOException error) : IJsonQuotaProbe, IAsyncDisposable
    {
        public ValueTask<int> Hold(int id, CancellationToken cancellationToken) => new(id);
        public ValueTask DisposeAsync() => ValueTask.FromException(error);
    }

    [Test]
    public async Task SingleRetirementFailureIsStillTheOriginalStopAndDisposalError()
    {
        var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api").Build();
        await node.StartAsync();
        var error = new IOException("failed");
        var owner = await node.CreateServiceAsync<IJsonQuotaProbe>(_ => new FailingRetirement(error),
            RpcLifetime.Singleton, Expose.On("api"));
        var method = node.ResolveContract(typeof(IJsonQuotaProbe)).Contract.Methods.Single().MethodId;
        await (await owner.AcquireGatewayAsync("api", method, new("active", null), default)).DisposeAsync();
        await ExpectAsync<IOException>(() => owner.DisposeAsync().AsTask(), e => ReferenceEquals(e, error));
        try { await ExpectAsync<IOException>(() => node.StopAsync(TimeSpan.FromSeconds(5)), e => ReferenceEquals(e, error)); }
        finally { await ExpectAsync<IOException>(() => node.DisposeAsync().AsTask(), e => ReferenceEquals(e, error)); }
    }

    [Test, NotInParallel]
    public async Task RetirementOverflowKeepsRecentFailuresAndJoinsOutstandingCleanup()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api").Build();
        await node.StartAsync(ct);
        var method = node.ResolveContract(typeof(IJsonQuotaProbe)).Contract.Methods.Single().MethodId;
        var pending = new IOException("pending");
        var retiring = await Register(pending);
        await using var held = await retiring.AcquireGatewayAsync("api", method, new("held", null), ct);
        var displaced = await retiring.RemoveServiceAsync(cancellationToken: ct);

        // One discarded receipt and one externally held receipt both leave the node history.
        var first = await Withdraw(new IOException("discarded"));
        var weak = new WeakReference(first.Retirement.WhenReleased.Exception!.InnerException!);
        first = null!;
        var saved = new IOException("held receipt");
        var receipt = await Withdraw(saved);
        var recent = Enumerable.Range(0, 256).Select(i => new IOException($"recent {i}")).ToArray();
        foreach (var error in recent) await Withdraw(error);
        Check(node.GetChange(receipt.OperationId) == null && !displaced.Retirement.WhenReleased.IsCompleted,
            "History eviction lost a physical tail or retained an old receipt.");
        await ExpectAsync<IOException>(() => receipt.Retirement.WaitAsync(ct), error => ReferenceEquals(error, saved));
        for (int i = 0; i < 20 && weak.IsAlive; ++i)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(10, ct);
        }
        var reclaimed = !weak.IsAlive;

        var stopping = new IOException("stop");
        var current = await Register(stopping);
        await (await current.AcquireGatewayAsync("api", method, new("current", null), ct)).DisposeAsync();
        var stop = node.StopAsync(TimeSpan.FromSeconds(10), ct);
        Check(!stop.IsCompleted, "Overflow let shutdown skip the displaced lease.");
        await held.DisposeAsync();
        try { await ExpectAsync<AggregateException>(() => stop, HasFailures); }
        finally { await ExpectAsync<AggregateException>(() => node.DisposeAsync().AsTask(), HasFailures); }
        Check(reclaimed, "An evicted retirement error was still rooted by the node.");
        await ExpectAsync<IOException>(() => retiring.DisposeAsync().AsTask(), error => ReferenceEquals(error, pending));
        await ExpectAsync<IOException>(() => current.DisposeAsync().AsTask(), error => ReferenceEquals(error, stopping));

        bool HasFailures(AggregateException error) =>
            error.InnerExceptions.Count == 259 && error.InnerExceptions.Contains(pending) &&
            error.InnerExceptions.Contains(stopping) && recent.All(error.InnerExceptions.Contains) &&
            error.InnerExceptions.Single(e => e is not IOException).Message == "2 earlier retirement failures omitted.";

        ValueTask<RpcService<IJsonQuotaProbe>> Register(IOException failure) =>
            node.CreateServiceAsync<IJsonQuotaProbe>(_ => new FailingRetirement(failure), RpcLifetime.Singleton, Expose.On("api"), ct);

        async Task<ChangeReceipt> Withdraw(IOException failure)
        {
            var owner = await Register(failure);
            await using var lease = await owner.AcquireGatewayAsync("api", method, new("active", null), ct);
            var removed = await owner.RemoveServiceAsync(cancellationToken: ct);
            await lease.DisposeAsync();
            await ExpectAsync<IOException>(() => removed.Retirement.WaitAsync(ct), e => ReferenceEquals(e, failure));
            return removed;
        }
    }
}
