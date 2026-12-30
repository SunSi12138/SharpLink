using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public partial class IntegrationBehaviorTests
{
    [Test]
    public async Task DialerGoAwayWaitsForAlreadyEnteredForwardOneWayHandlers()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = guard.Token;
        var ready = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new HeldPeerNotifications();
        var device = new HeldPeerNotifications();
        foreach (var signal in device.Release)
            signal.TrySetResult();
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .AddService<IWirePeerProbe>(service)
            .OnPeerConnected(ready.CapturePeer);
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)listener.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseRequestTimeout().AddService<IWirePeerProbe>(device).Build();
        await client.ConnectAsync(ct);
        var peer = await ready.Task.WaitAsync(ct);
        var dialer = ReadCreditTestField<ClientConnection[]>(client, "_readyConnections").Single();
        var physical = ServerRegistryTestAccessor.ActiveConnections(server).Values.Single();
        var forward = client.GetProxy<IWirePeerProbe>();
        var cached = peer.GetProxy<IWirePeerProbe>();
        await cached.NotifyAsync(0).AsTask().WaitAsync(ct);
        await device.Entered[0].Task.WaitAsync(ct);
        try
        {
            // Local OneWay completion remains independent of remote business completion.
            await forward.NotifyAsync(0).AsTask().WaitAsync(ct);
            await forward.NotifyAsync(1).AsTask().WaitAsync(ct);
            await Task.WhenAll(service.Entered.Select(signal => signal.Task)).WaitAsync(ct);
            Ensure(dialer.ActiveCallCount == 0 && physical.ActiveCalls == 2, "unexpected OneWay ownership");

            var stop = Task.CompletedTask;
            await WithPeerDrainHeldAsync(peer, ct, async () =>
            {
                stop = client.StopPeerGracefullyAsync(TimeSpan.FromSeconds(10), ct).AsTask();
                await physical.Session.PeerTransport!.GoAwayReceived.WaitAsync(ct);
                Ensure(physical.LifecycleState == ServerConnectionLifecycleState.Ready && !stop.IsCompleted,
                    "the asynchronous listener reply escaped its gate");
                Ensure(peer.State == PeerSessionState.Draining &&
                       !server.Peers.TryGetSessionById(peer.SessionId, out _) && server.Peers.ActiveSessionCount == 0,
                    "the reverse reader left a sealed session available for new calls");
                try
                {
                    await cached.NotifyAsync(1).AsTask().WaitAsync(ct);
                    throw new InvalidOperationException("A cached reverse OneWay succeeded after receiving GoAway.");
                }
                catch (SharpLinkException error) when (error.Code is SharpLinkErrorCode.ConnectionClosed or
                    SharpLinkErrorCode.Unavailable or SharpLinkErrorCode.FailedPrecondition)
                { }
                Ensure(!device.Entered[1].Task.IsCompleted, "A rejected reverse notification reached the handler.");
            });
            while (!stop.IsCompleted && ReadCreditTestField<TaskCompletionSource?>(physical, "_peerOneWayDrained") is null)
                await Task.Delay(1, ct);
            Ensure(!stop.IsCompleted && peer.State == PeerSessionState.Draining,
                "the dialer retired a socket with only forward OneWay handlers active");
            service.Release[1].TrySetResult();
            while (physical.ActiveCalls == 2)
                await Task.Delay(1, ct);
            Ensure(physical.ActiveCalls == 1 && !dialer.Session.PeerTransport!.GoAwayReceived.IsCompleted,
                "the first local completion released the entire OneWay drain");
            service.Release[0].TrySetResult();
            await stop.WaitAsync(ct);
            Ensure(dialer.Session.PeerTransport!.GoAwayReceived.IsCompletedSuccessfully &&
                   physical.ActiveCalls == 0 && Volatile.Read(ref service.Finished) == 2,
                "shutdown did not wait for both notifications and the listener's GoAway");
        }
        finally
        {
            foreach (var signal in service.Release)
                signal.TrySetResult();
        }
        await server.StopAsync(TimeSpan.FromSeconds(5), ct);
        Ensure(server.Peers.ActiveSessionCount == 0 && server.ActiveCallCountForDiagnostics == 0,
            "forward notifications retained a peer or physical permit");
    }

    [Test]
    public async Task DialerGoAwayBeforeRegistrationStillDrainsForwardOneWay()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = guard.Token;
        var ready = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hub = new HeldPeerNotifications();
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .AddService<IWirePeerProbe>(hub).OnPeerConnected(ready.CapturePeer);
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)listener.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseRequestTimeout().AddService<IWirePeerProbe>(new HeldPeerNotifications()).Build();
        var stop = Task.CompletedTask;
        Task? acknowledgement = null;
        try
        {
            await WithPeerGateHeldAsync(RegistryGate((SharpLinkPeerRegistry)server.Peers), ct, async () =>
            {
                await client.ConnectAsync(ct);
                var physical = ServerRegistryTestAccessor.ActiveConnections(server).Values.Single();
                while (physical.PeerSession is null)
                    await Task.Delay(1, ct);
                await client.GetProxy<IWirePeerProbe>().NotifyAsync(0).AsTask().WaitAsync(ct);
                await hub.Entered[0].Task.WaitAsync(ct);
                var dialer = ReadCreditTestField<ClientConnection[]>(client, "_readyConnections").Single();
                acknowledgement = dialer.Session.PeerTransport!.GoAwayReceived;
                stop = client.StopPeerGracefullyAsync(TimeSpan.FromSeconds(10), ct).AsTask();
                await physical.Session.PeerTransport!.GoAwayReceived.WaitAsync(ct);
                Ensure(physical.PeerSession?.State == PeerSessionState.Draining && !ready.Task.IsCompleted,
                    "a sealed session remained eligible before registration");
            });
            var owner = ServerRegistryTestAccessor.ActiveConnections(server).Values.Single();
            while (!stop.IsCompleted && ReadCreditTestField<TaskCompletionSource?>(owner, "_peerOneWayDrained") is null)
                await Task.Delay(1, ct);
            Ensure(!stop.IsCompleted && owner.ActiveCalls == 1 && acknowledgement?.IsCompleted == false &&
                   !ready.Task.IsCompleted,
                "losing registration skipped the forward drain or announced the retiring session");
            hub.Release[0].TrySetResult();
            await stop.WaitAsync(ct);
            await server.StopAsync(TimeSpan.FromSeconds(5), ct);
            Ensure(Volatile.Read(ref hub.Finished) == 1 && acknowledgement?.IsCompletedSuccessfully == true &&
                   !ready.Task.IsCompleted && server.Peers.ActiveSessionCount == 0,
                "registration during retirement lost the accepted notification, skipped GoAway or published a peer");
        }
        finally { hub.Release[0].TrySetResult(); }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_gate")]
    private static extern ref Lock RegistryGate(SharpLinkPeerRegistry registry);

    internal static Task WithPeerDrainHeldAsync(IPeerSession peer, CancellationToken ct, Func<Task> exercise)
    {
        var attachment = ReadCreditTestField<object>(peer, "_attachment");
        return WithPeerGateHeldAsync(ReadCreditTestField<Lock>(attachment, "DrainGate"), ct, exercise);
    }

    // Freeze the listener while the independent reverse reader processes GoAway.
    private static async Task WithPeerGateHeldAsync(Lock gate, CancellationToken ct, Func<Task> exercise)
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var blocker = Task.Run(() =>
        {
            lock (gate)
            {
                held.TrySetResult();
                resume.Wait(ct);
            }
        }, ct);
        try
        {
            await held.Task.WaitAsync(ct);
            await exercise();
        }
        finally
        {
            resume.Set();
            await blocker.WaitAsync(ct);
        }
    }

    internal sealed class HeldPeerNotifications : IWirePeerProbe
    {
        internal readonly TaskCompletionSource[] Entered = [Signal(), Signal()];
        internal readonly TaskCompletionSource[] Release = [Signal(), Signal()];
        internal int Finished;
        private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask NotifyAsync(int value)
        {
            Entered[value].TrySetResult();
            await Release[value].Task.ConfigureAwait(false);
            Interlocked.Increment(ref Finished);
        }

        public ValueTask<string> BounceAsync(SharpLinkCallContextValue context = default)
            => throw new NotSupportedException();

        public ValueTask<int> SumAsync(IAsyncEnumerable<byte[]> left, IAsyncEnumerable<byte[]> right,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    [Test]
    public async Task DialerGraceDrainsOutboundOnlyWhenPeerRpcWasNotNegotiated()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new ConnectionBehaviorService
        {
            SlowUnaryStarted = new(TaskCreationOptions.RunContinuationsAsynchronously),
            ContinueSlowUnary = release.Task
        };
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .AddService<IConnectionBehaviorService>(service);
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = listener.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseRequestTimeout().AddService<IConnectionBehaviorService>(new ConnectionBehaviorService()).Build();
        await client.ConnectAsync(ct);
        var connection = ReadCreditTestField<ClientConnection[]>(client, "_readyConnections").Single();
        Ensure(connection.Session.PeerTransport is null, "peer mode requires mutual opt-in");
        var pending = client.GetProxy<IConnectionBehaviorService>().SlowAsync(41, ct).AsTask();
        try
        {
            await service.SlowUnaryStarted!.Task.WaitAsync(ct);
            var stop = client.StopPeerGracefullyAsync(TimeSpan.FromSeconds(10), ct).AsTask();
            Ensure(!stop.IsCompleted && !connection.CanAcceptCalls, "forward admission did not close");
            release.TrySetResult();
            Ensure(await pending.WaitAsync(ct) == 41, "lost the legacy listener's accepted reply");
            await stop.WaitAsync(ct);
        }
        finally { release.TrySetResult(); }
    }

    [Test]
    [Arguments("dialer")]
    [Arguments("both")]
    [Arguments("session")]
    public async Task PeerGoAwayPreservesAcceptedUnaryAndStreamTailsInBothDirections(string initiator)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var ct = guard.Token;
        var ready = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseForward = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReverse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hub = GatedService(releaseForward.Task);
        var worker = GatedService(releaseReverse.Task);
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .AddService<IConnectionBehaviorService>(hub)
            .OnPeerConnected(ready.CapturePeer);
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)listener.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseRequestTimeout().AddService<IConnectionBehaviorService>(worker).Build();
        await client.ConnectAsync(ct);
        var peer = await ready.Task.WaitAsync(ct);
        var dialer = ReadCreditTestField<ClientConnection[]>(client, "_readyConnections").Single();
        var inbound = ServerRegistryTestAccessor.ActiveConnections(server).Values.Single();
        var forward = client.GetProxy<IConnectionBehaviorService>();
        var reverse = peer.GetProxy<IConnectionBehaviorService>();
        var toHub = forward.SlowAsync(71, ct).AsTask();
        var toWorker = reverse.SlowAsync(82, ct).AsTask();
        await using var upstream = forward.SlowRangeAsync(5, 0, ct).GetAsyncEnumerator(ct);
        await using var downstream = reverse.SlowRangeAsync(7, 0, ct).GetAsyncEnumerator(ct);
        try
        {
            await Task.WhenAll(hub.SlowUnaryStarted!.Task, worker.SlowUnaryStarted!.Task).WaitAsync(ct);
            Ensure(await upstream.MoveNextAsync().AsTask().WaitAsync(ct) && upstream.Current == 0, "first forward item");
            Ensure(await downstream.MoveNextAsync().AsTask().WaitAsync(ct) && downstream.Current == 0, "first reverse item");

            var grace = TimeSpan.FromSeconds(15);
            var listenerStop = initiator switch
            {
                "both" => server.StopAsync(grace, ct).AsTask(),
                "session" => peer.StopPeerGracefullyAsync(grace, ct).AsTask(),
                _ => Task.CompletedTask
            };
            var dialerStop = client.StopPeerGracefullyAsync(grace, ct).AsTask();
            // Hold the listener's reverse calls open until the reverse GoAway has
            // actually crossed the wire. Local state changes alone are insufficient.
            await inbound.Session.PeerTransport!.GoAwayReceived.WaitAsync(ct);
            while (peer.State == PeerSessionState.Active)
                await Task.Delay(1, ct);
            Ensure(peer.State == PeerSessionState.Draining && !dialerStop.IsCompleted, "both sides must still drain");
            Ensure(!server.Peers.TryGetSessionById(peer.SessionId, out _), "draining peer remained selectable");
            await RejectedAsync(forward);
            await RejectedAsync(reverse);

            releaseReverse.TrySetResult();
            Ensure(await toWorker.WaitAsync(ct) == 82, "reverse response lost");
            await ReadTailAsync(downstream, 7);
            await dialer.Session.PeerTransport!.GoAwayReceived.WaitAsync(ct);
            Ensure(!dialerStop.IsCompleted && !toHub.IsCompleted, "connection closed with forward work outstanding");
            releaseForward.TrySetResult();
            Ensure(await toHub.WaitAsync(ct) == 71, "forward response lost");
            await ReadTailAsync(upstream, 5);
            await Task.WhenAll(listenerStop, dialerStop).WaitAsync(ct);
            await server.StopAsync(grace, ct);
        }
        finally
        {
            releaseReverse.TrySetResult();
            releaseForward.TrySetResult();
        }

        Ensure(peer.State == PeerSessionState.Closed && server.Peers.ActiveSessionCount == 0 &&
               server.ActiveCallCountForDiagnostics == 0 && inbound.ActiveCalls == 0 &&
               inbound.Session.StreamManager.ActiveStreamCount == 0, "listener leaked calls, peers or streams");
        Ensure(dialer.PendingCalls.Count == 0 && dialer.ActiveCallCount == 0 &&
               dialer.CallAdmissionReservationCount == 0 && dialer.Session.StreamManager.ActiveStreamCount == 0 &&
               dialer.Session.QueuedSendBytes == 0 && inbound.Session.QueuedSendBytes == 0, "live work after shutdown");
        Ensure(((SharpLinkClient)client).FrameworkTaskSnapshotForDiagnostics is
        { IsDrained: true, ActiveTasks: 0, RetainedFailures: 0 } &&
               server.FrameworkTaskSnapshotForDiagnostics is
               { IsDrained: true, ActiveTasks: 0, RetainedFailures: 0 }, "peer tasks outlived shutdown");

        static ConnectionBehaviorService GatedService(Task gate) => new()
        {
            SlowUnaryStarted = new(TaskCreationOptions.RunContinuationsAsynchronously),
            ContinueSlowUnary = gate,
            ContinueSlowRange = gate
        };

        async Task RejectedAsync(IConnectionBehaviorService cached)
        {
            try { await cached.PingAsync(7).AsTask().WaitAsync(ct); }
            catch (SharpLinkException error) when (error.Code is SharpLinkErrorCode.ConnectionClosed or
                SharpLinkErrorCode.Unavailable or SharpLinkErrorCode.FailedPrecondition)
            { return; }
            throw new InvalidOperationException("A cached proxy admitted a new request after GoAway.");
        }

        async Task ReadTailAsync(IAsyncEnumerator<int> stream, int count)
        {
            for (var i = 1; i < count; i++)
                Ensure(await stream.MoveNextAsync().AsTask().WaitAsync(ct) && stream.Current == i, $"missing item {i}");
            Ensure(!await stream.MoveNextAsync().AsTask().WaitAsync(ct), "stream terminal missing");
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task PeerGraceLimitOutlivesCancelledWaiterAndDisconnectsStalledCall(bool dialer)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var ready = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new ConnectionBehaviorService
        {
            SlowUnaryStarted = new(TaskCreationOptions.RunContinuationsAsynchronously),
            ContinueSlowUnary = release.Task
        };
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseTimeProvider(clock).OnPeerConnected(ready.CapturePeer);
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = listener.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseTimeProvider(clock).UseRequestTimeout().AddService<IConnectionBehaviorService>(service).Build();
        await client.ConnectAsync(ct);
        var peer = await ready.Task.WaitAsync(ct);
        var blocked = peer.GetProxy<IConnectionBehaviorService>().SlowAsync(1, ct).AsTask();
        try
        {
            await service.SlowUnaryStarted!.Task.WaitAsync(ct);
            using var waiter = new CancellationTokenSource();
            var wait = StopAsync(TimeSpan.FromSeconds(2), waiter.Token);
            waiter.Cancel();
            try
            {
                await wait;
                throw new InvalidOperationException("Cancelled waiter completed normally.");
            }
            catch (OperationCanceledException) when (waiter.IsCancellationRequested) { }
            var stop = StopAsync(TimeSpan.FromSeconds(20), ct);
            clock.Advance(TimeSpan.FromSeconds(1));
            Ensure(!blocked.IsCompleted && !stop.IsCompleted, "waiter cancellation aborted a committed drain");
            clock.Advance(TimeSpan.FromSeconds(1));
            await stop.WaitAsync(ct);
            try
            {
                await blocked.WaitAsync(ct);
                throw new InvalidOperationException("A suspended handler completed without being released.");
            }
            catch (SharpLinkException error) when (error.Code is SharpLinkErrorCode.ConnectionClosed or
                SharpLinkErrorCode.Unavailable or SharpLinkErrorCode.Cancelled)
            { }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            while (peer.State != PeerSessionState.Closed)
                await Task.Delay(1, ct);
        }
        finally { release.TrySetResult(); }

        Task StopAsync(TimeSpan grace, CancellationToken token) => dialer
            ? client.StopPeerGracefullyAsync(grace, token).AsTask()
            : peer.StopPeerGracefullyAsync(grace, token).AsTask();
    }
}
