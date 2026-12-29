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
                await server.PublishDesiredSessionAsync(new() { MaxFramePayloadBytes = 128 * 1024 },
                    SharpLinkSessionRolloutMode.RollingRefresh, ct);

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
}
