namespace SharpLink.IntegrationTests;

public sealed class PeerRpcIntegrationTests
{
    [Test]
    public async Task AuthenticatedPeersArePinnedToTheirPhysicalConnectionAndCanReenter()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var firstReady = Completion<IPeerSession>();
        var secondReady = Completion<IPeerSession>();
        var registered = 0;
        var requestedSessions = new System.Collections.Concurrent.ConcurrentDictionary<string, string>();
        var probe = new Probe();
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .AddService<IWirePeerProbe>(probe)
            .AddService<IConnectionBehaviorService>(new ConnectionBehaviorService { EndpointId = "hub" })
            .RequireAuthentication()
            .UseAuthenticator(SharpLinkAuthenticator.CreateServer((request, _) =>
            {
                var identity = request.Payload.Span[0] == 1 ? "worker-1" : "worker-2";
                requestedSessions[identity] = request.ConnectionId;
                return ValueTask.FromResult(SharpLinkAuthenticationResult.Authenticate(
                    new SharpLinkAuthenticationContext(identity, "devices", ["worker"])));
            }))
            .UsePeerAuthenticator(Credentials(42))
            .OnPeerConnected(peer =>
            {
                Interlocked.Increment(ref registered);
                (peer.PeerId == "worker-1" ? firstReady : secondReady).TrySetResult(peer);
                return ValueTask.CompletedTask;
            });
        var port = Port(builder);
        await using var server = builder.Build();
        probe.Reenter = sessionId =>
        {
            if (!server.Peers.TryGetSessionById(sessionId, out var peer))
                throw new InvalidOperationException("Missing caller session.");
            return peer!.GetProxy<IConnectionBehaviorService>().GetEndpointIdAsync();
        };
        await server.StartAsync(ct);
        await using var first = Worker(port, 1);
        await using var second = Worker(port, 2);
        await Task.WhenAll(first.ConnectAsync(ct).AsTask(), second.ConnectAsync(ct).AsTask());
        var a = await firstReady.Task.WaitAsync(ct);
        var b = await secondReady.Task.WaitAsync(ct);
        Require(a.SessionId == requestedSessions["worker-1"] && b.SessionId == requestedSessions["worker-2"]);
        Require(a.SessionId != b.SessionId && registered == 2 && server.Peers.ActivePeerCount == 2);
        Require(server.Peers.TryGetSession("worker-1", out var selected) && ReferenceEquals(a, selected));
        Require(!server.Peers.TryGetSession("hub", out _));
        Require(await first.GetProxy<IWirePeerProbe>().BounceAsync() == "device-1");
        Require(await second.GetProxy<IWirePeerProbe>().BounceAsync() == "device-2");
        var reverse = a.GetProxy<IConnectionBehaviorService>();
        Require(await reverse.GetEndpointIdAsync() == "device-1");
        Require(await b.GetProxy<IConnectionBehaviorService>().GetEndpointIdAsync() == "device-2");
        Require(await reverse.RequireScopeAsync("control") == 1);
        Require(await reverse.RequireTenantAsync("fleet") == 1);
        var forward = first.GetProxy<IConnectionBehaviorService>();
        Require(await forward.RequireScopeAsync("worker") == 1);
        Require(await forward.RequireTenantAsync("devices") == 1);
        Require(await forward.GetAuthenticationSummaryAsync() == "worker-1|<null>");
        Require(await reverse.GetAuthenticationSummaryAsync() == "hub|<null>");
        await DeniedAsync(reverse.RequireScopeAsync("worker"));
        await DeniedAsync(reverse.RequireTenantAsync("devices"));
        await DeniedAsync(forward.RequireScopeAsync("control"));
        await DeniedAsync(forward.RequireTenantAsync("fleet"));

