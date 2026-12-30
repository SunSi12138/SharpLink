using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public partial class IntegrationBehaviorTests
{
    [Test]
    [Arguments(1)]
    [Arguments(2)]
    public Task DialerGoAwayDuringReverseBindPreservesAcceptedForwardCall(int heldBind)
        => VerifyReverseBindDrainAsync(heldBind, null);

    [Test]
    public Task DrainingReverseBindSurvivesIdleHeartbeatWhileForwardTrafficContinues()
        => VerifyReverseBindDrainAsync(1, new ManualTimeProvider());

    [Test]
    public Task DialerGraceExpiryDuringReverseBindStillClosesThePhysicalConnection()
        => VerifyReverseBindDrainAsync(1, new ManualTimeProvider(), expireGrace: true);

    private static async Task VerifyReverseBindDrainAsync(
        int heldBind, ManualTimeProvider? clock, bool expireGrace = false)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = guard.Token;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retiring = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notifications = 0;
        var grants = 0;
        long pong = 0;
        var reversePings = 0;
        var grace = TimeSpan.FromSeconds(expireGrace ? 2 : clock is null ? 10 : 90);
        var listenerClock = clock is not null && !expireGrace ? new ManualTimeProvider() : null;
        var hub = new ConnectionBehaviorService
        {
            SlowUnaryStarted = new(TaskCreationOptions.RunContinuationsAsynchronously),
            ContinueSlowUnary = release.Task
        };
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseProtocol(options => options.MaxHandshakeBindEntries = 0)
            .AddService<IConnectionBehaviorService>(hub)
            .OnPeerConnected(_ =>
            {
                Interlocked.Increment(ref notifications);
                return ValueTask.CompletedTask;
            });
        if (listenerClock is not null)
            listener.UseTimeProvider(listenerClock);
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)listener.Build();
        await server.StartAsync(ct);

        using var relay = new TcpListener(IPAddress.Loopback, 0);
        relay.Start();
        var builder = SharpLinkClientBuilder.Create()
            .UseTcp("127.0.0.1", ((IPEndPoint)relay.LocalEndpoint).Port).UseRequestTimeout()
            .UseProtocol(options => options.MaxHandshakeBindEntries = 0)
            .RequireContract<IConnectionBehaviorService>()
            .AddService<IConnectionBehaviorService>(new ConnectionBehaviorService());
        if (clock is not null)
            builder.UseTimeProvider(clock).UseRequestTimeout(TimeSpan.FromSeconds(90))
                .UseHeartbeat(TimeSpan.FromSeconds(9), TimeSpan.FromSeconds(30));
        if (heldBind == 2)
            builder.AddService<IWirePeerProbe>(new HeldPeerNotifications());
        await using var client = (SharpLinkClient)builder.Build();
        var connect = client.ConnectAsync(ct).AsTask();
        using var downstream = await relay.AcceptTcpClientAsync(ct);
        downstream.NoDelay = true;
        using var upstream = new TcpClient { NoDelay = true };
        await upstream.ConnectAsync(IPAddress.Loopback, port, ct);
        var toDialer = RelayAsync(upstream, downstream, toListener: false);
        var toHost = RelayAsync(downstream, upstream, toListener: true);
        Task<int> forward = Task.FromResult(0);
        Task stop = Task.CompletedTask;
        try
        {
            await connect.WaitAsync(ct);
            await held.Task.WaitAsync(ct);
            var dialer = ReadCreditTestField<ClientConnection[]>(client, "_readyConnections").Single();
            var physical = ServerRegistryTestAccessor.ActiveConnections(server).Values.Single();
            var ack = dialer.Session.PeerTransport!.GoAwayReceived;
            forward = client.GetProxy<IConnectionBehaviorService>().SlowAsync(71, ct).AsTask();
            await hub.SlowUnaryStarted!.Task.WaitAsync(ct);
            Ensure(Volatile.Read(ref grants) == heldBind - 1 && physical.PeerSession is null &&
                   physical.ActiveCalls == 1 && !forward.IsCompleted && !ack.IsCompleted,
                "a forward call must be running while the reverse client still awaits its Bind receipt");

            stop = client.StopPeerGracefullyAsync(grace, ct).AsTask();
            await retiring.Task.WaitAsync(ct);
            await Task.WhenAny(ack, forward, stop).WaitAsync(ct);
            Ensure(ack.IsCompletedSuccessfully && !stop.IsCompleted && !forward.IsCompleted &&
                   physical.Session.IsConnected && server.Peers.ActiveSessionCount == 0,
                "reverse bootstrap retirement must acknowledge GoAway without closing the accepted forward call");
            if (expireGrace)
            {
                clock!.Advance(TimeSpan.FromSeconds(1));
                Ensure(!forward.IsCompleted && !stop.IsCompleted, "reverse bootstrap cut the grace period short");
                clock.Advance(TimeSpan.FromSeconds(1));
                await stop.WaitAsync(ct);
                var failure = await CaptureExceptionAsync(forward.WaitAsync(ct));
                Ensure(!ct.IsCancellationRequested && !dialer.Session.IsConnected &&
                    (failure is OperationCanceledException ||
                     failure is SharpLinkException error && error.Code is SharpLinkErrorCode.ConnectionClosed or
                         SharpLinkErrorCode.Unavailable or SharpLinkErrorCode.Cancelled),
                    "the grace period must still bound the lifetime of a blocked forward call");
                release.TrySetResult();
            }
            else
            {
                // The listener's original Bind and handshake deadlines do not own
                // the physical transport after acknowledging the dialer's GoAway.
                listenerClock?.Advance(TimeSpan.FromSeconds(12));
                if (clock is not null)
                    await CheckReverseHeartbeatAsync(clock, dialer);
                release.TrySetResult();
                Ensure(await forward.WaitAsync(ct) == 71, "lost the forward reply during reverse binding");
            }
            await stop.WaitAsync(ct);
            await server.StopAsync(TimeSpan.FromSeconds(5), ct);
            Ensure(Volatile.Read(ref notifications) == 0 && server.Peers.ActiveSessionCount == 0 &&
                   physical.ActiveCalls == 0 && dialer.PendingCalls.Count == 0 &&
                   client.FrameworkTaskSnapshotForDiagnostics is { IsDrained: true, RetainedFailures: 0 } &&
                   server.FrameworkTaskSnapshotForDiagnostics is { IsDrained: true, RetainedFailures: 0 },
                "reverse bootstrap announced a retiring peer or retained work after shutdown");
        }
        finally
        {
            release.TrySetResult();
            // A failed assertion must not leave DisposeAsync waiting on a frozen grace timer.
            if (!stop.IsCompletedSuccessfully)
                clock?.Advance(grace);
            await guard.CancelAsync();
            await Task.WhenAll(connect, toDialer, toHost, forward, stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        async Task CheckReverseHeartbeatAsync(ManualTimeProvider time, ClientConnection dialer)
        {
            var binding = ReadCreditTestField<TaskCompletionSource<Func<CancellationToken, Task>>>(
                dialer.Session.PeerTransport!, "_drainServer");
            var worker = (ServerConnectionState)(await binding.Task.WaitAsync(ct)).Target!;
            // The held Bind follows the reverse GoAway. Its late delivery refreshes
            // the logical server's last-activity sample even though no grant is issued.
            await UntilAsync(() => ReadCreditTestField<ulong>(worker.PreparedBindings, "_operation") != 0);
            Ensure(worker.LifecycleState == ServerConnectionLifecycleState.Draining,
                "the reverse server must be draining before its idle clock starts");

            // Separate the physical 9 s Ping timer from the reverse host's 10 s
            // inspection. Each new inspection timer is armed only after the preceding
            // scan returns. The fourth scan is beyond the 30 s logical idle timeout.
            var ping = TimeSpan.FromSeconds(9);
            var scan = TimeSpan.FromSeconds(10);
            await UntilAsync(() => time.HasActiveTimerAt(ping.Ticks) && time.HasActiveTimerAt(scan.Ticks));
            for (var turn = 1; turn <= 4; turn++)
            {
                var now = ping.Ticks * turn;
                time.Advance(TimeSpan.FromTicks(now - time.GetTimestamp()));
                await UntilAsync(() => Volatile.Read(ref pong) == now &&
                    dialer.Session.TimeSinceLastActivity == TimeSpan.Zero && time.HasActiveTimerAt(now + ping.Ticks));
                time.Advance(TimeSpan.FromTicks(scan.Ticks * turn - now));
                await UntilAsync(() => time.HasActiveTimerAt(scan.Ticks * (turn + 1)));
            }
            Ensure(Volatile.Read(ref reversePings) == 0,
                "the unpublished reverse client unexpectedly sent its own heartbeat");
            Ensure(worker.Session.IsConnected && dialer.Session.IsConnected && !forward.IsCompleted && !stop.IsCompleted,
                "the reverse idle scan cut a live physical connection inside its grace period");

            async Task UntilAsync(Func<bool> condition)
            {
                while (!condition())
                {
                    Ensure(!forward.IsCompleted && !stop.IsCompleted && worker.Session.IsConnected && dialer.Session.IsConnected,
                        "reverse heartbeat retirement interrupted the accepted forward call");
                    await Task.Delay(1, ct);
                }
            }
        }

        async Task RelayAsync(TcpClient source, TcpClient destination, bool toListener)
        {
            var input = source.GetStream();
            var output = destination.GetStream();
            var header = new byte[ProtocolV3Constants.HeaderBytes];
            var binds = 0;
            try
            {
                while (true)
                {
                    await input.ReadExactlyAsync(header, ct);
                    var size = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
                    Ensure(header[0] == ProtocolV3Constants.Magic &&
                           size is >= 0 and <= SharpLinkProtocolOptions.DefaultMaxFramePayloadBytes, "invalid relay frame");
                    var payload = new byte[size];
                    await input.ReadExactlyAsync(payload, ct);
                    var type = (ProtocolV2FrameType)header[1];
                    // Peer bootstrap uses serial Bind. Pause this entire direction so no
                    // later frame can pass the held Bind. GoAway travels on the other half.
                    if (!toListener && type == Reverse(ContractBindingWire.Bind) && ++binds == heldBind)
                    {
                        held.TrySetResult();
                        await retiring.Task.WaitAsync(ct);
                    }
                    if (toListener && type == Reverse(ContractBindingWire.BindAck) &&
                        ContractBindingWire.ReadAck(new ReadOnlySequence<byte>(payload)).Status == ContractBindStatus.Bound)
                        Interlocked.Increment(ref grants);
                    await output.WriteAsync(header, ct);
                    await output.WriteAsync(payload, ct);
                    if (!toListener && type == Reverse(ProtocolV2FrameType.Ping))
                        Interlocked.Increment(ref reversePings);
                    if (!toListener && type == ProtocolV2FrameType.Pong)
                        Volatile.Write(ref pong, BinaryPrimitives.ReadInt64LittleEndian(payload));
                    if (toListener && type == ReversePeerTransport.ReverseGoAway)
                        retiring.TrySetResult();
                }
            }
            catch (EndOfStreamException)
            {
                destination.Client.Shutdown(SocketShutdown.Send);
            }
        }

        static ProtocolV2FrameType Reverse(ProtocolV2FrameType type) => (ProtocolV2FrameType)((byte)type ^ 0x40);
    }
}
