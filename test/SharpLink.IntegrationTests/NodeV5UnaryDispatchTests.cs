namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public async Task UnaryDispatchPreservesInterceptorFactsAndIndependentSnapshots()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = "n5-unary-entry-" + Guid.NewGuid().ToString("N");
        var identity = new SharpLinkAuthenticationContext("local-test", "west");
        var verifier = SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(
            SharpLinkAuthenticationResult.Authenticate(identity)));
        var credentials = SharpLinkAuthenticator.CreateClient(_ => ValueTask.FromResult<ReadOnlyMemory<byte>>(new byte[] { 1 }));
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).Authenticate("api", verifier).Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).UseCredentials("hub", credentials).Build();
        var snapshots = new CallContextDemandService();
        var values = new ValueFactsService();
        await using var first = await server.CreateServiceAsync<ICallContextDemandService>(snapshots, Expose.On("api"), ct);
        await using var second = await server.CreateServiceAsync<IValueFactsService>(values, Expose.On("api"), ct);
        var observed = new List<SharpLinkUnaryCallContext>();
        await server.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.Response<int>((value, context) =>
        {
            observed.Add(context);
            return value;
        })], cancellationToken: ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.ConnectAsync("hub", ct);
        var options = new RpcProxyOptions { Metadata = new SharpLinkMetadata(new KeyValuePair<string, string>("tag", "one")) };
        var proxy = peer.CreateProxy<ICallContextDemandService>(options).Service;
        Check(await proxy.PlainAsync(42) == 42, "The context-free call lost its result.");
        await proxy.ChildAsync();
        var retained = snapshots.ChildSnapshot;
        await peer.GetProxy<ICallContextDemandService>().ChildAsync();
        Check(await peer.CreateProxy<IValueFactsService>(options).Service.ReadAsync() == "one", "A value lost its metadata.");
        var session = server.Peers.Sessions.Single().SessionId;
        Check(observed.Count == 3 && observed.All(c => c.RequestId > 0 && c.Call.SessionId == session &&
            c.Call.Authentication?.TenantId == "west" && c.GetRemainingDeadline() > TimeSpan.Zero) &&
            observed[0].Call.Metadata?[0].Value == "one" && observed[2].Call.Metadata == null,
            "The interceptor lost the original session, identity, deadline or request metadata.");
        Check(retained?.SessionId == session && retained.Metadata?[0].Value == "one" &&
            snapshots.ChildSnapshot is { Metadata: null } latest && latest.SessionId == session &&
            !ReferenceEquals(retained, latest) && values.LastRead.SessionId == session,
            "A subsequent call changed retained invocation facts.");
    }

    [Test]
    public async Task FailedSingletonActivationIsRetriedAndOnlyTheCurrentGenerationIsBorrowed()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = "n5-singleton-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("rpc", pipe).AllowAnonymous("rpc").Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("rpc", pipe).AllowAnonymous("rpc").Build();
        var attempts = 0;
        var original = new Counter(1);
        await using var registration = await server.CreateServiceAsync<INodeV5Counter>(_ =>
            Interlocked.Increment(ref attempts) == 1 ? throw new InvalidOperationException("first activation") : original,
            RpcLifetime.Singleton, Expose.On("rpc"), ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.ConnectAsync("rpc", ct);
        var proxy = peer.GetProxy<INodeV5Counter>();
        await ExpectAsync<SharpLinkException>(() => proxy.Add(0, ct).AsTask(),
            error => error.Code == SharpLinkErrorCode.RemoteError);
        for (int i = 0; i < 8; i++)
            Check(await proxy.Add(i, ct) == i + 1, "The successful activation was not reused.");
        Check(attempts == 2 && original.Released == 0, "A failed activation was cached or a shared instance was released.");
        var contract = client.ResolveContract(typeof(INodeV5Counter)).Contract;
        var routes = await peer.Bind(new(contract.ContractId, default, contract.Methods)).WaitAsync(ct);
        var replacement = new Counter(2);
        var change = await registration.ReplaceServiceAsync(replacement, cancellationToken: ct);
        await change.Retirement.WaitAsync(ct);
        // Local generation disposal and remote invalidation have separate acknowledgements.
        while (!routes.Retired) await Task.Delay(1, ct);
        Check(original.Released == 1 && await proxy.Add(40, ct) == 42 && attempts == 2,
            "A reused lease held the retired singleton or its factory.");
        await (await registration.RemoveServiceAsync(cancellationToken: ct)).Retirement.WaitAsync(ct);
        Check(original.Released == 1 && replacement.Released == 0, "A borrowed replacement acquired ownership.");
    }
}
