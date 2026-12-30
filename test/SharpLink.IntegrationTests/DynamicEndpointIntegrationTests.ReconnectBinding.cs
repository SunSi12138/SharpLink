using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class DynamicEndpointIntegrationTests
{
    [Test]
    [NotInParallel]
    [Arguments(false, true)]
    [Arguments(true, true)]
    [Arguments(false, false)]
    [Arguments(true, false)]
    public async Task UnsentCallsCrossAStagedReconnectWithinTheirOriginalBudgets(bool balanced, bool prewarm)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var cancel = new CancellationTokenSource();
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        await using var server = await TcpServerScope.StartAsync("first", clock);
        var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dial = 0;
        var builder = SharpLinkClientBuilder.Create().DisableRequestTimeout().UseTimeProvider(clock)
            .UseTcp("127.0.0.1", server.Port).UseReconnectPolicy(RefillPolicy)
            .DisableImplicitContractBinding().UseBeforeReadyPublicationTestHook(token =>
            {
                if (Interlocked.Increment(ref dial) == 1)
                    return ValueTask.CompletedTask;
                staged.TrySetResult();
                return new ValueTask(release.Task.WaitAsync(token));
            });
        if (prewarm)
            builder.RequireContract<ITestService>();
        await using var client = (SharpLinkClient)builder.Build();
        var service = client.CreateProxy<ITestService>(new RpcProxyOptions
        {
            WaitForReconnect = true,
            BalancePreparedEndpoints = balanced
        }).Service;
        var ordinary = client.CreateProxy<ITestService>(new RpcProxyOptions
        {
            BalancePreparedEndpoints = balanced
        }).Service;
        await client.ConnectAsync(ct);
        Ensure(await service.AddAsync(3, 4) == 7, "establish an initial route");
        Ensure(client.GetVersionConnections().Single().TryGetConnection(out var original), "initial connection");
        var due = clock.GetTimestamp() + RefillPolicy.InitialDelay.Ticks;
        original.Session.NotifyDisconnected();
        await WaitUntilAsync(() => clock.HasActiveTimerAt(due), TimeSpan.FromSeconds(4));

        Task<int>[] survivors;
        try
        {
            var first = service.SlowAddAsync(1, 2, cancel.Token).AsTask();
            var shortCall = service.SlowAddWithMethodTimeoutAsync(1, 2, ct).AsTask();
            survivors = Enumerable.Range(0, 8).Select(i => service.AddAsync(i, 100).AsTask()).ToArray();
            clock.Advance(RefillPolicy.InitialDelay);
            await staged.Task.WaitAsync(ct);
            // The replacement finished its handshake but is still outside the Ready pool.
            Ensure(client.ReadyConnectionCount == 0, "the replacement is still staged");
            var failure = await CaptureSharpLinkException(ordinary.AddAsync(0, 0).AsTask().WaitAsync(ct));
            Ensure(failure.Code == SharpLinkErrorCode.Unavailable, "ordinary calls remain fail-fast");
            survivors = [.. survivors, .. Enumerable.Range(8, 8).Select(i => service.AddAsync(i, 100).AsTask())];
            cancel.Cancel();
            try
            {
                _ = await first.WaitAsync(ct);
                throw new InvalidOperationException("The cancellation was ignored.");
            }
            catch (OperationCanceledException error) when (error.CancellationToken == cancel.Token) { }
            clock.Advance(TimeSpan.FromMilliseconds(99));
            var expired = await CaptureSharpLinkException(shortCall.WaitAsync(ct));
            Ensure(expired.Code == SharpLinkErrorCode.DeadlineExceeded, "the original 100 ms deadline is authoritative");
            Ensure(survivors.All(static call => !call.IsCompleted), "neither waiter affected the other sixteen");
        }
        finally { release.TrySetResult(); }

        var results = await Task.WhenAll(survivors).WaitAsync(ct);
        Ensure(results.SequenceEqual(Enumerable.Range(100, 16)), "all waiting calls dispatched after publication");
        Ensure(client.GetVersionConnections().Single().TryGetConnection(out var replacement) &&
            !ReferenceEquals(original, replacement) && replacement.Session.PreparedBindingCount == 1 &&
            replacement.Session.ContractBindOperationForDiagnostics == (prewarm ? 0UL : 1UL),
            "one shared cold Bind, or no Bind if the replacement was prewarmed");
        Ensure(client.ContractPrepareWaitersForDiagnostics == 0, "release every waiter");
    }

    [Test]
    [NotInParallel]
    public async Task ReconnectWaitRequiresAnActiveClientAndReleasesItsBoundedWaitersOnStop()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        await using var server = await TcpServerScope.StartAsync("first", clock);
        await using var client = (SharpLinkClient)SharpLinkClientBuilder.Create().DisableRequestTimeout()
            .UseTimeProvider(clock).UseTcp("127.0.0.1", server.Port).RequireContract<ITestService>().Build();
        try
        {
            _ = client.CreateProxy<ITestService>(new RpcProxyOptions
            {
                RequireExplicitPreparation = true,
                WaitForReconnect = true
            });
            throw new InvalidOperationException("Explicit preparation must reject implicit reconnect.");
        }
        catch (ArgumentException error) when (error.ParamName == "options") { }

        var service = client.CreateProxy<ITestService>(new RpcProxyOptions { WaitForReconnect = true }).Service;
        var before = await CaptureSharpLinkException(service.AddAsync(0, 0).AsTask().WaitAsync(ct));
        Ensure(before.Code == SharpLinkErrorCode.Unavailable && client.ReadyConnectionCount == 0,
            "a call must not initiate the first dial");
        await client.ConnectAsync(ct);
        Ensure(client.GetVersionConnections().Single().TryGetConnection(out var original), "initial connection");
        original.Session.NotifyDisconnected();
        var waiters = Enumerable.Range(0, 64).Select(i => service.AddAsync(i, 1).AsTask()).ToArray();
        Ensure(client.ContractPrepareWaitersForDiagnostics == 64, "bounded preparation queue");
        var full = await CaptureSharpLinkException(service.AddAsync(1, 1).AsTask().WaitAsync(ct));
        Ensure(full.Code == SharpLinkErrorCode.ResourceExhausted, "no unbounded buffering while disconnected");
        await client.StopAsync(ct);
        foreach (var call in waiters)
        {
            var failure = await CaptureSharpLinkException(call.WaitAsync(ct));
            Ensure(failure.Code == SharpLinkErrorCode.ConnectionClosed, "shutdown interrupts a reconnect wait");
        }
        Ensure(client.ContractPrepareWaitersForDiagnostics == 0, "no waiters survive shutdown");
    }
}
