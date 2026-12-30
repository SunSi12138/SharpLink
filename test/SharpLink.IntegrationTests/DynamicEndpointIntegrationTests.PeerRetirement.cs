using System.Threading.Channels;

namespace SharpLink.IntegrationTests;

public sealed partial class DynamicEndpointIntegrationTests
{
    [Test]
    [NotInParallel]
    public async Task GracefulStopJoinsAReverseCallDetachedByResolverRemoval()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = guard.Token;
        var ready = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .OnPeerConnected(peer => { ready.TrySetResult(peer); });
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = listener.Build();
        await server.StartAsync(ct);

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new ConnectionBehaviorService
        {
            SlowUnaryStarted = new(TaskCreationOptions.RunContinuationsAsynchronously),
            ContinueSlowUnary = release.Task
        };
        var resolver = new ControllableResolver(new SharpLinkEndpointSnapshot(1, [Endpoint("a", port, "east")]));
        await using var client = SharpLinkClientBuilder.Create().UseRequestTimeout()
            .UseEndpointResolver(resolver, SharpLinkTransportFactories.Sockets())
            .AddService<IConnectionBehaviorService>(service).Build();
        await client.ConnectAsync(ct);
        var peer = await ready.Task.WaitAsync(ct);
        var call = peer.GetProxy<IConnectionBehaviorService>().SlowAsync(49, ct).AsTask();
        try
        {
            await service.SlowUnaryStarted!.Task.WaitAsync(ct);
            resolver.Publish(new SharpLinkEndpointSnapshot(2, []));
            while (peer.State == PeerSessionState.Active)
                await Task.Delay(1, ct);
            var concrete = (SharpLinkClient)client;
            Ensure(concrete.ReadyConnectionCount == 0 && peer.State == PeerSessionState.Draining,
                "Expected a retiring reverse call outside the active pool.");
            var stop = client.StopPeerGracefullyAsync(TimeSpan.FromSeconds(10), ct).AsTask();
            Ensure(!concrete.FrameworkTaskSnapshotForDiagnostics.IsSealed && !call.IsCompleted,
                "Stop entered terminal cleanup before the detached peer could drain.");
            release.TrySetResult();
            Ensure(await call.WaitAsync(ct) == 49, "Detached reverse response was truncated.");
            await stop.WaitAsync(ct);
            Ensure(concrete.FrameworkTaskSnapshotForDiagnostics.IsDrained, "Retirement outlived client stop.");
        }
        finally { release.TrySetResult(); }
    }

    [Test]
    [NotInParallel]
    [Arguments("shrink")]
    [Arguments("fixed-refresh")]
    [Arguments("static-refresh")]
    [Arguments("dynamic-refresh")]
    [Arguments("fixed-stop")]
    [Arguments("static-stop")]
    [Arguments("dynamic-stop")]
    public async Task PlannedRetirementDrainsReverseCallsWhenNoForwardCallIsActive(string change)
    {
        if (change == "fixed-stop")
        {
            await VerifyInitialPeerRollbackAsync(parallel: false, stopping: true);
            await VerifyInitialPeerRollbackAsync(parallel: true, stopping: true);
            await VerifyInitialPeerRollbackAsync(parallel: true, stopping: false);
            await VerifyInitialPeerRollbackAsync(parallel: true, stopping: true, beforePoolStop: true);
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var connected = Channel.CreateUnbounded<IPeerSession>();
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .OnPeerConnected(peer => { connected.Writer.TryWrite(peer); });
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = listener.Build();
        await server.StartAsync(ct);

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new ConnectionBehaviorService { ContinueSlowUnary = release.Task };
        var builder = SharpLinkClientBuilder.Create().UseRequestTimeout()
            .AddService<IConnectionBehaviorService>(service);
        if (change is "shrink" or "fixed-refresh" or "fixed-stop")
        {
            builder.UseTcp("127.0.0.1", port).UseConnectionPool(options =>
            {
                options.MaxConnections = 2;
                options.MinConnections = 2;
            });
        }
        else
        {
            // Give the same listener two distinct endpoint identities so its desired
            // session publication rolls both physical connections in this topology.
            var endpoints = new[] { Endpoint("a", port, "east"), Endpoint("b", port, "west") };
            if (change is "dynamic-refresh" or "dynamic-stop")
                builder.UseEndpointResolver(new ControllableResolver(new SharpLinkEndpointSnapshot(1, endpoints)),
                    SharpLinkTransportFactories.Sockets());
            else
                builder.UseEndpoints(endpoints, SharpLinkTransportFactories.Sockets());
            builder.UseCluster(options =>
            {
                options.MinReadyEndpoints = 2;
                options.MaxConnections = 2;
                options.MaxConnectionsPerEndpoint = 1;
            });
        }

        await using var client = builder.Build();
        await client.ConnectAsync(ct);
        var a = await connected.Reader.ReadAsync(ct);
        var b = await connected.Reader.ReadAsync(ct);
        Ensure(a.SessionId != b.SessionId, "Expected two distinct physical sessions.");
        var calls = new Task<int>[2];
        try
        {
            // Both handlers must be inside the application before the cut. Whichever
            // session a resize chooses has an outstanding reverse response to deliver.
            for (var i = 0; i < calls.Length; i++)
            {
                var entered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                service.SlowUnaryStarted = entered;
                var proxy = (i == 0 ? a : b).GetProxy<IConnectionBehaviorService>();
                calls[i] = proxy.SlowAsync(100 + i, ct).AsTask();
                if (await Task.WhenAny(entered.Task, calls[i]).WaitAsync(ct) == calls[i])
                    await calls[i];
                Ensure(!calls[i].IsCompleted, "The reverse handler did not suspend.");
            }

            if (change.EndsWith("-stop", StringComparison.Ordinal))
            {
                var stop = client.StopPeerGracefullyAsync(TimeSpan.FromSeconds(10), ct).AsTask();
                while (a.State == PeerSessionState.Active || b.State == PeerSessionState.Active)
                    await Task.Delay(1, ct);
                Ensure(a.State == PeerSessionState.Draining && b.State == PeerSessionState.Draining &&
                    !stop.IsCompleted && calls.All(static call => !call.IsCompleted),
                    "Shutdown must notify both sessions before waiting for either one.");
                release.TrySetResult();
                var drained = await Task.WhenAll(calls).WaitAsync(ct);
                Ensure(drained.SequenceEqual(new[] { 100, 101 }), "A retiring session lost its reverse response.");
                await stop.WaitAsync(ct);
                while (a.State != PeerSessionState.Closed || b.State != PeerSessionState.Closed)
                    await Task.Delay(1, ct);
                Ensure(!connected.Reader.TryRead(out _), "Shutdown triggered replacement dials.");
                return;
            }

            if (change == "shrink")
                Ensure(client.UpdateFixedConnectionPoolSizing(1, 1).Succeeded, "Pool shrink was rejected.");
            else
                (await server.TryPublishDesiredSessionAsync(new() { MaxFramePayloadBytes = 128 * 1024 },
                    SharpLinkSessionRolloutMode.RollingRefresh, ct)).RequirePublished();

            while (a.State == PeerSessionState.Active && b.State == PeerSessionState.Active)
                await Task.Delay(5, ct);
            Ensure((a.State == PeerSessionState.Draining || b.State == PeerSessionState.Draining) &&
                calls.All(static call => !call.IsCompleted), "Retirement interrupted a running reverse call.");
        }
        finally
        {
            release.TrySetResult();
        }

        var replies = await Task.WhenAll(calls).WaitAsync(ct);
        Ensure(replies.SequenceEqual(new[] { 100, 101 }), "A reverse response was lost or misdirected.");
        var expected = change == "shrink" ? 1 : 2;
        while (server.Peers.ActiveSessionCount != expected ||
               ServerRegistryTestAccessor.ActiveConnectionCount((SharpLinkServer)server) != expected ||
               (change == "shrink"
                   ? (a.State == PeerSessionState.Closed) == (b.State == PeerSessionState.Closed)
                   : a.State != PeerSessionState.Closed || b.State != PeerSessionState.Closed))
            await Task.Delay(5, ct);

        var current = change == "shrink"
            ? (a.State == PeerSessionState.Active ? a : b)
            : await connected.Reader.ReadAsync(ct);
        Ensure(await current.GetProxy<IConnectionBehaviorService>().PingAsync(41) == 42,
            "The surviving or replacement peer could not accept a new reverse call.");
    }

    private static async Task VerifyInitialPeerRollbackAsync(bool parallel, bool stopping, bool beforePoolStop = false)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = guard.Token;
        var ready = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new SharpLinkException(SharpLinkErrorCode.Unavailable, "Second dial failed.");
        var arrivals = 0;
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .OnPeerConnected(peer => { ready.TrySetResult(peer); });
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = listener.Build();
        await server.StartAsync(ct);
        var device = new ConnectionBehaviorService
        {
            SlowUnaryStarted = new(TaskCreationOptions.RunContinuationsAsynchronously),
            ContinueSlowUnary = release.Task
        };
        await using var client = (SharpLinkClient)SharpLinkClientBuilder.Create()
            .UseTcp("127.0.0.1", port).UseRequestTimeout()
            .UseConnectionPool(options =>
            {
                options.MinConnections = options.MaxConnections = 2;
                options.MaxConcurrentInitialConnections = parallel ? 2 : 1;
            })
            .UseBeforeReadyPublicationTestHook(async token =>
            {
                if (Interlocked.Increment(ref arrivals) != 2)
                    return;
                staged.TrySetResult();
                await fail.Task.WaitAsync(token);
                if (!beforePoolStop)
                    throw failure;
            })
            .AddService<IConnectionBehaviorService>(device).Build();

        var connect = client.ConnectAsync(ct).AsTask();
        using var resume = new ManualResetEventSlim();
        Task blocker = Task.CompletedTask;
        Task<int>? call = null;
        try
        {
            // The first member is independently usable during the second dial.
            await staged.Task.WaitAsync(ct);
            var peer = await ready.Task.WaitAsync(ct);
            var pair = await PeerFlowPair.CaptureAsync(client, peer, ct);
            var first = pair.Forward.Client;
            Ensure(!connect.IsCompleted && client.ReadyConnectionCount == 1, "expected a partially built pool");
            Task stop = Task.CompletedTask;
            if (stopping)
            {
                call = peer.GetProxy<IConnectionBehaviorService>().SlowAsync(73, ct).AsTask();
                await device.SlowUnaryStarted!.Task.WaitAsync(ct);
                var grace = TimeSpan.FromSeconds(12);
                if (beforePoolStop)
                {
                    // Stop closes admission before acquiring the registry gate.
                    // Let the second dial return normally in exactly that interval.
                    var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    blocker = Task.Run(() =>
                    {
                        lock (RegistryGate(Registry(client)))
                        {
                            held.TrySetResult();
                            resume.Wait(ct);
                        }
                    }, ct);
                    await held.Task.WaitAsync(ct);
                    stop = Task.Run(async () => await client.StopPeerGracefullyAsync(grace, ct), ct);
                    while (Volatile.Read(ref StopStarted(client)) == 0)
                        await Task.Delay(1, ct);
                    Ensure(!Volatile.Read(ref PoolStopping(client)), "stop passed the held registry gate");
                }
                else
                {
                    stop = client.StopPeerGracefullyAsync(grace, ct).AsTask();
                    await pair.Forward.Server.Session.PeerTransport!.GoAwayReceived.WaitAsync(ct);
                }
            }

            fail.TrySetResult();
            try
            {
                await connect.WaitAsync(ct);
                throw new InvalidOperationException("The failed initial pool was published.");
            }
            catch (SharpLinkException error) when (beforePoolStop
                ? error.Code == SharpLinkErrorCode.ConnectionClosed : ReferenceEquals(error, failure))
            { }

            if (call is not null)
            {
                if (beforePoolStop)
                {
                    Ensure(!Volatile.Read(ref PoolStopping(client)) && first.Session.IsConnected &&
                           !call.IsCompleted && !stop.IsCompleted,
                        "rollback lost the first peer between stop admission and the pool snapshot");
                    resume.Set();
                    await pair.Forward.Server.Session.PeerTransport!.GoAwayReceived.WaitAsync(ct);
                }
                Ensure(first.State == ClientConnectionState.Draining && first.Session.IsConnected &&
                       !call.IsCompleted && !stop.IsCompleted,
                    "initial rollback disposed a connection already owned by graceful stop");
                release.TrySetResult();
                Ensure(await call.WaitAsync(ct) == 73, "initial rollback cut off the accepted reverse reply");
                await stop.WaitAsync(ct);
            }
            Ensure(first.Session.LifetimeToken.IsCancellationRequested && client.ReadyConnectionCount == 0,
                "the owner of the failed pool must release its successful member");
            await client.StopAsync(ct);
            Ensure(client.FrameworkTaskSnapshotForDiagnostics is { IsDrained: true, RetainedFailures: 0 },
                "failed initial pool retained a background task");
        }
        finally
        {
            resume.Set();
            fail.TrySetResult();
            release.TrySetResult();
            await blocker.WaitAsync(ct);
            if (call is not null)
                await ((Task)call).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_assemblyRegistry")]
    private static extern ref ClientAssemblyRegistry Registry(SharpLinkClient client);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_gate")]
    private static extern ref Lock RegistryGate(ClientAssemblyRegistry registry);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_stopStarted")]
    private static extern ref int StopStarted(SharpLinkClient client);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_poolStopping")]
    private static extern ref bool PoolStopping(SharpLinkClient client);
}
