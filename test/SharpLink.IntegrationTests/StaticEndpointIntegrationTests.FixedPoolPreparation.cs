namespace SharpLink.IntegrationTests;

public sealed partial class StaticEndpointIntegrationTests
{
    [Test]
    public async Task FixedPoolPrepareShouldDrainConcurrentBindingsAndRollBackOnlyNewRoutes()
    {
        const int batchSize = 8;
        const int poolSize = 1 + batchSize + 1; // A pin, a full batch and one more unprepared Session.
        await using var server = await TcpServerScope.StartAsync();
        await using var client = SharpLinkClientBuilder.Create().DisableRequestTimeout()
            .DisableImplicitContractBinding()
            .UseTcp("127.0.0.1", server.Port)
            .UseConnectionPool(pool => pool.MinConnections = pool.MaxConnections = poolSize)
            .Build();
        await client.ConnectAsync();
        var timeout = TimeSpan.FromSeconds(4);
        var pinned = client.CreateProxy<IConnectionBehaviorService>();
        await pinned.PrepareAsync(timeout);
        var sessions = client.GetVersionConnections().Select(selector => selector.TryGetConnection(out var peer)
            ? peer.Session : throw new InvalidOperationException("Lost a Ready Session.")).ToArray();
        Ensure(sessions.Length == poolSize && sessions[0].PreparedBindingCount == 1, "the first Session owns the pin");

        var options = new RpcProxyOptions { BalancePreparedEndpoints = true };
        var balanced = client.CreateProxy<IConnectionBehaviorService>(options);
        var channel = client.CreateContractChannel(client.GetLocalContract<IConnectionBehaviorService>(), options);
        var site = (SharpLinkClient.PreparedContractSite)channel;
        var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rejection = new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "reject the first new route");
        var arrivals = 0;
        site.BeforePublishingPreparationForTests = async (ack, token) =>
        {
            if (Interlocked.Increment(ref arrivals) == batchSize)
                staged.TrySetResult();
            if (sessions[1].HasVersionSessionAuthority(ack.Authority))
            {
                await staged.Task.WaitAsync(token);
                throw rejection;
            }
            await release.Task.WaitAsync(token);
        };

        var preparing = channel.PrepareAsync(timeout).AsTask();
        try
        {
            await staged.Task.WaitAsync(timeout);
            using var impatient = new CancellationTokenSource();
            var joined = balanced.PrepareAsync(timeout, impatient.Token).AsTask();
            Ensure(!joined.IsCompleted && ((SharpLinkClient)client).ContractPrepareWaitersForDiagnostics == 2,
                "a second handle joins the staged operation");
            impatient.Cancel();
            await EnsureThrows<OperationCanceledException>(joined, "canceling one waiter");

            await WaitUntilAsync(() => server.OpenBindings == batchSize, timeout);
            Ensure(sessions[1].PreparedBindingCount == 0 && sessions[^1].ContractBindOperationForDiagnostics == 0 &&
                   !preparing.IsCompleted && await pinned.Service.PingAsync(10) == 11,
                "the rejected route is released while seven siblings are still held and the pin stays usable");
        }
        finally { release.TrySetResult(); }

        Ensure(ReferenceEquals(await EnsureThrowsSharpLink(preparing, "failed cohort"), rejection),
            "the caller sees the original rejection");
        await WaitUntilAsync(() => server.OpenBindings == 1, timeout);
        Ensure(server.OpenBindings == 1 && sessions.Skip(1).All(session => session.PreparedBindingCount == 0) &&
               sessions[^1].ContractBindOperationForDiagnostics == 0 && await pinned.Service.PingAsync(11) == 12,
            "the failed batch leaves only the original pin and never starts the next batch");

        var lastFailure = new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "reject the last batch");
        site.BeforePublishingPreparationForTests = (ack, _) => sessions[^1].HasVersionSessionAuthority(ack.Authority)
            ? ValueTask.FromException(lastFailure)
            : default;
        var late = channel.PrepareAsync(timeout).AsTask();
        Ensure(ReferenceEquals(await EnsureThrowsSharpLink(late, "failure in a later batch"), lastFailure),
            "the last batch must report its original failure");
        await WaitUntilAsync(() => server.OpenBindings == 1, timeout);
        Ensure(sessions.Skip(1).All(session => session.PreparedBindingCount == 0) &&
               sessions[^1].ContractBindOperationForDiagnostics == 1 && await pinned.Service.PingAsync(20) == 21,
            "a later failure rolls back all new routes from the earlier batch and keeps the pin");

        site.BeforePublishingPreparationForTests = null;
        await channel.PrepareAsync(timeout);
        Ensure(sessions[0].ContractBindOperationForDiagnostics == 1 && server.OpenBindings == poolSize &&
               sessions.All(session => session.PreparedBindingCount == 1) && await balanced.Service.PingAsync(12) == 13,
            "retry reuses the pin and publishes the entire pool including the last Session");
    }
}
