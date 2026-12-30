namespace SharpLink.IntegrationTests;

public sealed class PeerSynchronousReentryTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BothReadersProgressDuringSynchronousCallbacksAcrossCallShapes(bool intercept)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = guard.Token;
        var ready = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var pair = new Barrier(2);
        var hub = new Endpoint(100, 200, pair);
        var worker = new Endpoint(200, 100, pair);
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseRuntime(Limit).UsePeerDeadlinePropagation(false).AddService<ISynchronousPeer>(hub)
            .OnPeerConnected(ready.CapturePeer);
        if (intercept)
            listener.AddInterceptor(new CallbackInterceptor(hub));
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = listener.Build();
        await server.StartAsync(ct);
        var dialer = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseRuntime(Limit).UseRequestTimeout().UsePeerDeadlinePropagation(false)
            .AddService<ISynchronousPeer>(worker);
        if (intercept)
            dialer.AddPeerInterceptor(new CallbackInterceptor(worker));
        await using var client = dialer.Build();
        await client.ConnectAsync(ct);
        var peer = await ready.Task.WaitAsync(ct);
        var forward = worker.Other = client.GetProxy<ISynchronousPeer>();
        var reverse = hub.Other = peer.GetProxy<ISynchronousPeer>();

        // Disable deadline propagation on both sides. A reader still has to
        // accept the opposite request and forward the reply on this same socket.
        await Task.WhenAll(CheckAsync(forward, hub, 200), CheckAsync(reverse, worker, 100)).WaitAsync(ct);
        if (pair.CurrentPhaseNumber != (intercept ? 14 : 7))
            throw new InvalidOperationException("A handler or interceptor skipped its nested RPC.");
        if (peer.State != PeerSessionState.Active ||
            (await client.CheckHealthAsync(ct)).Outcome != SharpLinkHealthProbeOutcome.Success)
            throw new InvalidOperationException("Synchronous callbacks interrupted the original connection.");

        static void Limit(SharpLinkRuntimeOptions options)
            => options.FlowControl.MaxConcurrentCallsPerConnection = 4;

        async Task CheckAsync(ISynchronousPeer target, Endpoint service, int callbackId)
        {
            Require(await target.BounceAsync(1) == callbackId + 1);
            await target.AckAsync(2, ct);
            Require(await target.UploadAsync(3, Items(), Items(), ct) == callbackId + 3 + 12);
            await CheckStreamAsync(target.DownloadAsync(4, ct), callbackId + 4);
            await CheckStreamAsync(target.DuplexAsync(5, Items(), ct), callbackId + 5);
            await target.NotifyAsync(6);
            Require(await service.Notification.Task.WaitAsync(ct) == callbackId + 6);
            await target.NotifyInputAsync(7, Items());
            Require(await service.InputNotification.Task.WaitAsync(ct) == callbackId + 7 + 6);
        }

        async Task CheckStreamAsync(IAsyncEnumerable<int> values, int seed)
        {
            var index = 0;
            await foreach (var value in values.WithCancellation(ct))
                Require(value == seed + ++index);
            Require(index == 3);
        }
    }

    [Test]
    public async Task UnilateralOfferKeepsTheOrdinaryBorrowedArgumentPath()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .EnablePeerRpc().AddService<IConnectionBehaviorService>(new ConnectionBehaviorService())
            .UseRuntime(options => options.FlowControl.MaxDecodedBytesInFlightPerServer = 1);
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = listener.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseRequestTimeout().RequireContract<IConnectionBehaviorService>().Build();
        await client.ConnectAsync(ct);
        // An uncompressed four-byte scalar needs no decoded copy on an ordinary socket.
        Require(await client.GetProxy<IConnectionBehaviorService>().PingAsync(41).AsTask().WaitAsync(ct) == 42);
        Require(server.Peers.ActiveSessionCount == 0);
    }

    [Test]
    [Arguments(SharpLinkServiceLifetime.Singleton)]
    [Arguments(SharpLinkServiceLifetime.Connection)]
    [Arguments(SharpLinkServiceLifetime.Call)]
    public async Task ListenerFactoryCanWaitSynchronouslyForTheDialer(SharpLinkServiceLifetime lifetime)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var ready = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .OnPeerConnected(ready.CapturePeer)
            .ReplaceService<IConnectionBehaviorService>(_ =>
            {
                var peer = ready.Task.WaitAsync(ct).GetAwaiter().GetResult();
                var response = peer.GetProxy<IConnectionBehaviorService>().GetEndpointIdAsync()
                    .AsTask().WaitAsync(ct).GetAwaiter().GetResult();
                return new ConnectionBehaviorService { EndpointId = $"from-{response}" };
            }, lifetime);
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = listener.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseRequestTimeout()
            .AddService<IConnectionBehaviorService>(new ConnectionBehaviorService { EndpointId = "dialer" })
            .Build();
        await client.ConnectAsync(ct);
        await ready.Task.WaitAsync(ct);
        var proxy = client.GetProxy<IConnectionBehaviorService>();
        Require(await proxy.GetEndpointIdAsync().AsTask().WaitAsync(ct) == "from-dialer");
    }

    private static async IAsyncEnumerable<int> Items()
    {
        await Task.CompletedTask;
        yield return 1;
        yield return 2;
        yield return 3;
    }

    private static void Require(bool condition)
    {
        if (!condition)
            throw new InvalidOperationException("Wrong synchronous callback result or stream payload.");
    }

    private sealed class CallbackInterceptor(Endpoint endpoint) : ISharpLinkInterceptor
    {
        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            // Echo is the only long result and is the leaf of the callback.
            if (typeof(TResponse) != typeof(long))
                endpoint.Callback(10);
            return next.InvokeAsync(request);
        }
    }

    private sealed class Endpoint(int id, int otherId, Barrier pair) : ISynchronousPeer
    {
        internal ISynchronousPeer Other = null!;
        internal readonly TaskCompletionSource<int> Notification = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<int> InputNotification = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal int Callback(int value)
        {
            // Both handlers must be synchronously waiting before either issues
            // its nested request. Bound both waits even if a reader regresses.
            var timeout = TimeSpan.FromSeconds(10);
            if (!pair.SignalAndWait(timeout))
                throw new TimeoutException("The other direction could not enter user code.");
            var echo = Other.EchoAsync(value).AsTask().WaitAsync(timeout).GetAwaiter().GetResult();
            Require(echo == otherId + value);
            return checked((int)echo);
        }

        public ValueTask<long> EchoAsync(int value) => ValueTask.FromResult((long)id + value);
        public ValueTask<int> BounceAsync(int value) => ValueTask.FromResult(Callback(value));

        public ValueTask AckAsync(int value, CancellationToken ct)
        {
            Callback(value);
            return default;
        }

        public async ValueTask<int> UploadAsync(
            int seed, IAsyncEnumerable<int> first, IAsyncEnumerable<int> second, CancellationToken ct)
        {
            var result = Callback(seed);
            await foreach (var item in first.WithCancellation(ct))
                result += item;
            await foreach (var item in second.WithCancellation(ct))
                result += item;
            return result;
        }

        public IAsyncEnumerable<int> DownloadAsync(int seed, CancellationToken ct)
            => AddAsync(Callback(seed), Items(), ct);

        public IAsyncEnumerable<int> DuplexAsync(int seed, IAsyncEnumerable<int> values, CancellationToken ct)
            => AddAsync(Callback(seed), values, ct);

        private static async IAsyncEnumerable<int> AddAsync(
            int seed, IAsyncEnumerable<int> values, [EnumeratorCancellation] CancellationToken ct)
        {
            await foreach (var item in values.WithCancellation(ct))
                yield return seed + item;
        }

        public ValueTask NotifyAsync(int value)
        {
            Notification.TrySetResult(Callback(value));
            return default;
        }

        public async ValueTask NotifyInputAsync(int seed, IAsyncEnumerable<int> values)
        {
            var result = Callback(seed);
            await foreach (var item in values)
                result += item;
            InputNotification.TrySetResult(result);
        }
    }
}

[RpcContract]
public interface ISynchronousPeer : IService
{
    [NonCancellable]
    ValueTask<long> EchoAsync(int value);
    [NonCancellable]
    ValueTask<int> BounceAsync(int value);
    ValueTask AckAsync(int value, CancellationToken ct);
    ValueTask<int> UploadAsync(int seed, IAsyncEnumerable<int> first, IAsyncEnumerable<int> second, CancellationToken ct);
    IAsyncEnumerable<int> DownloadAsync(int seed, CancellationToken ct);
    IAsyncEnumerable<int> DuplexAsync(int seed, IAsyncEnumerable<int> values, CancellationToken ct);
    [Oneway, NonCancellable]
    ValueTask NotifyAsync(int value);
    [Oneway, NonCancellable]
    ValueTask NotifyInputAsync(int seed, IAsyncEnumerable<int> values);
}
