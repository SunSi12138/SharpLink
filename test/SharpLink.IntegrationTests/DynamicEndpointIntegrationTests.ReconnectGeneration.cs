using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class DynamicEndpointIntegrationTests
{
    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DefaultPinnedLeaderCanUseAnAlreadyReadyReplacementWithinItsOriginalBudget(bool expire)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var closeStream = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new JsonGateway();
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback).UseTimeProvider(clock)
            .ReplaceService<IConnectionBehaviorService>(new ConnectionBehaviorService { ContinueSlowRange = closeStream.Task })
            .ReplaceService<IJsonGateway>(gateway);
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = listener.Build();
        await server.StartAsync(ct);
        await using var client = (SharpLinkClient)SharpLinkClientBuilder.Create().DisableRequestTimeout()
            .UseTimeProvider(clock).UseTcp("127.0.0.1", port).RequireContract<IConnectionBehaviorService>().Build();
        await client.ConnectAsync(ct);
        await using var stream = client.GetProxy<IConnectionBehaviorService>()
            .SlowRangeAsync(2, 0, ct).GetAsyncEnumerator(ct);
        Ensure(await stream.MoveNextAsync() && stream.Current == 0, "stream pinned on the source");
        Ensure(client.GetVersionConnections().Single().TryGetConnection(out var source), "source session");
        if (expire)
            client.UpdateRequestTimeout(TimeSpan.FromMilliseconds(100)).RequirePublished();

        var oldStaged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var newStaged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseNew = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proxy = client.CreateProxy<IJsonGateway>();
        var receipts = 0;
        ((SharpLinkClient.PreparedContractSite)proxy.Channel).BeforePublishingPreparationForTests = (_, token) =>
        {
            var original = Interlocked.Increment(ref receipts) == 1;
            (original ? oldStaged : newStaged).TrySetResult();
            return new ValueTask((original ? releaseOld : releaseNew).Task.WaitAsync(token));
        };
        try
        {
            var first = proxy.Service.AddAsync(20, 22).AsTask();
            await oldStaged.Task.WaitAsync(ct);
            var explicitPrepare = proxy.PrepareAsync(TimeSpan.FromSeconds(5), ct).AsTask();
            (await server.TryPublishDesiredSessionAsync(new() { MaxFramePayloadBytes = 128 * 1024 },
                SharpLinkSessionRolloutMode.RollingRefresh, ct)).RequirePublished();
            await WaitUntilAsync(() => client.GetVersionConnections().Any(selector =>
                selector.TryGetConnection(out var peer) && !ReferenceEquals(peer, source)), TimeSpan.FromSeconds(5));
            Ensure(client.GetVersionConnections().Single().TryGetConnection(out var replacement) &&
                !source.CanAcceptCalls && source.Session.IsConnected, "the old session is still serving its stream");
            clock.Advance(TimeSpan.FromMilliseconds(60));
            releaseOld.TrySetResult();
            Ensure((await CaptureSharpLinkException(explicitPrepare.WaitAsync(ct))).Code == SharpLinkErrorCode.Unavailable,
                "explicit Prepare remains attached to its original session");
            await Task.WhenAny(first, newStaged.Task).WaitAsync(ct);
            Ensure(newStaged.Task.IsCompletedSuccessfully && !first.IsCompleted && gateway.AddCalls == 0,
                "the automatic leader selected the replacement before dispatch");
            if (expire)
            {
                clock.Advance(TimeSpan.FromMilliseconds(41));
                Ensure((await CaptureSharpLinkException(first.WaitAsync(ct))).Code == SharpLinkErrorCode.DeadlineExceeded,
                    "binding twice shares the initial 100 ms deadline");
            }
            releaseNew.TrySetResult();
            if (!expire)
                Ensure(await first.WaitAsync(ct) == 42, "the original unsent call completes");
            await proxy.PrepareAsync(TimeSpan.FromSeconds(5), ct);
            Ensure(gateway.AddCalls == (expire ? 0 : 1) && source.Session.ContractBindOperationForDiagnostics == 1 &&
                replacement.Session.ContractBindOperationForDiagnostics == 1 && client.ContractPrepareWaitersForDiagnostics == 0,
                "one Bind per session and no replay or late dispatch");
        }
        finally
        {
            releaseOld.TrySetResult();
            releaseNew.TrySetResult();
            closeStream.TrySetResult();
        }
        Ensure(await stream.MoveNextAsync() && stream.Current == 1 && !await stream.MoveNextAsync(),
            "the original stream completes independently");
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public Task FirstCallUsesReadyReplacementAfterOverlappingCohortRollsBack(bool balanced)
        => CheckOverlappingCohortAsync(balanced, beforeRefresh: false, leader: false);

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public Task UnsentBalancedCallResamplesAfterItsOriginalCohortLosesAMember(bool leader)
        => CheckOverlappingCohortAsync(balanced: true, beforeRefresh: true, leader);

    private static async Task CheckOverlappingCohortAsync(bool balanced, bool beforeRefresh, bool leader)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var closeStream = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new JsonGateway();
        await using var stable = await TcpServerScope.StartAsync("a", clock);
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback).UseTimeProvider(clock)
            .ReplaceService<IConnectionBehaviorService>(new ConnectionBehaviorService { ContinueSlowRange = closeStream.Task })
            .ReplaceService<IJsonGateway>(gateway);
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = listener.Build();
        await server.StartAsync(ct);
        await using var client = (SharpLinkClient)SharpLinkClientBuilder.Create().DisableRequestTimeout()
            .UseTimeProvider(clock).RequireContract<IConnectionBehaviorService>()
            .UseEndpoints([Endpoint("a", stable.Port, "blue"), Endpoint("b", port, "green")],
                SharpLinkTransportFactories.Sockets())
            .UseEndpointSelector(new IdSelector("b"))
            .UseCluster(options =>
            {
                options.MinReadyEndpoints = 2;
                options.MaxConnections = 2;
                options.MaxConnectionsPerEndpoint = 1;
            }).Build();
        await client.ConnectAsync(ct);
        await client.WaitForReadinessAsync(2, ct);
        var peers = client.GetVersionConnections();
        Ensure(peers.Single(p => p.EndpointId == "a").TryGetConnection(out var survivor), "stable session");
        Ensure(peers.Single(p => p.EndpointId == "b").TryGetConnection(out var source), "source session");
        var initialBindings = survivor.Session.PreparedBindingCount;
        await using var stream = client.GetProxy<IConnectionBehaviorService>()
            .SlowRangeAsync(2, 0, ct).GetAsyncEnumerator(ct);
        Ensure(await stream.MoveNextAsync() && stream.Current == 0, "stream pinned on the source");

        var old = client.CreateProxy<IJsonGateway>(new RpcProxyOptions
        {
            BalancePreparedEndpoints = true,
            RequireExplicitPreparation = !leader
        });
        var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var receipts = 0;
        ((SharpLinkClient.PreparedContractSite)old.Channel).BeforePublishingPreparationForTests = (_, token) =>
        {
            if (Interlocked.Increment(ref receipts) != 2)
                return ValueTask.CompletedTask;
            staged.TrySetResult();
            return new ValueTask(release.Task.WaitAsync(token));
        };
        try
        {
            // Leader and follower share one physical preparation. Only the
            // automatic call may resample after the original snapshot retires.
            var service = balanced
                ? client.CreateProxy<IJsonGateway>(new RpcProxyOptions { BalancePreparedEndpoints = true }).Service
                : client.GetProxy<IJsonGateway>();
            var first = leader ? old.Service.AddAsync(20, 22).AsTask() : null;
            var original = old.PrepareAsync(TimeSpan.FromSeconds(5), ct).AsTask();
            await staged.Task.WaitAsync(ct);
            if (beforeRefresh)
            {
                first ??= service.AddAsync(20, 22).AsTask();
                Ensure(client.ContractPrepareWaitersForDiagnostics == 2 && !first.IsCompleted,
                    "both callers are waiting on the original cohort");
            }
            (await server.TryPublishDesiredSessionAsync(new() { MaxFramePayloadBytes = 128 * 1024 },
                SharpLinkSessionRolloutMode.RollingRefresh, ct)).RequirePublished();
            await WaitUntilAsync(() => client.GetVersionConnections().Any(p => p.EndpointId == "b" &&
                p.TryGetConnection(out var peer) && !ReferenceEquals(peer, source)), TimeSpan.FromSeconds(5));
            var current = client.GetVersionConnections();
            Ensure(current.Single(p => p.EndpointId == "a").TryGetConnection(out var same) &&
                ReferenceEquals(survivor, same), "the old and new cohorts share one session");
            Ensure(current.Single(p => p.EndpointId == "b").TryGetConnection(out var replacement) &&
                !source.CanAcceptCalls && source.Session.IsConnected, "only the stream keeps the old session alive");

            first ??= service.AddAsync(20, 22).AsTask();
            Ensure(client.ContractPrepareWaitersForDiagnostics == 2 && !first.IsCompleted &&
                replacement.Session.ContractBindOperationForDiagnostics == 0, "the caller waits for rollback");
            release.TrySetResult();
            var failure = await CaptureSharpLinkException(original.WaitAsync(ct));
            Ensure(failure.Code == SharpLinkErrorCode.Unavailable, "explicit preparation retains its original selection");
            Ensure(await first.WaitAsync(ct) == 42 && gateway.AddCalls == 1, "one dispatch on the replacement");
            Ensure(survivor.Session.PreparedBindingCount == initialBindings + (balanced ? 1 : 0) &&
                replacement.Session.ContractBindOperationForDiagnostics == 1 &&
                client.ContractPrepareWaitersForDiagnostics == 0, "only the new selection retains grants");
        }
        finally
        {
            release.TrySetResult();
            closeStream.TrySetResult();
        }
        Ensure(await stream.MoveNextAsync() && stream.Current == 1 && !await stream.MoveNextAsync(),
            "the original stream survives cohort rollback");
    }

    [Test]
    [NotInParallel]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task ReplacementBindIsIndependentOfAnUnpublishedReceiptOnTheRetiringSession(
        bool oldBalanced, bool newBalanced)
    {
        await CheckReplacementBindAsync(oldBalanced, newBalanced, waitForReconnect: false);
        await CheckReplacementBindAsync(oldBalanced, newBalanced, waitForReconnect: true);
    }

    private static async Task CheckReplacementBindAsync(bool oldBalanced, bool newBalanced, bool waitForReconnect)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var closeStream = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback).UseTimeProvider(clock)
            .ReplaceService<IConnectionBehaviorService>(new ConnectionBehaviorService { ContinueSlowRange = closeStream.Task });
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = listener.Build();
        await server.StartAsync(ct);
        await using var client = (SharpLinkClient)SharpLinkClientBuilder.Create().DisableRequestTimeout()
            .UseTimeProvider(clock).UseTcp("127.0.0.1", port).RequireContract<IConnectionBehaviorService>().Build();
        await client.ConnectAsync(ct);

        // Pin the old connection with a different contract, so its Bind cannot be
        // cancelled by socket teardown as soon as the refresh commits.
        await using var stream = client.GetProxy<IConnectionBehaviorService>()
            .SlowRangeAsync(2, 0, ct).GetAsyncEnumerator(ct);
        Ensure(await stream.MoveNextAsync() && stream.Current == 0, "stream pinned on the source");
        Ensure(client.GetVersionConnections().Single().TryGetConnection(out var source), "source session");
        var old = client.CreateProxy<ITestService>(new RpcProxyOptions
        {
            BalancePreparedEndpoints = oldBalanced,
            RequireExplicitPreparation = true
        });
        var oldStaged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var newStaged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseNew = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ((SharpLinkClient.PreparedContractSite)old.Channel).BeforePublishingPreparationForTests = (_, token) =>
        {
            oldStaged.TrySetResult();
            return new ValueTask(releaseOld.Task.WaitAsync(token));
        };

        ITestService service;
        if (waitForReconnect)
        {
            var current = client.CreateProxy<ITestService>(new RpcProxyOptions
            {
                BalancePreparedEndpoints = newBalanced,
                WaitForReconnect = true
            });
            ((SharpLinkClient.PreparedContractSite)current.Channel).BeforePublishingPreparationForTests = (_, token) =>
            {
                newStaged.TrySetResult();
                return new ValueTask(releaseNew.Task.WaitAsync(token));
            };
            service = current.Service;
        }
        else
            service = newBalanced
                ? client.CreateProxy<ITestService>(new RpcProxyOptions { BalancePreparedEndpoints = true }).Service
                : client.GetProxy<ITestService>();

        try
        {
            var original = old.PrepareAsync(TimeSpan.FromSeconds(5), ct).AsTask();
            await oldStaged.Task.WaitAsync(ct);
            (await server.TryPublishDesiredSessionAsync(new() { MaxFramePayloadBytes = 128 * 1024 },
                SharpLinkSessionRolloutMode.RollingRefresh, ct)).RequirePublished();
            await WaitUntilAsync(() => client.GetVersionConnections().Any(selector =>
                selector.TryGetConnection(out var peer) && !ReferenceEquals(peer, source)), TimeSpan.FromSeconds(5));
            Ensure(client.GetVersionConnections().Single().TryGetConnection(out var replacement) &&
                !source.CanAcceptCalls && source.Session.IsConnected && source.PendingCalls.ActiveCount == 1,
                "the source remains connected solely for its original stream");

            // The default call has no deadline and must select the already Ready
            // replacement even while the old receipt is still unpublished.
            var first = service.AddAsync(20, 22).AsTask();
            if (waitForReconnect)
            {
                await newStaged.Task.WaitAsync(ct);
                Ensure(!first.IsCompleted, "the replacement bind is suspended");
            }
            else
            {
                // Publish B before the late receipt from A. The old continuation
                // must leave the replacement available to the next callers.
                Ensure(await first.WaitAsync(ct) == 42, "the replacement publishes independently");
            }
            Ensure(!original.IsCompleted, "the old preparation is still suspended");
            releaseOld.TrySetResult();
            var retired = await CaptureSharpLinkException(original.WaitAsync(ct));
            Ensure(retired.Code == SharpLinkErrorCode.Unavailable, "explicit Prepare remains bound to its original selection");

            // Followers must reuse B whether its preparation is pending or published.
            var followers = Enumerable.Range(0, 15).Select(i => service.AddAsync(i, 10).AsTask()).ToArray();
            if (waitForReconnect)
            {
                var shortCall = service.SlowAddWithMethodTimeoutAsync(1, 2, ct).AsTask();
                clock.Advance(TimeSpan.FromMilliseconds(101));
                Ensure((await CaptureSharpLinkException(shortCall.WaitAsync(ct))).Code == SharpLinkErrorCode.DeadlineExceeded,
                    "joining the new operation preserves each deadline");
                releaseNew.TrySetResult();
            }
            Ensure(await first.WaitAsync(ct) == 42 &&
                (await Task.WhenAll(followers).WaitAsync(ct)).SequenceEqual(Enumerable.Range(10, 15)),
                "all surviving calls use the replacement");
            Ensure(source.Session.ContractBindOperationForDiagnostics == 1 &&
                replacement.Session.ContractBindOperationForDiagnostics == 1 &&
                client.ContractPrepareWaitersForDiagnostics == 0, "one Bind on each physical session");
        }
        finally
        {
            releaseOld.TrySetResult();
            releaseNew.TrySetResult();
            closeStream.TrySetResult();
        }

        Ensure(await stream.MoveNextAsync() && stream.Current == 1 && !await stream.MoveNextAsync(),
            "replacement binding leaves the original stream intact");
    }
}