        async Task DeniedAsync(ValueTask<int> call)
        {
            try { await call.AsTask().WaitAsync(ct); }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.AuthorizationDenied) { return; }
            throw new InvalidOperationException("The opposite direction's claims authorized this request.");
        }

        try
        {
            await a.GetProxy<ITestService>().AddAsync(1, 1);
            throw new InvalidOperationException("A generated service was exposed without explicit registration.");
        }
        catch (SharpLinkException e) when (e.Code is SharpLinkErrorCode.FailedPrecondition or SharpLinkErrorCode.NotFound) { }

        await first.StopAsync(ct);
        while (server.Peers.TryGetSessionById(a.SessionId, out _))
            await Task.Delay(10, ct);
        Require(server.Peers.ActiveSessionCount == 1);
        Require(await b.GetProxy<IConnectionBehaviorService>().GetEndpointIdAsync() == "device-2");
    }

    [Test]
    public async Task TenAuthenticatedPeersRemainPinnedDuringTargetedShutdown()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct = guard.Token;
        var ids = Enumerable.Range(1, 10).ToArray();
        var ready = ids.ToDictionary(id => $"worker-{id}", _ => Completion<IPeerSession>());
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .RequireAuthentication()
            .UseAuthenticator(SharpLinkAuthenticator.CreateServer((request, _) =>
                ValueTask.FromResult(SharpLinkAuthenticationResult.Authenticate(
                    new SharpLinkAuthenticationContext($"worker-{request.Payload.Span[0]}", "devices", ["worker"])))))
            .UsePeerAuthenticator(Credentials(42))
            .OnPeerConnected(peer =>
            {
                ready[peer.PeerId!].TrySetResult(peer);
                return ValueTask.CompletedTask;
            });
        var port = Port(builder);
        await using var server = builder.Build();
        await server.StartAsync(ct);
        var clients = ids.ToDictionary(id => id, id => Worker(port, (byte)id, new PeerEndpointTests.Probe(id)));
        try
        {
            await Task.WhenAll(clients.Values.Select(client => client.ConnectAsync(ct).AsTask())).WaitAsync(ct);
            var peers = await Task.WhenAll(ready.Values.Select(source => source.Task)).WaitAsync(ct);
            Require(peers.Select(peer => peer.SessionId).Distinct().Count() == 10);
            Require(server.Peers.ActivePeerCount == 10 && server.Peers.ActiveSessionCount == 10);
            var targets = ids.ToDictionary(id => id,
                id => server.Peers.GetEndpoint($"worker-{id}", "devices", "worker")
                    .GetProxy<IConnectionBehaviorService>());
            var streamTargets = ids.ToDictionary(id => id,
                id => server.Peers.GetEndpoint($"worker-{id}", "devices", "worker").GetProxy<IPeerPoolProbe>());
            await Task.WhenAll(ids.Select(CheckAsync)).WaitAsync(ct);
            await CheckStreamsAsync(ids);

            const int leaving = 7;
            await clients[leaving].StopPeerGracefullyAsync(TimeSpan.FromSeconds(10), ct);
            var retired = await ready[$"worker-{leaving}"].Task;
            while (retired.State != PeerSessionState.Closed || server.Peers.ActivePeerCount != 9)
                await Task.Delay(1, ct);
            Require(!server.Peers.TryGetSession(retired.PeerId!, out _));
            Require(!server.Peers.TryGetSessionById(retired.SessionId, out _));
            try
            {
                await targets[leaving].GetEndpointIdAsync().AsTask().WaitAsync(ct);
                throw new InvalidOperationException("The departed peer's endpoint fell back to a different identity.");
            }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.Unavailable) { }
            try
            {
                await foreach (var item in streamTargets[leaving].RangeAsync(ct))
                    throw new InvalidOperationException($"A stream for the departed peer received {item}.");
                throw new InvalidOperationException("The departed peer returned an empty stream.");
            }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.Unavailable) { }

            var survivors = ids.Where(id => id != leaving).ToArray();
            await Task.WhenAll(survivors.Select(CheckAsync)).WaitAsync(ct);
            await CheckStreamsAsync(survivors);

            async Task CheckStreamsAsync(int[] participants)
            {
                const int length = 32;
                var remaining = participants.Length;
                var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                await Task.WhenAll(participants.Select(ReadAsync)).WaitAsync(ct);

                async Task ReadAsync(int id)
                {
                    var position = 0;
                    try
                    {
                        await foreach (var item in streamTargets[id].DuplexAsync(Input(ct), ct))
                        {
                            position++;
                            if (position == 1 && Interlocked.Decrement(ref remaining) == 0)
                                resume.TrySetResult();
                            // Only the remote service instance knows its own offset.
                            if (item != id * 100 + position)
                                throw new InvalidOperationException($"Worker {id} received {item} at position {position}.");
                        }
                        Require(position == length);
                    }
                    finally
                    {
                        // A failed open must not strand the other producers at the barrier.
                        if (position == 0) resume.TrySetResult();
                    }
                }

                async IAsyncEnumerable<int> Input([EnumeratorCancellation] CancellationToken token)
                {
                    // Every peer gets identical values. Keep all streams open until
                    // the listener has received a first frame from every connection.
                    yield return 1;
                    await resume.Task.WaitAsync(token);
                    for (var value = 2; value <= length; value++)
                        yield return value;
                }
            }

            async Task CheckAsync(int id)
            {
                var subject = $"worker-{id}";
                var peer = await ready[subject].Task;
                Require(server.Peers.TryGetSession(subject, out var chosen) && ReferenceEquals(chosen, peer));
                Require(server.Peers.TryGetSessionById(peer.SessionId, out var direct) && ReferenceEquals(direct, peer));
                var sensor = direct!.GetProxy<IPeerPoolProbe>();
                await using var reader = sensor.RangeAsync(ct).GetAsyncEnumerator(ct);
                Require(await reader.MoveNextAsync() && reader.Current == id * 100 + 1);
                Require(await reader.MoveNextAsync() && reader.Current == id * 100 + 2);
                Require(!await reader.MoveNextAsync());
                var pinned = peer.GetProxy<IConnectionBehaviorService>();
                for (var turn = 0; turn < 4; turn++)
                {
                    Require(await targets[id].GetEndpointIdAsync() == $"device-{id}");
                    Require(await pinned.GetEndpointIdAsync() == $"device-{id}");
                }
            }
        }
        finally
        {
            await Task.WhenAll(clients.Values.Select(client => client.DisposeAsync().AsTask()));
        }
        await server.StopAsync(TimeSpan.FromSeconds(5), ct);
        Require(server.Peers.ActiveSessionCount == 0 && server.Peers.ActivePeerCount == 0);
    }

    [Test]
    public async Task ReverseStreamsOneWayAndCancellationShareTheForwardSocket()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var ready = Completion<IPeerSession>();
        var behavior = new ConnectionBehaviorService { SlowUnaryStarted = Completion<string>() };
        var probe = new Probe();
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .AddService<IConnectionBehaviorService>(new ConnectionBehaviorService())
            .OnPeerConnected(ready.CapturePeer);
        var port = Port(builder);
        await using var server = builder.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseRequestTimeout()
            .AddService<ICompressionService>(new CompressionService())
            .AddService<IWirePeerProbe>(probe)
            .AddService<IConnectionBehaviorService>(behavior)
            .Build();
        await client.ConnectAsync(ct);
        var peer = await ready.Task.WaitAsync(ct);
        Require(peer.PeerId is null && server.Peers.ActivePeerCount == 0);
        Require(server.Peers.TryGetSessionById(peer.SessionId, out var anonymous) && ReferenceEquals(anonymous, peer));
        var forward = client.GetProxy<IConnectionBehaviorService>();
        var service = peer.GetProxy<IWirePeerProbe>();
        var streams = peer.GetProxy<ICompressionService>();
        await service.NotifyAsync(99);
        Require(await probe.Notified.Task.WaitAsync(ct) == 99);
        Require(await service.SumAsync(Blocks(), Blocks(), ct) == 2 * 4 * BlockBytes);
        Require(await streams.UploadBytesAsync(Blocks()) == 4 * BlockBytes);
        var received = 0;
        await foreach (var block in streams.DuplexBytesAsync(Blocks()).WithCancellation(ct))
        {
            Require(block.Length == BlockBytes && block[0] == received);
            Require(await forward.PingAsync(received) == received + 1);
            received++;
        }
        Require(received == 4);
        received = 0;
        await foreach (var block in streams.DownloadBytesAsync(3, BlockBytes).WithCancellation(ct))
        {
            Require(block.Length == BlockBytes && block[^1] == 0x2a);
            received++;
        }
        Require(received == 3);

        var reverse = peer.GetProxy<IConnectionBehaviorService>();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var slow = reverse.SlowAsync(20_000, cancel.Token).AsTask();
        await behavior.SlowUnaryStarted!.Task.WaitAsync(ct);
        cancel.Cancel();
        try
        {
            await slow.WaitAsync(ct);
            throw new InvalidOperationException("The canceled reverse RPC completed successfully.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (SharpLinkException e) when (e.Code == SharpLinkErrorCode.Cancelled) { }
        Require(await forward.PingAsync(41) == 42 && await reverse.PingAsync(21) == 22);
    }

    [Test]
    public async Task ServerGoAwayWaitsForBothDirectionsBeforeClosingTheTransport()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var ready = Completion<IPeerSession>();
        var release = Completion<bool>();
        var hub = new ConnectionBehaviorService
        {
            SlowUnaryStarted = Completion<string>(),
            ContinueSlowUnary = release.Task
        };
        var device = new ConnectionBehaviorService
        {
            SlowUnaryStarted = Completion<string>(),
            ContinueSlowUnary = release.Task
        };
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .AddService<IConnectionBehaviorService>(hub)
            .OnPeerConnected(ready.CapturePeer);
        var port = Port(builder);
        await using var server = builder.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseRequestTimeout().AddService<IConnectionBehaviorService>(device).Build();
        await client.ConnectAsync(ct);
        var peer = await ready.Task.WaitAsync(ct);
        var forward = client.GetProxy<IConnectionBehaviorService>().SlowAsync(101, ct).AsTask();
        var reverse = peer.GetProxy<IConnectionBehaviorService>().SlowAsync(102, ct).AsTask();
        await Task.WhenAll(hub.SlowUnaryStarted!.Task, device.SlowUnaryStarted!.Task).WaitAsync(ct);
        var stopping = server.StopAsync(TimeSpan.FromSeconds(10), ct).AsTask();
        try
        {
            while (peer.State == PeerSessionState.Active)
                await Task.Delay(1, ct);
            Require(peer.State == PeerSessionState.Draining && !stopping.IsCompleted);
            Require(!server.Peers.TryGetSessionById(peer.SessionId, out _));
        }
        finally { release.TrySetResult(true); }
        Require(await reverse.WaitAsync(ct) == 102 && await forward.WaitAsync(ct) == 101);
        await stopping.WaitAsync(ct);
    }

    [Test]
    public async Task RejectedReverseCredentialsNeverPublishAPeer()
    {
        await CheckRejectedReverseCredentialsAsync(expired: false);
        await CheckRejectedReverseCredentialsAsync(expired: true);
    }

    private static async Task CheckRejectedReverseCredentialsAsync(bool expired)
    {
        var expires = DateTimeOffset.UtcNow.AddDays(1);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var rejected = Completion<bool>();
        var connected = 0;
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UsePeerAuthenticator(Credentials(7))
            .OnPeerConnected(_ =>
            {
                Interlocked.Increment(ref connected);
                return ValueTask.CompletedTask;
            });
        var port = Port(builder);
        await using var server = builder.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseRequestTimeout()
            .UseTimeProvider(new SharpLink.UnitTests.Runtime.ManualTimeProvider(expires))
            .AddService<IWirePeerProbe>(new Probe())
            .UsePeerAuthenticator(SharpLinkAuthenticator.CreateServer((request, _) =>
            {
                rejected.TrySetResult(request.Payload.Span.SequenceEqual(new byte[] { 7 }));
                return ValueTask.FromResult(expired
                    ? SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("hub", expiresAt: expires))
                    : SharpLinkAuthenticationResult.Reject());
            })).Build();
        try { await client.ConnectAsync(ct); }
        catch (SharpLinkException) when (rejected.Task.IsCompletedSuccessfully) { }
        Require(await rejected.Task.WaitAsync(ct));
        // Let the handshake reach its own terminal before stopping the dialer.
        while (((SharpLinkServer)server).ConnectionAdmission.ActiveConnections != 0 && Volatile.Read(ref connected) == 0)
            await Task.Delay(1, ct);
        await client.StopAsync(ct);
        Require(Volatile.Read(ref connected) == 0 && server.Peers.ActiveSessionCount == 0);
    }

    [Test]
    public async Task UnilateralOptInLeavesTheConnectionOneWay()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .AddService<IConnectionBehaviorService>(new ConnectionBehaviorService()).EnablePeerRpc();
        var port = Port(builder);
        await using var server = builder.Build();
        await server.StartAsync(timeout.Token);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port).UseRequestTimeout().Build();
        await client.ConnectAsync(timeout.Token);
        Require(await client.GetProxy<IConnectionBehaviorService>().PingAsync(1) == 2);
        Require(server.Peers.ActiveSessionCount == 0);
    }

    private static int Port(SharpLinkServerBuilder builder) => ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
    private static TaskCompletionSource<T> Completion<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static ISharpLinkClientAuthenticator Credentials(byte id)
        => SharpLinkAuthenticator.CreateClient(_ => ValueTask.FromResult<ReadOnlyMemory<byte>>(new byte[] { id }));

    private static ISharpLinkClient Worker(int port, byte id, IPeerPoolProbe? probe = null)
    {
        var builder = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseRequestTimeout()
            .UseAuthenticator(Credentials(id))
            .UsePeerAuthenticator(SharpLinkAuthenticator.CreateServer(static (request, _) =>
                ValueTask.FromResult(request.Payload.Span.SequenceEqual(new byte[] { 42 })
                    ? SharpLinkAuthenticationResult.Authenticate(
                        new SharpLinkAuthenticationContext("hub", "fleet", ["control"]))
                    : SharpLinkAuthenticationResult.Reject())))
            .AddService<IConnectionBehaviorService>(new ConnectionBehaviorService { EndpointId = $"device-{id}" });
        if (probe is not null) builder.AddService<IPeerPoolProbe>(probe);
        return builder.Build();
    }

    private const int BlockBytes = 64 * 1024;

    private static async IAsyncEnumerable<byte[]> Blocks()
    {
        for (byte i = 0; i < 4; i++)
        {
            await Task.Yield();
            var block = new byte[BlockBytes];
            block[0] = i;
            yield return block;
        }
    }

    private static void Require(bool condition, [CallerArgumentExpression(nameof(condition))] string? expression = null)
    {
        if (!condition)
            throw new InvalidOperationException(expression);
    }

    private sealed class Probe : IWirePeerProbe
    {
        internal readonly TaskCompletionSource<int> Notified = Completion<int>();
        internal Func<string, ValueTask<string>>? Reenter { get; set; }
        public ValueTask<string> BounceAsync(SharpLinkCallContextValue context = default)
            => Reenter!(context.SessionId!);
        public ValueTask NotifyAsync(int value)
        {
            Notified.TrySetResult(value);
            return ValueTask.CompletedTask;
        }
        public async ValueTask<int> SumAsync(
            IAsyncEnumerable<byte[]> left, IAsyncEnumerable<byte[]> right, CancellationToken cancellationToken)
        {
            var total = 0;
            await foreach (var item in left.WithCancellation(cancellationToken))
                total += item.Length;
            await foreach (var item in right.WithCancellation(cancellationToken))
                total += item.Length;
            return total;
        }
    }
}

[RpcContract]
public interface IWirePeerProbe : IService
{
    [NonCancellable]
    ValueTask<string> BounceAsync(SharpLinkCallContextValue context = default);
    [Oneway, NonCancellable]
    ValueTask NotifyAsync(int value);
    ValueTask<int> SumAsync(
        IAsyncEnumerable<byte[]> left, IAsyncEnumerable<byte[]> right, CancellationToken cancellationToken);
}
