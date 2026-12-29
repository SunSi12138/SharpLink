namespace SharpLink.IntegrationTests;

public sealed class PeerInterceptorTests
{
    [Test]
    public async Task ReversePipelineAppliesToPhysicalAndLogicalProxiesOnly()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var ready = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var outbound = new Counter();
        var inbound = new Counter();
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .AddService<IPeerReentry>(new Echo())
            .UseAuthenticator(SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(
                SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("worker", "north")))))
            .RequireAuthentication()
            .AddPeerInterceptor(outbound)
            .AddPeerInterceptor(SharpLinkInterceptorRegistration.Around<int, int>(
                static (request, _, next) => request == -1 ? ValueTask.FromResult(-10) : next.InvokeAsync(request)))
            .AddPeerInterceptor(SharpLinkInterceptorRegistration.Request<int>(static (value, _) => value + 1))
            .AddPeerInterceptor(SharpLinkInterceptorRegistration.Response<int>(static (value, _) => value * 3))
            .AddPeerInterceptor(SharpLinkInterceptorRegistration.ResponseMessages<byte[]>(
                static (item, _) => [(byte)(item[0] * 2)]))
            .OnPeerConnected(peer => { ready.TrySetResult(peer); });
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = listener.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseRequestTimeout().UseTcp("127.0.0.1", port)
            .UseAuthenticator(SharpLinkAuthenticator.CreateClient(_ =>
                ValueTask.FromResult<ReadOnlyMemory<byte>>(new byte[] { 1 })))
            .AddService<IPeerReentry>(new Echo())
            .AddPeerInterceptor(inbound)
            .AddPeerInterceptor(SharpLinkInterceptorRegistration.Request<int>(static (value, _) => value * 2))
            .AddPeerInterceptor(SharpLinkInterceptorRegistration.Response<int>(static (value, _) => value + 4))
            .AddPeerInterceptor(SharpLinkInterceptorRegistration.ResponseMessages<byte[]>(
                static (item, _) => [(byte)(item[0] + 1)]))
            .Build();
        await client.ConnectAsync(ct);
        var physical = (await ready.Task.WaitAsync(ct)).GetProxy<IPeerReentry>();
        var logical = server.Peers.GetEndpoint("worker", "north").GetProxy<IPeerReentry>();

        if (await client.GetProxy<IPeerReentry>().EchoAsync(5, ct) != 5 || outbound.Calls != 0 || inbound.Calls != 0)
            throw new InvalidOperationException("A reverse interceptor ran on the forward path.");
        if (await logical.EchoAsync(-1, ct) != -10 || inbound.Calls != 0)
            throw new InvalidOperationException("A short circuit reached the reverse service.");
        if (await physical.EchoAsync(5, ct) != 48 || await logical.EchoAsync(1, ct) != 24)
            throw new InvalidOperationException("Reverse request or response transforms ran out of order.");
        await using var stream = logical.BlocksAsync(ct).GetAsyncEnumerator(ct);
        if (!await stream.MoveNextAsync() || stream.Current[0] != 12 || await stream.MoveNextAsync())
            throw new InvalidOperationException("Reverse stream item transforms did not compose.");
        if (outbound.Calls != 4 || inbound.Calls != 3)
            throw new InvalidOperationException("A reverse around stage ran an unexpected number of times.");
    }

    private sealed class Counter : ISharpLinkInterceptor
    {
        internal int Calls;
        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            Interlocked.Increment(ref Calls);
            return next.InvokeAsync(request);
        }
    }

    private sealed class Echo : IPeerReentry
    {
        public ValueTask<int> EchoAsync(int value, CancellationToken ct) => ValueTask.FromResult(value);
        public ValueTask<int> BounceAsync(int value, bool saturate, CancellationToken ct) => throw new NotSupportedException();

        public async IAsyncEnumerable<byte[]> BlocksAsync([EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            yield return [5];
        }
    }
}
