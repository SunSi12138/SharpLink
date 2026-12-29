namespace SharpLink.IntegrationTests;

public sealed class PeerDtoSnapshotBudgetTests
{
    [Test]
    [Arguments(0, 4096)]
    [Arguments(8192, 0)]
    public async Task ReverseDuplexUsesLocalSnapshotLimitsAndIndependentPools(int listenerBytes, int dialerBytes)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var ready = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseRuntime(options => options.MaxPooledDtoSnapshotBytes = listenerBytes)
            .AddService<IPeerSnapshotEcho>(new Echo())
            .OnPeerConnected(peer => { ready.TrySetResult(peer); });
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = listener.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseRequestTimeout()
            .UseRuntime(options => options.MaxPooledDtoSnapshotBytes = dialerBytes)
            .AddService<IPeerSnapshotEcho>(new Echo()).Build();
        await client.ConnectAsync(ct);
        var peer = await ready.Task.WaitAsync(ct);
        var pair = await PeerFlowPair.CaptureAsync(client, peer, ct);
        var listenerContext = pair.Forward.Server.Session.RuntimeContext;
        var dialerContext = pair.Forward.Client.Session.RuntimeContext;
        var reverseClient = pair.Reverse.Client.Session.RuntimeContext;
        var reverseServer = pair.Reverse.Server.Session.RuntimeContext;
        if (ReferenceEquals(listenerContext, reverseClient) || ReferenceEquals(dialerContext, reverseServer))
            throw new InvalidOperationException("A reverse endpoint reused the physical runtime context.");

        // Both the input producer and the output producer size a generated nested DTO.
        // Only the two reverse contexts should have charged their idle pools so far.
        await RoundTripAsync(peer.GetProxy<IPeerSnapshotEcho>(), ct);
        CheckPool(reverseClient, listenerBytes, used: true);
        CheckPool(reverseServer, dialerBytes, used: true);
        CheckPool(listenerContext, listenerBytes, used: false);
        CheckPool(dialerContext, dialerBytes, used: false);

        await RoundTripAsync(client.GetProxy<IPeerSnapshotEcho>(), ct);
        CheckPool(listenerContext, listenerBytes, used: true);
        CheckPool(dialerContext, dialerBytes, used: true);
    }

    private static void CheckPool(SharpLinkRuntimeContext context, int budget, bool used)
    {
        if (context.Options.MaxPooledDtoSnapshotBytes != budget)
            throw new InvalidOperationException("The endpoint lost its configured DTO snapshot budget.");
        var pool = ((IRpcSnapshotPoolProvider)context.Codecs).SnapshotPools;
        if (budget == 0)
        {
            if (pool is not null)
                throw new InvalidOperationException("Disabled DTO snapshot retention created a pool.");
            return;
        }
        if (pool is null || pool.Remaining < 0 || (used ? pool.Remaining >= budget : pool.Remaining != budget))
            throw new InvalidOperationException("The DTO stream charged the wrong runtime pool.");
    }

    private static async Task RoundTripAsync(IPeerSnapshotEcho proxy, CancellationToken ct)
    {
        await using var reader = proxy.EchoAsync(Input(), ct).GetAsyncEnumerator(ct);
        if (!await reader.MoveNextAsync() || reader.Current is not { Text: "root", Child.Text: "leaf" } ||
            await reader.MoveNextAsync())
            throw new InvalidOperationException("The nested DTO failed to round-trip.");
    }

    private static async IAsyncEnumerable<SnapshotParent> Input()
    {
        await Task.Yield();
        yield return new SnapshotParent { Text = "root", Child = new() { Text = "leaf" } };
    }

    private sealed class Echo : IPeerSnapshotEcho
    {
        public async IAsyncEnumerable<SnapshotParent> EchoAsync(IAsyncEnumerable<SnapshotParent> input,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await foreach (var item in input.WithCancellation(ct))
                yield return item;
        }
    }
}

[RpcContract]
public interface IPeerSnapshotEcho : IService
{
    IAsyncEnumerable<SnapshotParent> EchoAsync(IAsyncEnumerable<SnapshotParent> input, CancellationToken ct);
}
