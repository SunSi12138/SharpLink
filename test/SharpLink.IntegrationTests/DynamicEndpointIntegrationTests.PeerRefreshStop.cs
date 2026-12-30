using System.Threading.Channels;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class DynamicEndpointIntegrationTests
{
    [Test]
    [NotInParallel]
    [Arguments("fixed")]
    [Arguments("static")]
    [Arguments("dynamic")]
    public async Task GracefulStopOwnsRefreshSourceWhenItsLastForwardCallFinishes(string topology)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var peers = Channel.CreateUnbounded<IPeerSession>();
        var forwardGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reverseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hub = HeldService(forwardGate.Task);
        var device = HeldService(reverseGate.Task);
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .AddService<IConnectionBehaviorService>(hub)
            .OnPeerConnected(peer => { peers.Writer.TryWrite(peer); });
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = listener.Build();
        await server.StartAsync(ct);
        var builder = SharpLinkClientBuilder.Create().UseRequestTimeout().UseTimeProvider(clock)
            .AddService<IConnectionBehaviorService>(device);
        if (topology == "fixed")
            builder.UseTcp("127.0.0.1", port);
        else
        {
            // Two identities force the static cluster path. Keep one live
            // socket so the first forward call is pinned to the original.
            var endpoints = new[] { Endpoint("a", port, "east"), Endpoint("b", port, "west") };
            if (topology == "dynamic")
                builder.UseEndpointResolver(new ControllableResolver(new SharpLinkEndpointSnapshot(1, endpoints)),
                    SharpLinkTransportFactories.Sockets());
            else
                builder.UseEndpoints(endpoints, SharpLinkTransportFactories.Sockets());
            builder.UseCluster(options =>
            {
                options.MinReadyEndpoints = 1;
                options.MaxConnections = 1;
                options.MaxConnectionsPerEndpoint = 1;
            });
        }

        await using var client = builder.Build();
        var concrete = (SharpLinkClient)client;
        await client.ConnectAsync(ct);
        var original = await peers.Reader.ReadAsync(ct);
        var forward = topology == "fixed" ? client.GetProxy<IConnectionBehaviorService>()
            : (await PrepareBalancedProxyAsync(client)).Service;
        var cut = new TaskCompletionSource<ClientConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        concrete._afterSessionRefreshCutPublicationTestHook = (source, _) => cut.TrySetResult(source);
        concrete._beforeSessionRefreshWorkerReleaseTestHook = () => refreshed.TrySetResult();
        try
        {
            var toHub = forward.SlowAsync(101, ct).AsTask();
            var toDevice = original.GetProxy<IConnectionBehaviorService>().SlowAsync(102, ct).AsTask();
            await Task.WhenAll(hub.SlowUnaryStarted!.Task, device.SlowUnaryStarted!.Task).WaitAsync(ct);
            (await server.TryPublishDesiredSessionAsync(new() { MaxFramePayloadBytes = 128 * 1024 },
                SharpLinkSessionRolloutMode.RollingRefresh, ct)).RequirePublished();
            var source = await cut.Task.WaitAsync(ct);
            await refreshed.Task.WaitAsync(ct);
            var replacement = await peers.Reader.ReadAsync(ct);
            Ensure(original.SessionId != replacement.SessionId && source.HasPlannedSessionRefreshRetirement &&
                   source.ActiveCallCount == 1 && original.State == PeerSessionState.Active,
                "Refresh must commit while the original socket is still serving both directions.");

            var stop = client.StopPeerGracefullyAsync(TimeSpan.FromSeconds(10), ct).AsTask();
            while (original.State == PeerSessionState.Active)
                await Task.Delay(1, ct);
            Ensure(original.State == PeerSessionState.Draining && source.State == ClientConnectionState.Draining &&
                   !stop.IsCompleted && !toDevice.IsCompleted, "Stop must own the refresh source before release.");
            forwardGate.TrySetResult();
            Ensure(await toHub.WaitAsync(ct) == 101, "The source lost its final forward response.");

            // The idle callback clears this flag inside the topology gate. Taking
            // the same gate for the snapshot joins the entire retirement decision,
            // even if the thread pool has yet to start a competing cleanup task.
            while (source.HasPlannedSessionRefreshRetirement)
                await Task.Delay(1, ct);
            var owned = concrete.CaptureSupportSnapshot(new()).Topology;
            Ensure(owned.TotalConnections == 2 && owned.Connections.All(static item =>
                   item.State == SharpLinkSupportConnectionState.Draining && item.ActiveCalls == 0),
                "The refresh callback detached a socket from the graceful stop snapshot.");
            Ensure(clock.HasActiveTimerAt(TimeSpan.FromSeconds(10).Ticks) &&
                   !clock.HasActiveTimerAt(TimeSpan.FromSeconds(5).Ticks),
                "A second retirement timer competed with the explicit stop deadline.");

            clock.Advance(TimeSpan.FromSeconds(7));
            Ensure(!stop.IsCompleted && !toDevice.IsCompleted && original.State == PeerSessionState.Draining,
                "The default five-second retirement limit interrupted the explicit ten-second grace.");
            reverseGate.TrySetResult();
            Ensure(await toDevice.WaitAsync(ct) == 102, "The original socket lost the delayed reverse response.");
            await stop.WaitAsync(ct);
            Ensure(concrete.FrameworkTaskSnapshotForDiagnostics is { IsDrained: true, ActiveTasks: 0, RetainedFailures: 0 }
                && concrete.CaptureSupportSnapshot(new()).Topology.TotalConnections == 0,
                "Refresh or shutdown retained a connection or background task.");
        }
        finally
        {
            concrete._afterSessionRefreshCutPublicationTestHook = null;
            concrete._beforeSessionRefreshWorkerReleaseTestHook = null;
            forwardGate.TrySetResult();
            reverseGate.TrySetResult();
        }

        static ConnectionBehaviorService HeldService(Task gate) => new()
        {
            SlowUnaryStarted = new(TaskCreationOptions.RunContinuationsAsynchronously),
            ContinueSlowUnary = gate
        };
    }
}
