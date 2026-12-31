namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task PartialGrantsAreFilteredBeforeBothPreferredAndBalancedSelection(bool balance)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var pipe = "n5-selection-" + Guid.NewGuid().ToString("N");
        await using var first = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var second = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe + "b").AllowAnonymous("api").Build();
        await using var restricted = await first.CreateServiceAsync<INodeV5Counter>(new Counter(1),
            Expose.On("api").RequireMethodScope(nameof(INodeV5Counter.Add), "admin"), ct);
        await using var open = await second.CreateServiceAsync<INodeV5Counter>(new Counter(2), Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("a", pipe).AllowAnonymous("a")
            .DialPipe("b", pipe + "b").AllowAnonymous("b").Build();
        await Task.WhenAll(first.StartAsync(ct), second.StartAsync(ct), client.StartAsync(ct));
        await using var target = await client.CreateTargetAsync("both", new(["a", "b"]), ct);
        while (target.Status.ReadyEndpoints != 2) await Task.Delay(5, ct);
        var sessions = target.Current.SelectSessions().OrderBy(peer => peer.EndpointName, StringComparer.Ordinal).ToArray();
        var descriptor = client.ResolveContract(typeof(INodeV5Counter)).Contract;
        var view = new ContractView(descriptor.ContractId, default, descriptor.Methods);
        await Task.WhenAll(sessions.Select(peer => peer.Bind(view)));
        var selection = new RpcProxyOptions { BalancePreparedEndpoints = balance };
        // Present the limited endpoint first and bind both before a proxy is
        // created, so a preferred route cannot pass by a lucky connection order.
        var ordered = PeerChannel.Create<INodeV5Counter>(client, () => sessions, selection);
        var pooled = target.CreateProxy<INodeV5Counter>(selection);
        foreach (var proxy in new[] { ordered, pooled })
        {
            await proxy.PrepareAsync(TimeSpan.FromSeconds(5), ct);
            for (int turn = 0; turn < 6; turn++)
                Check(await proxy.Service.Add(40, ct) == 42, "A session without a method grant was selected.");
        }
        await ExpectAsync<SharpLinkException>(() => sessions[0].GetProxy<INodeV5Counter>().Add(40, ct).AsTask(),
            error => error.Code == SharpLinkErrorCode.AuthorizationDenied);
        await using var onlyRestricted = await client.CreateTargetAsync("limited", new(["a"]), ct);
        await onlyRestricted.WaitForReadyAsync(TimeSpan.FromSeconds(5), ct);
        await ExpectAsync<SharpLinkException>(() => onlyRestricted.GetProxy<INodeV5Counter>().Add(40, ct).AsTask(),
            error => error.Code == SharpLinkErrorCode.AuthorizationDenied);
        await using var quorum = await client.CreateTargetAsync("quorum", new(["a", "b"]) { MinimumReadyEndpoints = 2 }, ct);
        await quorum.WaitForReadyAsync(TimeSpan.FromSeconds(5), ct);
        await ExpectAsync<SharpLinkException>(() => quorum.GetProxy<INodeV5Counter>().Add(40, ct).AsTask(),
            error => error.Code == SharpLinkErrorCode.Unavailable);
    }

    [Test]
    public async Task LateRouteRetirementCannotForgetANewerBindingOrLeakRemoteCapacity()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var pipe = "n5-late-binding-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api")
            .UseLimits(new() { MaxRoutes = 5 }).Build();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var counter = new Counter(2)
        {
            Nested = async (value, token) =>
            {
                if (value == 42) return value;
                if (value == 2)
                {
                    entered.TrySetResult();
                    await resume.Task.WaitAsync(token);
                }
                throw new SharpLinkException(SharpLinkErrorCode.RouteRetired, "Downstream route retired.");
            }
        };
        await using var registration = await server.CreateServiceAsync<INodeV5Counter>(counter, Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub").Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.OpenSessionAsync("hub", ct);
        var proxy = peer.GetProxy<INodeV5Counter>();
        var late = proxy.Add(0, ct).AsTask();
        await entered.Task.WaitAsync(ct);
        await peer.ReleaseBindingsAsync<INodeV5Counter>(ct);
        var prepared = peer.CreateProxy<INodeV5Counter>(new() { RequireExplicitPreparation = true });
        await prepared.PrepareAsync(TimeSpan.FromSeconds(5), ct);
        resume.TrySetResult();
        await ExpectAsync<SharpLinkException>(() => late, e => e.Code == SharpLinkErrorCode.RouteRetired);
        Check(await prepared.Service.Add(40, ct) == 42, "Late error retired the replacement binding.");
        for (int turn = 0; turn < 10; turn++)
        {
            await ExpectAsync<SharpLinkException>(() => proxy.Add(1, ct).AsTask(), e => e.Code == SharpLinkErrorCode.RouteRetired);
            Check(await proxy.Add(40, ct) == 42, "Forwarded errors left remote route slots allocated.");
        }
    }
}
