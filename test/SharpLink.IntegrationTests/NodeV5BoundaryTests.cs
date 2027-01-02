using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public async Task StoppingWithoutAnyPeerWakesReconnectUnderAFrozenClock()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var client = SharpLinkNode.CreateBuilder()
            .ConfigureRuntime(b => b.UseTimeProvider(new ManualTimeProvider())).Build();
        await client.StartAsync(guard.Token);
        var proxy = client.Peers.GetEndpoint("absent").CreateProxy<INodeV5Counter>(new() { WaitForReconnect = true });
        var pending = proxy.Service.Add(1, guard.Token).AsTask();
        Check(!pending.IsCompleted, "A reconnecting call failed before stop.");
        await client.StopAsync(TimeSpan.Zero, guard.Token);
        await ExpectAsync<SharpLinkException>(() => pending.WaitAsync(guard.Token), e => e.Code == SharpLinkErrorCode.Unavailable);
        await client.DisposeAsync().AsTask().WaitAsync(guard.Token);
    }

    [Test]
    public async Task ReuseChecksTheRequiredBindingAfterItsOwnerHasGone()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = "n5-rebind-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var first = await server.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub")
            .RequireContract<INodeV5Counter>("hub").Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.ConnectAsync("hub", ct);
        var contract = client.ResolveContract(typeof(INodeV5Counter)).Contract;
        var routes = await peer.Bind(new(contract.ContractId, default, contract.Methods));
        // Bind can return the handshake cache before the listener has published.
        // First prove that this live session can dispatch through the original grant.
        Check(await peer.GetProxy<INodeV5Counter>().Add(41, ct) == 42 && !routes.Retired,
            "The original grant was not usable before withdrawal.");
        var invalidated = peer.SchemaCatalogChanged;
        await first.DisposeAsync();
        await invalidated.WaitAsync(ct);
        Check(routes.Retired && peer.IsActive, "Closing the session cannot replace grant invalidation.");
        await ExpectAsync<SharpLinkException>(() => client.ConnectAsync("hub", ct), e => e.Code == SharpLinkErrorCode.NotFound);
        await using var next = await server.CreateServiceAsync<INodeV5Counter>(new Counter(2), Expose.On("api"), ct);
        var peers = await Task.WhenAll(Enumerable.Range(0, 100).Select(_ => client.ConnectAsync("hub", ct)));
        Check(peers.All(p => ReferenceEquals(p, peer)), "A failed rebind caused connection churn.");
        Check(await peer.GetProxy<INodeV5Counter>().Add(40, ct) == 42, "Reused stale binding.");
    }

    [Test]
    public async Task StreamRejectionWakesAReaderBlockedOnAnotherCallsOnlyCreditSlot()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = "n5-credit-wake-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api")
            .UseLimits(new() { MaxCallsPerIdentity = 1 }).Build();
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub")
            .UseLimits(new() { MaxPayloadBytes = 4096, ReceiveBytes = 4096 }).Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.ConnectAsync("hub", ct);
        var proxy = peer.GetProxy<INodeV5Counter>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async IAsyncEnumerable<int> Hold([EnumeratorCancellation] CancellationToken token = default)
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            yield return 41;
        }
        await using var held = proxy.Map(Hold(ct), ct).GetAsyncEnumerator(ct);
        var pending = held.MoveNextAsync().AsTask();
        try
        {
            await entered.Task.WaitAsync(ct);
            Check(peer.ReservedStreamBytes == 4096, "The first stream did not reserve the full window.");
            await using var rejected = proxy.Count(1, ct).GetAsyncEnumerator(ct);
            await ExpectAsync<SharpLinkException>(() => rejected.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct),
                e => e.Code == SharpLinkErrorCode.ResourceExhausted);
            Check(peer.ReservedStreamBytes == 4096, "A rejected reader returned another stream's slot.");
        }
        finally { release.TrySetResult(); }
        Check(await pending && held.Current == 42 && !await held.MoveNextAsync(), "The owner of the slot was interrupted.");
        Check(peer.ReservedStreamBytes == 0, "The owner failed to release its slot.");
    }
}
