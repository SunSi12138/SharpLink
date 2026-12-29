using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public partial class IntegrationBehaviorTests
{
    [Test]
    [Arguments("listener")]
    [Arguments("both")]
    [Arguments("expiry")]
    public async Task ListenerStopWaitsForReverseOneWayRetirementWithinGrace(string mode)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = guard.Token;
        var ready = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hub = new HeldPeerNotifications();
        var device = new HeldPeerNotifications();
        var clock = new ManualTimeProvider();
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseTimeProvider(clock)
            .AddService<IWirePeerProbe>(hub)
            .OnPeerConnected(peer => { ready.TrySetResult(peer); });
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseTimeProvider(new ManualTimeProvider()).UseRequestTimeout()
            .AddService<IWirePeerProbe>(device).Build();
        await client.ConnectAsync(ct);
        var peer = await ready.Task.WaitAsync(ct);
        var dialer = ReadCreditTestField<ClientConnection[]>(client, "_readyConnections").Single();
        var physical = ServerRegistryTestAccessor.ActiveConnections(server).Values.Single();
        try
        {
            await peer.GetProxy<IWirePeerProbe>().NotifyAsync(0).AsTask().WaitAsync(ct);
            await device.Entered[0].Task.WaitAsync(ct);
            if (mode == "both")
            {
                await client.GetProxy<IWirePeerProbe>().NotifyAsync(1).AsTask().WaitAsync(ct);
                await hub.Entered[1].Task.WaitAsync(ct);
            }

            var grace = TimeSpan.FromMilliseconds(2175);
            var listenerStop = server.StopAsync(grace, ct).AsTask();
            var dialerStop = Task.CompletedTask;
            if (mode == "both")
            {
                dialerStop = client.StopPeerGracefullyAsync(TimeSpan.FromSeconds(10), ct).AsTask();
                await physical.Session.PeerTransport!.GoAwayReceived.WaitAsync(ct);
                Ensure(!dialer.Session.PeerTransport!.GoAwayReceived.IsCompleted && !dialerStop.IsCompleted,
                    "the listener must finish the accepted forward notification before acknowledging GoAway");
                hub.Release[1].TrySetResult();
            }

            // At this point every local listener call is done and GoAway has
            // crossed the wire. Only the dialer's reverse handler is unfinished.
            await dialer.Session.PeerTransport!.GoAwayReceived.WaitAsync(ct);
            while (!listenerStop.IsCompleted && !clock.HasActiveTimerAt(grace.Ticks))
                await Task.Delay(1, ct);
            clock.Advance(grace - TimeSpan.FromMilliseconds(1));
            Ensure(!listenerStop.IsCompleted && !physical.SessionTask.IsCompleted &&
                   physical.ActiveCalls == 0 && peer.State == PeerSessionState.Draining &&
                   Volatile.Read(ref device.Finished) == 0,
                "listener disposed the transport before reverse OneWay retirement");

            if (mode == "expiry")
            {
                // No new grace period may start after a successful GoAway flush.
                clock.Advance(TimeSpan.FromMilliseconds(1));
                await listenerStop.WaitAsync(ct);
                Ensure(physical.SessionTask.IsCompleted && Volatile.Read(ref device.Finished) == 0,
                    "the listener must force disconnect at its original deadline");
            }
            else
            {
                device.Release[0].TrySetResult();
                await Task.WhenAll(listenerStop, dialerStop).WaitAsync(ct);
                Ensure(Volatile.Read(ref device.Finished) == 1 && (mode != "both" || Volatile.Read(ref hub.Finished) == 1),
                    "one or both accepted notifications failed to finish");
            }
        }
        finally
        {
            hub.Release[1].TrySetResult();
            device.Release[0].TrySetResult();
        }
        await client.StopAsync(ct);
        Ensure(server.Peers.ActiveSessionCount == 0 && server.ActiveCallCountForDiagnostics == 0 &&
               server.FrameworkTaskSnapshotForDiagnostics is { IsDrained: true, ActiveTasks: 0, RetainedFailures: 0 },
            "peer shutdown left listener work behind");
    }

    [Test]
    public async Task ListenerStopDrainsForwardOneWayBeforeReverseHandshakePublication()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = guard.Token;
        var authenticating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var authenticate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hub = new HeldPeerNotifications();
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .AddService<IWirePeerProbe>(hub)
            .UsePeerAuthenticator(SharpLinkAuthenticator.CreateClient(_ =>
                ValueTask.FromResult<ReadOnlyMemory<byte>>(new byte[] { 7 })))
            .EnablePeerRpc();
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseRequestTimeout().RequireContract<IWirePeerProbe>()
            .AddService<IConnectionBehaviorService>(new ConnectionBehaviorService())
            .UsePeerAuthenticator(SharpLinkAuthenticator.CreateServer(async (_, cancellation) =>
            {
                authenticating.TrySetResult();
                await authenticate.Task.WaitAsync(cancellation);
                return SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("listener"));
            })).Build();
        try
        {
            await client.ConnectAsync(ct);
            await authenticating.Task.WaitAsync(ct);
            var dialer = ReadCreditTestField<ClientConnection[]>(client, "_readyConnections").Single();
            var physical = ServerRegistryTestAccessor.ActiveConnections(server).Values.Single();
            await client.GetProxy<IWirePeerProbe>().NotifyAsync(0).AsTask().WaitAsync(ct);
            await hub.Entered[0].Task.WaitAsync(ct);
            var stop = server.StopAsync(TimeSpan.FromSeconds(10), ct).AsTask();
            Ensure(physical.PeerSession is null && physical.ActiveCalls == 1 &&
                   ReadCreditTestField<TaskCompletionSource?>(physical, "_peerOneWayDrained") is not null &&
                   !dialer.Session.PeerTransport!.GoAwayReceived.IsCompleted,
                "an unpublished reverse handshake bypassed the forward OneWay drain");
            hub.Release[0].TrySetResult();
            await dialer.Session.PeerTransport!.GoAwayReceived.WaitAsync(ct);
            authenticate.TrySetResult();
            await stop.WaitAsync(ct);
            Ensure(Volatile.Read(ref hub.Finished) == 1 && physical.ActiveCalls == 0 &&
                   server.Peers.ActiveSessionCount == 0, "handshake retirement lost an accepted notification");
        }
        finally
        {
            authenticate.TrySetResult();
            hub.Release[0].TrySetResult();
        }
    }
}
