using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class DynamicEndpointIntegrationTests
{
    // The optional probe has a descriptor but no service. Explicit declarations
    // replace the implicit manifest, so each tested contract starts unbound.
    private static SharpLinkClientBuilder CreateColdBindingClient() =>
        SharpLinkClientBuilder.Create().DisableRequestTimeout().RegisterContract<IMissingLifetimeProbe>();

    [Test]
    [NotInParallel]
    [Arguments("unary")]
    [Arguments("one-way")]
    [Arguments("one-way-input")]
    [Arguments("client-stream")]
    [Arguments("server-stream")]
    [Arguments("duplex")]
    public async Task FirstGeneratedCallShouldBindOnlyAtDispatch(string shape)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = guard.Token;
        await using var server = await TcpServerScope.StartAsync("first");
        await using var client = CreateColdBindingClient()
            .UseTcp("127.0.0.1", server.Port).Build();
        await client.ConnectAsync(ct);
        var service = client.GetProxy<ICompressionService>();
        var inputs = 0;
        Ensure(server.OpenBindings == 0, "creating an undeclared proxy must stay local");
        switch (shape)
        {
            case "unary":
                Ensure(await service.EchoBytesAsync([42]).AsTask().WaitAsync(ct) is [42], "unary response");
                break;
            case "one-way":
            case "one-way-input":
                CompressionService.ResetOneWay();
                var sent = shape == "one-way"
                    ? service.NotifyBytesAsync([42])
                    : service.NotifyStreamBytesAsync(Input());
                await sent.AsTask().WaitAsync(ct);
                Ensure(await CompressionService.WaitForOneWayAsync().WaitAsync(ct) == 1, "one-way dispatch");
                break;
            case "client-stream":
                Ensure(await service.UploadBytesAsync(Input()).AsTask().WaitAsync(ct) == 1, "upload response");
                break;
            case "server-stream":
            case "duplex":
                var output = shape == "server-stream"
                    ? service.DownloadBytesAsync(1, 1)
                    : service.DuplexBytesAsync(Input());
                await using (var reader = output.GetAsyncEnumerator(ct))
                {
                    Ensure(server.OpenBindings == 0 && inputs == 0, "only first MoveNext may bind and start input");
                    Ensure(await reader.MoveNextAsync().AsTask().WaitAsync(ct) && reader.Current is [42],
                        "first output item");
                    Ensure(!await reader.MoveNextAsync().AsTask().WaitAsync(ct), "normal stream completion");
                }
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(shape));
        }
        Ensure(inputs == (shape is "duplex" or "client-stream" or "one-way-input" ? 1 : 0),
            "only input-bearing calls enumerate one producer");
        Ensure(server.OpenBindings == 1, "the first call installed exactly one binding");
        var proxy = client.CreateProxy<ICompressionService>();
        var prepare = proxy.PrepareAsync(TimeSpan.FromSeconds(2), ct);
        Ensure(prepare.IsCompletedSuccessfully, "explicit preparation reuses the first call's route synchronously");
        await prepare;
        Ensure(await proxy.Service.EchoBytesAsync([7]).AsTask().WaitAsync(ct) is [7] && server.OpenBindings == 1,
            "another handle reuses the published route");

        async IAsyncEnumerable<byte[]> Input()
        {
            Interlocked.Increment(ref inputs);
            await Task.Yield();
            yield return [42];
        }
    }

    [Test]
    [NotInParallel]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task DeferredOutputSelectsTheReplacementSessionOnFirstRead(bool duplex, bool prewarm)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        await using var server = await TcpServerScope.StartAsync("first");
        var builder = SharpLinkClientBuilder.Create().DisableRequestTimeout().DisableImplicitContractBinding()
            .UseTcp("127.0.0.1", server.Port).UseReconnectPolicy(RefillPolicy)
            .UseConnectionPool(pool => pool.MinConnections = pool.MaxConnections = 1);
        if (prewarm)
            builder.RequireContract<ICompressionService>();
        await using var client = builder.Build();
        var service = client.GetProxy<ICompressionService>();
        var strict = client.CreateProxy<ICompressionService>(new RpcProxyOptions { RequireExplicitPreparation = true });
        await client.ConnectAsync(ct);
        Ensure(await service.EchoBytesAsync([7]).AsTask().WaitAsync(ct) is [7], "warm the original pinned site");
        Ensure(client.GetVersionConnections().Single().TryGetConnection(out var original), "original session");
        var inputs = 0;
        await using var automaticReader = Output(service).GetAsyncEnumerator(ct);
        await using var strictReader = Output(strict.Service).GetAsyncEnumerator(ct);

        // Neither stream has started. Force retirement synchronously and wait for a
        // different physical connection before either enumerator is allowed to read.
        original.Session.NotifyDisconnected();
        await client.WaitForReadinessAsync(1, ct);
        Ensure(client.GetVersionConnections().Single().TryGetConnection(out var replacement) &&
               !ReferenceEquals(original.Session, replacement.Session), "a replacement session is ready");
        var session = replacement.Session;
        Ensure(session.PreparedBindingCount == (prewarm ? 1 : 0) && session.ContractBindOperationForDiagnostics == 0,
            "only the required contract can receive a handshake grant");
        try
        {
            await strictReader.MoveNextAsync().AsTask().WaitAsync(ct);
            throw new InvalidOperationException("The explicit receiver followed a reconnect without preparation.");
        }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.Unavailable) { }
        if (prewarm)
            Ensure(await service.EchoBytesAsync([8]).AsTask().WaitAsync(ct) is [8], "reuse the new handshake grant");
        Ensure(session.ContractBindOperationForDiagnostics == 0 && inputs == 0,
            "no implicit bind or input production before the automatic reader starts");
        Ensure(await automaticReader.MoveNextAsync().AsTask().WaitAsync(ct) && automaticReader.Current is [42],
            "first read dispatches on the replacement");
        Ensure(!await automaticReader.MoveNextAsync().AsTask().WaitAsync(ct), "normal completion");
        Ensure(session.ContractBindOperationForDiagnostics == (prewarm ? 0UL : 1UL) &&
               session.PreparedBindingCount == 1 && inputs == (duplex ? 1 : 0),
            "the replacement reuses an existing site or binds once and starts only its own producer");

        IAsyncEnumerable<byte[]> Output(ICompressionService receiver)
            => duplex ? receiver.DuplexBytesAsync(Input()) : receiver.DownloadBytesAsync(1, 1);

        async IAsyncEnumerable<byte[]> Input()
        {
            Interlocked.Increment(ref inputs);
            await Task.Yield();
            yield return [42];
        }
    }

    [Test]
    [NotInParallel]
    public async Task ConcurrentFirstCallsShareOneBindAndKeepTheirOwnDeadlines()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var cancelFirst = CancellationTokenSource.CreateLinkedTokenSource(guard.Token);
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        await using var server = await TcpServerScope.StartAsync("first", clock);
        await using var client = CreateColdBindingClient().UseTimeProvider(clock)
            .UseTcp("127.0.0.1", server.Port).Build();
        await client.ConnectAsync(ct);
        var implementation = (SharpLinkClient)client;
        var channel = client.CreateContractChannel(client.GetLocalContract<ITestService>());
        var site = (SharpLinkClient.PreparedContractSite)channel;
        var loaded = SharpLinkAssemblyManifestLoader.TryLoad(typeof(ITestService).Assembly, out var manifest);
        Ensure(loaded.Succeeded, "load the generated test contract");
        var contract = manifest!.Contracts.Single(c => c.ContractType == typeof(ITestService));
        var leader = (ITestService)contract.ProxyFactory(channel,
            RpcGeneratedCodecResolver.GetProvider(channel.RuntimeContext, typeof(ITestService).Assembly));
        var service = client.GetProxy<ITestService>();
        var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        site.BeforePublishingPreparationForTests = (_, token) =>
        {
            staged.TrySetResult();
            return new ValueTask(release.Task.WaitAsync(token));
        };
        var first = leader.SlowAddAsync(1, 2, cancelFirst.Token).AsTask();
        Task<int>[] survivors;
        try
        {
            await staged.Task.WaitAsync(ct);
            var shortCall = service.SlowAddWithMethodTimeoutAsync(1, 2, ct).AsTask();
            survivors = Enumerable.Range(0, 14).Select(i => service.AddAsync(i, 100).AsTask()).ToArray();
            Ensure(implementation.ContractPrepareWaitersForDiagnostics == 16 && server.OpenBindings == 1,
                "all sixteen first calls joined the same held physical bind");
            cancelFirst.Cancel();
            try
            {
                _ = await first.WaitAsync(ct);
                throw new InvalidOperationException("The first caller ignored cancellation.");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            clock.Advance(TimeSpan.FromMilliseconds(101));
            try
            {
                _ = await shortCall.WaitAsync(ct);
                throw new InvalidOperationException("The short method deadline did not cover binding.");
            }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.DeadlineExceeded) { }
            Ensure(implementation.ContractPrepareWaitersForDiagnostics == 14 &&
                   survivors.All(call => !call.IsCompleted), "cancellation and deadline only release their own waiters");
        }
        finally
        {
            site.BeforePublishingPreparationForTests = null;
            release.TrySetResult();
        }
        var replies = await Task.WhenAll(survivors).WaitAsync(ct);
        Ensure(replies.SequenceEqual(Enumerable.Range(100, 14)) && implementation.ContractPrepareWaitersForDiagnostics == 0,
            "the surviving calls use the shared result");
        Ensure(client.GetVersionConnections().Single().TryGetConnection(out var peer) &&
            peer.Session.ContractBindOperationForDiagnostics == 1, "only one Bind was sent");
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BalancedFirstCallBindsStaticAndResolvedEndpoints(bool resolved)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = guard.Token;
        await using var first = await TcpServerScope.StartAsync("first");
        await using var second = await TcpServerScope.StartAsync("second");
        var endpoints = new[] { Endpoint("first", first.Port, "blue"), Endpoint("second", second.Port, "green") };
        var builder = CreateColdBindingClient();
        if (resolved)
            builder.UseEndpointResolver(new ControllableResolver(new SharpLinkEndpointSnapshot(1, endpoints)),
                SharpLinkTransportFactories.Sockets());
        else
            builder.UseEndpoints(endpoints, SharpLinkTransportFactories.Sockets());
        await using var client = builder.UseCluster(options =>
        {
            options.MinReadyEndpoints = 2;
            options.MaxConnections = 2;
            options.MaxConnectionsPerEndpoint = 1;
        }).Build();
        var proxy = client.CreateProxy<IConnectionBehaviorService>(new RpcProxyOptions { BalancePreparedEndpoints = true });
        await client.ConnectAsync(ct);
        await client.WaitForReadinessAsync(2, ct);
        Ensure(first.OpenBindings == 0 && second.OpenBindings == 0, "neither endpoint was prebound");
        Ensure(await proxy.Service.PingAsync(41).AsTask().WaitAsync(ct) == 42 &&
               first.OpenBindings == 1 && second.OpenBindings == 1, "first remote call prepares both ready endpoints");
    }

    [Test]
    [NotInParallel]
    public async Task ReadinessGateWarmsSharedRoutesWithoutDispatch()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = guard.Token;
        await using var server = await TcpServerScope.StartAsync("first");
        await using var client = CreateColdBindingClient()
            .UseTcp("127.0.0.1", server.Port).Build();
        await client.ConnectAsync(ct);
        var options = new RpcProxyOptions { RequireExplicitPreparation = true };
        var strict = client.CreateProxy<IConnectionBehaviorService>(options);
        try
        {
            _ = await strict.Service.PingAsync(1).AsTask().WaitAsync(ct);
            throw new InvalidOperationException("Strict mode implicitly acquired a route.");
        }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.Unavailable) { }
        Ensure(server.OpenBindings == 0, "strict mode rejected before binding");
        await client.WaitForContractsReadyAsync([typeof(IConnectionBehaviorService), typeof(ITestService)],
            TimeSpan.FromSeconds(4), ct);
        Ensure(server.OpenBindings == 2 && await strict.Service.PingAsync(41).AsTask().WaitAsync(ct) == 42,
            "readiness installs both routes before the first strict call");
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DisposingColdStreamCancelsOnlyItsBindingWait(bool duplex)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = guard.Token;
        await using var server = await TcpServerScope.StartAsync("first");
        await using var client = CreateColdBindingClient()
            .UseTcp("127.0.0.1", server.Port).Build();
        await client.ConnectAsync(ct);
        var channel = client.CreateContractChannel(client.GetLocalContract<ICompressionService>());
        var site = (SharpLinkClient.PreparedContractSite)channel;
        var loaded = SharpLinkAssemblyManifestLoader.TryLoad(typeof(ICompressionService).Assembly, out var manifest);
        Ensure(loaded.Succeeded, "load the generated streaming contract");
        var contract = manifest!.Contracts.Single(c => c.ContractType == typeof(ICompressionService));
        var service = (ICompressionService)contract.ProxyFactory(channel,
            RpcGeneratedCodecResolver.GetProvider(channel.RuntimeContext, typeof(ICompressionService).Assembly));
        var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        site.BeforePublishingPreparationForTests = (_, token) =>
        {
            staged.TrySetResult();
            return new ValueTask(release.Task.WaitAsync(token));
        };

        var inputs = 0;
        var output = duplex ? service.DuplexBytesAsync(Input()) : service.DownloadBytesAsync(1, 1);
        await using var reader = output.GetAsyncEnumerator(ct);
        var move = reader.MoveNextAsync().AsTask();
        Task<byte[]> survivor;
        try
        {
            await staged.Task.WaitAsync(ct);
            survivor = service.EchoBytesAsync([7]).AsTask();
            Ensure(((SharpLinkClient)client).ContractPrepareWaitersForDiagnostics == 2, "both wait on one binding");
            await reader.DisposeAsync().AsTask().WaitAsync(ct);
            try
            {
                _ = await move.WaitAsync(ct);
                throw new InvalidOperationException("The canceled stream dispatched after disposal.");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            Ensure(((SharpLinkClient)client).ContractPrepareWaitersForDiagnostics == 1 && inputs == 0 &&
                   !survivor.IsCompleted, "closing a waiting stream does not start input or stop the shared bind");
        }
        finally
        {
            site.BeforePublishingPreparationForTests = null;
            release.TrySetResult();
        }
        Ensure(await survivor.WaitAsync(ct) is [7] && server.OpenBindings == 1,
            "the unary caller still receives its reply through the original binding");

        async IAsyncEnumerable<byte[]> Input()
        {
            Interlocked.Increment(ref inputs);
            await Task.Yield();
            yield return [42];
        }
    }
}
