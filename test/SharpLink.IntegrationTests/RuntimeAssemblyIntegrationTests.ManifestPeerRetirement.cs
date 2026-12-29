using System.Collections.Concurrent;
using System.Reflection;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test, NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ListenerGoAwayWaitsForFirstManifestFlush(bool stop)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        using var plugin = PluginBundle.Load("bootstrap-flush", loadService: false);
        var probe = new NStudyOutboundProbe(frame => frame.Header.Type == ProtocolV2FrameType.ContractManifest);
        var builder = SharpLinkServerBuilder.Create().DisableAutomaticServiceRegistration()
            .EnableService<IConnectionBehaviorService>()
            .UseTransport(new NStudyFenceListener(new SocketServerTransportListener(
                new IPEndPoint(IPAddress.Loopback, 0)), probe));
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .DisableRequestTimeout().DisableImplicitContractBinding()
            .UseProtocol(options => options.MaxFramePayloadBytes = 1024).Build();
        var original = ServerRegistryTestAccessor.Services(server);
        try
        {
            PadManifest(server, 42);
            probe.StartRecording();
            var connect = client.ConnectAsync(ct).AsTask();
            await probe.FlushEntered.Task.WaitAsync(ct);
            var physical = NStudyServerConnection(server);
            var held = physical.Session.QueuedSendBytes;
            Task shutdown = Task.CompletedTask;
            if (stop)
            {
                ServerRegistryTestAccessor.PublishServices(server, original);
                shutdown = server.StopAsync(TimeSpan.FromSeconds(10), ct).AsTask();
            }
            else
            {
                PadManifest(server, 43);
                Ensure(server.RegisterAssembly(plugin.ContractAssembly).Succeeded, "grow the registry after enqueue");
            }

            // The transport is holding the first manifest. Even admitting a
            // control frame now could let GoAway win on a slower ordinary pump.
            var waiter = typeof(ServerConnectionState).GetField("_bootstrapWaiter",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            await WaitForNStudyAsync(() => waiter.GetValue(physical) is not null ||
                physical.Session.QueuedSendBytes > held, ct);
            Ensure(held > 0 && physical.Session.QueuedSendBytes == held,
                "no GoAway may enter the control queue before the first manifest flush");
            probe.Release();
            try { await connect.WaitAsync(ct); }
            catch (SharpLinkException error) when (error.Code is SharpLinkErrorCode.Unavailable or
                SharpLinkErrorCode.ResourceExhausted or SharpLinkErrorCode.ConnectionClosed)
            {
                // Local readiness can lose to retirement after the valid first manifest.
            }
            await shutdown.WaitAsync(ct);
            await WaitForNStudyAsync(() => probe.Flushed.Any(frame => frame.Header.Type == ProtocolV2FrameType.GoAway), ct);
            var sequence = probe.Flushed.Select(frame => frame.Header.Type)
                .Where(type => type is ProtocolV2FrameType.ContractManifest or ProtocolV2FrameType.GoAway).ToArray();
            Ensure(sequence is [ProtocolV2FrameType.ContractManifest, ProtocolV2FrameType.GoAway],
                "the bootstrap manifest must be visible before exactly one GoAway");
        }
        finally
        {
            probe.Release();
            ServerRegistryTestAccessor.PublishServices(server, original);
        }
    }

    [Test, NotInParallel]
    [Arguments("active")]
    [Arguments("handshake")]
    [Arguments("expiry")]
    public async Task ManifestRetirementJoinsPeerDrainAndSendsOnlyOneGoAway(string mode)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = guard.Token;
        using var plugin = PluginBundle.Load("peer-manifest", loadService: false);
        var clock = new ManualTimeProvider();
        var ready = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var authenticating = Signal();
        var authenticate = Signal();
        var releaseReverse = Signal();
        var hub = new IntegrationBehaviorTests.HeldPeerNotifications();
        var worker = new ConnectionBehaviorService
        {
            SlowUnaryStarted = new(TaskCreationOptions.RunContinuationsAsynchronously),
            ContinueSlowUnary = releaseReverse.Task
        };
        var goAway = new ConcurrentQueue<SharpLinkErrorCode>();
        var probe = new NStudyOutboundProbe { ObserveBatch = ObserveBatch };
        var builder = SharpLinkServerBuilder.Create().UseTimeProvider(clock)
            .UseTransport(new NStudyFenceListener(new SocketServerTransportListener(
                new IPEndPoint(IPAddress.Loopback, 0)), probe))
            .AddService<IWirePeerProbe>(hub)
            .UsePeerAuthenticator(SharpLinkAuthenticator.CreateClient(_ =>
                ValueTask.FromResult<ReadOnlyMemory<byte>>(new byte[] { 7 })))
            .OnPeerConnected(peer => { ready.TrySetResult(peer); });
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseRequestTimeout().RequireContract<IWirePeerProbe>()
            .UseProtocol(options => options.MaxFramePayloadBytes = 1024)
            .AddService<IConnectionBehaviorService>(worker)
            .UsePeerAuthenticator(SharpLinkAuthenticator.CreateServer(async (_, cancellation) =>
            {
                authenticating.TrySetResult();
                if (mode == "handshake")
                    await authenticate.Task.WaitAsync(cancellation);
                return SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("listener"));
            })).Build();
        try
        {
            await client.ConnectAsync(ct);
            await authenticating.Task.WaitAsync(ct);
            var physical = NStudyServerConnection(server);
            var dialer = NStudyClientSession((SharpLinkClient)client).PeerTransport!;
            Task<int>? reverse = null;
            if (mode != "handshake")
            {
                var peer = await ready.Task.WaitAsync(ct);
                if (mode == "active")
                {
                    reverse = peer.GetProxy<IConnectionBehaviorService>().SlowAsync(73, ct).AsTask();
                    await worker.SlowUnaryStarted!.Task.WaitAsync(ct);
                }
            }
            await client.GetProxy<IWirePeerProbe>().NotifyAsync(0).AsTask().WaitAsync(ct);
            await hub.Entered[0].Task.WaitAsync(ct);

            var original = ServerRegistryTestAccessor.Services(server);
            try
            {
                // Advance the real registry generation with 43 advertised IDs.
                PadManifest(server, 43);
                Ensure(server.RegisterAssembly(plugin.ContractAssembly).Succeeded, "register plugin contract");
                await WaitForNStudyAsync(() => physical.LifecycleState != ServerConnectionLifecycleState.Ready, ct);
            }
            finally { ServerRegistryTestAccessor.PublishServices(server, original); }

            if (reverse is not null)
            {
                releaseReverse.TrySetResult();
                Ensure(await reverse.WaitAsync(ct) == 73, "the accepted reverse reply crosses the retiring connection");
            }

            var signal = typeof(ServerConnectionState).GetField("_peerOneWayDrained",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            await WaitForNStudyAsync(() => signal.GetValue(physical) is not null || !goAway.IsEmpty, ct);
            Ensure(goAway.IsEmpty && physical.ActiveCalls == 1 &&
                   (physical.PeerSession is null) == (mode == "handshake"),
                "a listener must fence accepted OneWay work before sending GoAway, including during authentication");
            if (mode == "expiry")
            {
                clock.Advance(RpcSession.ContractBindingTimeout);
                await WaitForNStudyAsync(() => !physical.Session.IsConnected, ct);
                Ensure(goAway.IsEmpty && Volatile.Read(ref hub.Finished) == 0,
                    "expiry forces physical disconnect even though the shared peer drain is still waiting");
                hub.Release[0].TrySetResult();
                await server.StopAsync(TimeSpan.FromSeconds(10), ct);
                return;
            }

            var stop = server.StopAsync(TimeSpan.FromSeconds(10), ct).AsTask();
            Ensure(!stop.IsCompleted && goAway.IsEmpty, "a racing stop joins the manifest owner");
            hub.Release[0].TrySetResult();
            await dialer.GoAwayReceived.WaitAsync(ct);
            authenticate.TrySetResult();
            await stop.WaitAsync(ct);
            Ensure(goAway.ToArray() is [SharpLinkErrorCode.ResourceExhausted] &&
                   Volatile.Read(ref hub.Finished) == 1 && physical.ActiveCalls == 0 &&
                   server.Peers.ActiveSessionCount == 0, "one manifest GoAway after all accepted work");
        }
        finally
        {
            authenticate.TrySetResult();
            releaseReverse.TrySetResult();
            hub.Release[0].TrySetResult();
        }

        static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        void ObserveBatch(ReadOnlyMemory<byte> bytes)
        {
            // Reverse control opcodes share this writer. Decode only the
            // physical listener's GoAway, leaving reverse frames untouched.
            while (!bytes.IsEmpty)
            {
                var length = BinaryPrimitives.ReadInt32LittleEndian(bytes.Span[4..]);
                var payload = bytes.Slice(ProtocolV3Constants.HeaderBytes, length);
                if (bytes.Span[1] == (byte)ProtocolV2FrameType.GoAway)
                {
                    var error = ProtocolV2PayloadCodec.ReadError(new ReadOnlySequence<byte>(payload[sizeof(ulong)..]),
                        ProtocolV2FrameFlags.Error, 1024);
                    goAway.Enqueue(error.Code);
                }
                bytes = bytes[(ProtocolV3Constants.HeaderBytes + length)..];
            }
        }
    }
}
