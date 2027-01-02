using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class FailingRetirement(Exception error) : IJsonQuotaProbe, IManifestReadinessControl, IAsyncDisposable
    {
        public ValueTask<int> Hold(int id, CancellationToken cancellationToken) => new(id);
        public ValueTask<int> ChangeAsync(int phase, CancellationToken cancellationToken) => new(phase);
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

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task StopSeparatesObservationDeadlinesFromDisposalErrors(bool hosted, bool cleanupFirst)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var host = new CancellationTokenSource();
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api")
            .ConfigureRuntime(runtime => runtime.UseTimeProvider(clock)).Build();
        await node.StartAsync(ct);
        Exception failure = hosted ? new OperationCanceledException("cleanup") : new TimeoutException("cleanup");
        var owner = await node.CreateServiceAsync<IJsonQuotaProbe>(_ => new FailingRetirement(failure),
            RpcLifetime.Singleton, Expose.On("api"), ct);
        var method = node.ResolveContract(typeof(IJsonQuotaProbe)).Contract.Methods.Single().MethodId;
        await using var lease = await owner.AcquireGatewayAsync("api", method, new("active", null), ct);
        var grace = hosted ? node.Limits.CallTimeout : TimeSpan.FromSeconds(1);
        var stop = hosted ? node.StopHostedAsync(host.Token) : node.StopAsync(grace, ct);
        try
        {
            while (!clock.HasActiveTimerAt(grace.Ticks)) await Task.Delay(1, ct);
            if (cleanupFirst)
            {
                await lease.DisposeAsync();
                await ExpectAsync<Exception>(() => stop.WaitAsync(ct), e => ReferenceEquals(e, failure));
            }
            else
            {
                if (hosted) await host.CancelAsync();
                else clock.Advance(grace);
                await stop.WaitAsync(ct);
                Check(!owner.LastChange.Retirement.WhenReleased.IsCompleted, "Stop lost the held lease.");
            }
            Check(node.State == NodeState.Stopped, "Shutdown did not close admission.");
        }
        finally
        {
            await lease.DisposeAsync();
            await ExpectAsync<Exception>(() => node.DisposeAsync().AsTask().WaitAsync(ct), e => ReferenceEquals(e, failure));
        }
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

    [Test, NotInParallel]
    public async Task DeferredSessionDisposalCancellationUsesTheRetirementFailureWindow()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api").Build();
        var errors = Enumerable.Range(0, 256).Select(i => new OperationCanceledException($"recent {i}")).ToArray();
        WeakReference? first = null;
        int opened = 0;
        await using var service = await node.CreateServiceAsync<IJsonQuotaProbe>(_ =>
        {
            var index = opened++;
            if (index > errors.Length) return new QuotaProbe();
            var failure = index == 0 ? new OperationCanceledException("discarded") : errors[index - 1];
            if (index == 0) first = new(failure);
            return new FailingRetirement(failure);
        }, RpcLifetime.Session, Expose.On("api"), ct);
        await node.StartAsync(ct);
        var method = node.ResolveContract(typeof(IJsonQuotaProbe)).Contract.Methods.Single().MethodId;
        for (int i = 0; i < 258; i++)
        {
            // Reopening the same identifier is the cleanup barrier. The last
            // session is healthy and proves all 257 deferred releases exited.
            await using var lease = await ReopenAsync();
            if (i == 257) break;
            var closing = service.CloseGatewaySessionAsync("session");
            Check(closing.IsCompletedSuccessfully, "Busy gateway disposal waited for its own lease.");
            await closing;
        }
        Check(opened == 258 && first != null, "A replacement session reused a disposed service.");
        // Reopening can beat the final retirement continuation. Sweep before probing GC.
        await node.UpdateAdmissionAsync(new(4, 4, 4, 4), cancellationToken: ct);
        for (int i = 0; i < 20 && first!.IsAlive; ++i)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(10, ct);
        }
        var reclaimed = !first!.IsAlive;
        try { await ExpectAsync<AggregateException>(() => node.StopAsync(TimeSpan.FromSeconds(5), ct), HasFailures); }
        finally { await ExpectAsync<AggregateException>(() => node.DisposeAsync().AsTask(), HasFailures); }
        Check(reclaimed, "A deferred cleanup held an evicted cancellation exception.");

        bool HasFailures(AggregateException error) => error.InnerExceptions.Count == 257 &&
            errors.All(error.InnerExceptions.Contains) &&
            error.InnerExceptions.OfType<SharpLinkNode.RetirementFailureSummary>().Single().Count == 1;

        async Task<RpcServiceCall<IJsonQuotaProbe>> ReopenAsync()
        {
            while (true)
            {
                try { return await service.AcquireGatewayAsync("api", method, new("session", null), ct); }
                catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.Unavailable)
                { await Task.Yield(); }
            }
        }
    }

    [Test]
    public async Task DeferredSessionReportsBothCancellationAndSiblingFailure()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = guard.Token;
        var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api").Build();
        var cancelled = new OperationCanceledException("session disposal");
        var failed = new IOException("sibling");
        await using var a = await node.CreateServiceAsync<IJsonQuotaProbe>(_ => new FailingRetirement(cancelled),
            RpcLifetime.Session, Expose.On("api"), ct);
        await using var b = await node.CreateServiceAsync<IManifestReadinessControl>(_ => new FailingRetirement(failed),
            RpcLifetime.Session, Expose.On("api"), ct);
        await node.StartAsync(ct);
        await using var first = await a.AcquireGatewayAsync("api",
            node.ResolveContract(typeof(IJsonQuotaProbe)).Contract.Methods.Single().MethodId, new("session", null), ct);
        await using var second = await b.AcquireGatewayAsync("api",
            node.ResolveContract(typeof(IManifestReadinessControl)).Contract.Methods.Single().MethodId, new("session", null), ct);
        await a.CloseGatewaySessionAsync("session");
        await first.DisposeAsync();
        await second.DisposeAsync();
        try { await ExpectAsync<AggregateException>(() => node.StopAsync(TimeSpan.FromSeconds(5), ct), HasFailures); }
        finally { await ExpectAsync<AggregateException>(() => node.DisposeAsync().AsTask(), HasFailures); }

        bool HasFailures(AggregateException error) => error.InnerExceptions.Count == 2 &&
            error.InnerExceptions.Contains(cancelled) && error.InnerExceptions.Contains(failed);
    }
}
