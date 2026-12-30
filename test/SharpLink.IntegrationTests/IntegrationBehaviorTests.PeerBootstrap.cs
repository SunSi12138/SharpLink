namespace SharpLink.IntegrationTests;

public partial class IntegrationBehaviorTests
{
    private static async Task VerifyPeerBootstrapAsync(string action)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var held = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var authenticated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var device = new HeldPeerNotifications();
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseProtocol(options => options.MaxHandshakeBindEntries = 0)
            .AddService<IConnectionBehaviorService>(new ConnectionBehaviorService())
            .AddService<IWirePeerProbe>(new HeldPeerNotifications())
            .UsePeerAuthenticator(SharpLinkAuthenticator.CreateClient(_ =>
                ValueTask.FromResult<ReadOnlyMemory<byte>>(new byte[] { 7 })))
            .OnPeerConnected(ConnectedAsync);
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)listener.Build();
        await server.StartAsync(ct);
        using var relay = new TcpListener(IPAddress.Loopback, 0);
        relay.Start();
        await using var client = (SharpLinkClient)SharpLinkClientBuilder.Create()
            .UseTcp("127.0.0.1", ((IPEndPoint)relay.LocalEndpoint).Port).UseRequestTimeout()
            .UseProtocol(options => options.MaxHandshakeBindEntries = 0)
            .RequireContract<IConnectionBehaviorService>().RequireContract<IWirePeerProbe>()
            .AddService<IConnectionBehaviorService>(new ConnectionBehaviorService())
            .AddService<IWirePeerProbe>(device)
            .UsePeerAuthenticator(SharpLinkAuthenticator.CreateServer((_, _) =>
                ValueTask.FromResult(SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("hub")))))
            .UseBeforeReadyPublicationTestHook(token =>
            {
                staged.TrySetResult();
                return new ValueTask(publish.Task.WaitAsync(token));
            }).Build();

        var connect = client.ConnectAsync(ct).AsTask();
        using var downstream = await relay.AcceptTcpClientAsync(ct);
        using var upstream = new TcpClient();
        await upstream.ConnectAsync(IPAddress.Loopback, port, ct);
        var dialer = downstream.GetStream();
        var host = upstream.GetStream();
        var toDialer = host.CopyToAsync(dialer, ct);
        var toHost = ForwardAsync();
        try
        {
            var bind = await held.Task.WaitAsync(ct);
            await authenticated.Task.WaitAsync(ct);
            // Give an unguarded listener a chance to issue a real notification
            // while only the second forward Bind is missing.
            await Task.WhenAny(device.Entered[0].Task, Task.Delay(500, ct));
            Ensure(!connect.IsCompleted && !staged.Task.IsCompleted && client.ReadyConnectionCount == 0 &&
                   server.Peers.ActiveSessionCount == 0 && !ready.Task.IsCompleted && !device.Entered[0].Task.IsCompleted,
                "a reverse notification entered before the dialer owned the connection");

            if (action == "publish")
            {
                await host.WriteAsync(bind, ct);
                await staged.Task.WaitAsync(ct);
                Ensure(!ready.Task.IsCompleted && !device.Entered[0].Task.IsCompleted,
                    "finishing Bind alone must not publish callbacks");
                publish.TrySetResult();
                await connect.WaitAsync(ct);
                var peer = await ready.Task.WaitAsync(ct);
                await device.Entered[0].Task.WaitAsync(ct);
                device.Release[0].TrySetResult();
                var pair = await PeerFlowPair.CaptureAsync(client, peer, ct);
                Ensure(pair.Forward.Client.Session.ContractBindOperationForDiagnostics == 2 &&
                       pair.Reverse.Client.Session.ContractBindOperationForDiagnostics == 2 &&
                       await peer.GetProxy<IConnectionBehaviorService>().PingAsync(32).AsTask().WaitAsync(ct) == 33 &&
                       await client.GetProxy<IConnectionBehaviorService>().PingAsync(41).AsTask().WaitAsync(ct) == 42,
                    "both overflow windows must finish and serve calls on the same socket");
            }
            else
            {
                var grace = TimeSpan.FromSeconds(8);
                var stop = action == "listener" ? server.StopAsync(grace, ct) : client.StopPeerGracefullyAsync(grace, ct);
                try
                {
                    await connect.WaitAsync(ct);
                    throw new InvalidOperationException("An unfinished bootstrap was published during stop.");
                }
                catch (SharpLinkException error) when (error.Code is SharpLinkErrorCode.Unavailable or
                    SharpLinkErrorCode.ConnectionClosed)
                { }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && action == "dialer") { }
                await stop.AsTask().WaitAsync(ct);
                Ensure(!ready.Task.IsCompleted && !device.Entered[0].Task.IsCompleted &&
                       !staged.Task.IsCompleted && client.ReadyConnectionCount == 0,
                    "stopping a pending Bind admitted a callback");
            }
            await client.StopAsync(ct);
            await server.StopAsync(TimeSpan.FromSeconds(5), ct);
            Ensure(server.Peers.ActiveSessionCount == 0 &&
                   client.FrameworkTaskSnapshotForDiagnostics is { IsDrained: true, RetainedFailures: 0 } &&
                   server.FrameworkTaskSnapshotForDiagnostics is { IsDrained: true, RetainedFailures: 0 },
                "bootstrap left supervised work or peer registrations behind");
        }
        finally
        {
            device.Release[0].TrySetResult();
            publish.TrySetResult();
            await guard.CancelAsync();
            await Task.WhenAll(connect, toDialer, toHost).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        async ValueTask ConnectedAsync(IPeerSession peer)
        {
            ready.TrySetResult(peer);
            await peer.GetProxy<IWirePeerProbe>().NotifyAsync(0);
        }

        async Task ForwardAsync()
        {
            var binds = 0;
            var header = new byte[ProtocolV3Constants.HeaderBytes];
            try
            {
                while (true)
                {
                    await dialer.ReadExactlyAsync(header, ct);
                    var size = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
                    Ensure(header[0] == ProtocolV3Constants.Magic &&
                           size is >= 0 and <= SharpLinkProtocolOptions.DefaultMaxFramePayloadBytes, "invalid relay frame");
                    var frame = new byte[header.Length + size];
                    header.CopyTo(frame, 0);
                    await dialer.ReadExactlyAsync(frame.AsMemory(header.Length), ct);
                    if (header[1] == (byte)ContractBindingWire.Bind && ++binds == 2)
                    {
                        held.TrySetResult(frame);
                        continue;
                    }
                    await host.WriteAsync(frame, ct);
                    if (header[1] == ((byte)ProtocolV2FrameType.HandshakeResponse ^ 0x40))
                        authenticated.TrySetResult();
                }
            }
            catch (EndOfStreamException)
            {
                upstream.Client.Shutdown(SocketShutdown.Send);
            }
        }
    }
}
