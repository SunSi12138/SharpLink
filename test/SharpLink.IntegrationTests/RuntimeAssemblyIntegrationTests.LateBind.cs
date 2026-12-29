using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test, NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GracefulStopPreservesAcceptedStreamAcrossColdBind(bool ackQueued)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var tail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var control = new ManifestReadinessControl
        {
            Operation = _ => ValueTask.FromResult(Interlocked.Increment(ref calls))
        };
        var clientWriter = new NStudyOutboundProbe(frame => !ackQueued && frame.Header.Type == ContractBindingWire.Bind);
        var serverWriter = new NStudyOutboundProbe(frame => ackQueued && frame.Header.Type == ProtocolV2FrameType.Response);
        var builder = SharpLinkServerBuilder.Create().DisableAutomaticServiceRegistration()
            .AddService<IConnectionBehaviorService>(new ConnectionBehaviorService { ContinueSlowRange = tail.Task })
            .AddService<IManifestReadinessControl>(control)
            .UseTransport(new NStudyFenceListener(
                new SocketServerTransportListener(new IPEndPoint(IPAddress.Loopback, 0)), serverWriter, firstOnly: true))
            .UseRuntime(runtime => runtime.PerformanceProfile = SharpLinkPerformanceProfile.LowLatency);
        var endpoint = (IPEndPoint)builder.Transport!.LocalEndPoint!;
        await using var server = (SharpLinkServer)builder.Build();
        await using var client = (SharpLinkClient)SharpLinkClientBuilder.Create()
            .UseTransport(new NStudyFenceTransportFactory(new SocketClientTransportFactory(endpoint), clientWriter))
            .UseTimeProvider(clock).DisableRequestTimeout().DisableImplicitContractBinding()
            .UseHeartbeat(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60)).Build();
        await server.StartAsync(ct);
        await client.ConnectAsync(ct);
        var peer = NStudyServerConnection(server);
        var session = NStudyClientSession(client);
        var first = client.GetProxy<IConnectionBehaviorService>();
        var second = client.CreateProxy<IManifestReadinessControl>(new RpcProxyOptions { RequireExplicitPreparation = true });
        var contract = client.GetLocalContract<IManifestReadinessControl>().ContractId;
        await using var stream = first.SlowRangeAsync(2, 0, ct).GetAsyncEnumerator(ct);
        try
        {
            Ensure(await stream.MoveNextAsync() && stream.Current == 0, "the original stream has been admitted");
            await peer.Session.FlushSendQueueAsync(ct);
            Ensure(peer.PreparedBindings.Snapshot(contract).Open == 0, "the sibling still needs a cold Bind");
            clientWriter.StartRecording();
            serverWriter.StartRecording();
            Task<int>? ping = null;
            if (ackQueued)
            {
                ping = first.PingAsync(41).AsTask();
                await serverWriter.FlushEntered.Task.WaitAsync(ct);
            }
            var held = peer.Session.QueuedSendBytes;
            var prepare = second.PrepareAsync(TimeSpan.FromSeconds(12), ct).AsTask();
            if (ackQueued)
            {
                // The small response owns the physical flush. The receipt must
                // already occupy the ordinary lane before Stop queues GoAway.
                Ensure(held is > 0 and < 1024, "the response pins the physical flush");
                await WaitForNStudyAsync(() => peer.PreparedBindings.Snapshot(contract).Open == 1 &&
                    peer.Session.QueuedSendBytes >= held + ContractBindingWire.AckBytes + ContractBindingWire.MethodRouteBytes, ct);
            }
            else
            {
                await clientWriter.FlushEntered.Task.WaitAsync(ct);
                Ensure(peer.PreparedBindings.Snapshot(contract).Open == 0, "the Bind has not reached the listener");
            }

            var stop = server.StopAsync(TimeSpan.FromSeconds(12), ct).AsTask();
            await WaitForNStudyAsync(() => peer.Session.IsDraining, ct);
            serverWriter.Release();
            if (ping is not null)
                Ensure(await ping.WaitAsync(ct) == 42, "the accepted unary response is delivered");
            await WaitForNStudyAsync(() => session.IsDraining || !session.IsConnected, ct);
            Ensure(session.IsDraining && session.IsConnected, "GoAway preserves the stream's physical connection");
            clientWriter.Release();

            // Ping is legal in Draining. A Pong on this very socket establishes
            // that the request loop has read past the delayed Bind before EOF.
            await session.FlushSendQueueAsync(ct);
            await session.SendPingWithBackpressureAsync(ct);
            await WaitForNStudyAsync(() => !peer.Session.IsConnected ||
                serverWriter.Flushed.Any(f => f.Header.Type == ProtocolV2FrameType.Pong), ct);
            Ensure(peer.Session.IsConnected, "an in-flight Bind must not fault a draining listener");
            var frames = serverWriter.Flushed.Select(f => f.Header.Type).ToArray();
            var goAway = Array.IndexOf(frames, ProtocolV2FrameType.GoAway);
            var ack = Array.IndexOf(frames, ContractBindingWire.BindAck);
            Ensure(goAway >= 0 && (ackQueued ? ack >= 0 && ack < goAway : ack < 0),
                "an admitted BindAck precedes GoAway and a later Bind acquires no reply");
            if (!ackQueued)
                Ensure(peer.PreparedBindings.Snapshot(contract).Open == 0, "no cold grant after GoAway");

            clock.Advance(RpcSession.ContractBindingTimeout + TimeSpan.FromMilliseconds(1));
            try
            {
                await prepare.WaitAsync(ct);
                Ensure(ackQueued, "the delayed Bind cannot publish a route after GoAway");
            }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.Unavailable) { }

            // Even an earlier successful receipt cannot dispatch on a draining site.
            try
            {
                await second.Service.ChangeAsync(1, ct).AsTask().WaitAsync(ct);
                throw new InvalidOperationException("The sibling dispatched after GoAway.");
            }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.Unavailable) { }
            Ensure(!stop.IsCompleted && session.IsConnected, "the accepted stream outlives the Bind timeout");
            tail.TrySetResult();
            Ensure(await stream.MoveNextAsync() && stream.Current == 1 && !await stream.MoveNextAsync(),
                "the original stream receives its remaining data and EOF");
            await stop.WaitAsync(ct);
            Ensure(Volatile.Read(ref calls) == 0 &&
                clientWriter.Flushed.Count(f => f.Header.Type == ContractBindingWire.Bind) == 1 &&
                clientWriter.Flushed.Count(f => f.Header.Type == ProtocolV2FrameType.Request) == (ackQueued ? 1 : 0),
                "no sibling business request, retry or execution during shutdown");
        }
        finally
        {
            serverWriter.Release();
            clientWriter.Release();
            tail.TrySetResult();
        }
    }

    [Test, NotInParallel]
    public async Task DrainingListenerRejectsColdBindWhilePeerOneWayDefersGoAway()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var ready = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new IntegrationBehaviorTests.HeldPeerNotifications();
        var receipt = new TaskCompletionSource<ContractBindAck>(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new NStudyOutboundProbe { ObserveBatch = ObserveReceipts };
        var listener = SharpLinkServerBuilder.Create()
            .UseTransport(new NStudyFenceListener(
                new SocketServerTransportListener(new IPEndPoint(IPAddress.Loopback, 0)), probe, firstOnly: true))
            .AddService<IWirePeerProbe>(service)
            .AddService<IManifestReadinessControl>(new ManifestReadinessControl())
            .OnPeerConnected(peer => { ready.TrySetResult(peer); });
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)listener.Build();
        await server.StartAsync(ct);
        await using var client = (SharpLinkClient)SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseRequestTimeout().DisableImplicitContractBinding().RequireContract<IWirePeerProbe>()
            .AddService<IConnectionBehaviorService>(new ConnectionBehaviorService()).Build();
        await client.ConnectAsync(ct);
        var peer = await ready.Task.WaitAsync(ct);
        var physical = NStudyServerConnection(server);
        var session = NStudyClientSession(client);
        var goAway = session.PeerTransport!.GoAwayReceived;
        var contract = client.GetLocalContract<IManifestReadinessControl>().ContractId;
        var sibling = client.CreateProxy<IManifestReadinessControl>(new RpcProxyOptions { RequireExplicitPreparation = true });
        try
        {
            await client.GetProxy<IWirePeerProbe>().NotifyAsync(0).AsTask().WaitAsync(ct);
            await service.Entered[0].Task.WaitAsync(ct);
            var stop = server.StopAsync(TimeSpan.FromSeconds(12), ct).AsTask();
            await WaitForNStudyAsync(() => physical.Session.IsDraining && peer.State == PeerSessionState.Draining, ct);
            Ensure(!goAway.IsCompleted && !receipt.Task.IsCompleted && !session.IsDraining,
                "the dialer can still issue its first cold Bind while OneWay work delays GoAway");
            try
            {
                await sibling.PrepareAsync(TimeSpan.FromSeconds(8), ct);
                throw new InvalidOperationException("The draining listener granted a sibling contract.");
            }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.Unavailable) { }
            Ensure(receipt.Task.IsCompletedSuccessfully, "the refusal came from a physical BindAck");
            var ack = await receipt.Task;
            Ensure(ack.Contract == contract && ack.Status == ContractBindStatus.Unavailable && ack.BindingId == 0 &&
                physical.PreparedBindings.Snapshot(contract).Open == 0 && !goAway.IsCompleted &&
                session.IsConnected && physical.ActiveCalls == 1, "only the accepted OneWay remains active");
            service.Release[0].TrySetResult();
            await goAway.WaitAsync(ct);
            await stop.WaitAsync(ct);
            Ensure(Volatile.Read(ref service.Finished) == 1 && physical.ActiveCalls == 0,
                "GoAway followed the accepted notification's completion");
        }
        finally { service.Release[0].TrySetResult(); }

        void ObserveReceipts(ReadOnlyMemory<byte> bytes)
        {
            // A peer writer also carries reverse RPC opcodes. Only decode
            // forward BindAck payloads, without modifying the physical stream.
            while (!bytes.IsEmpty)
            {
                var length = BinaryPrimitives.ReadInt32LittleEndian(bytes.Span[4..]);
                if (bytes.Span[1] == (byte)ContractBindingWire.BindAck)
                    receipt.TrySetResult(ContractBindingWire.ReadAck(
                        new ReadOnlySequence<byte>(bytes.Slice(ProtocolV3Constants.HeaderBytes, length))));
                bytes = bytes[(ProtocolV3Constants.HeaderBytes + length)..];
            }
        }
    }
}
