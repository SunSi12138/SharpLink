using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public async Task IdentityEndpointWaitsForTheInvocableDirectionWithinItsTenant()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = "n5-direction-" + Guid.NewGuid().ToString("N");
        var verifier = SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(
            SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("peer", "tenant", ["read"]))));
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("service", pipe).ListenPipe("sender", pipe + "-out")
            .AllowAnonymous("service", "sender").OutboundOnly("sender").Build();
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("service"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("out", pipe + "-out").DialPipe("hub", pipe)
            .Authenticate("hub", verifier).Authenticate("out", verifier).Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var first = await client.ConnectAsync("out", ct);
        var endpoint = client.Peers.GetEndpoint("peer", "tenant", "read");
        Check(first.PeerId == "peer" && !first.CanInvoke && !endpoint.TryGetSession(out _),
            "An inbound-only session was offered as a callable peer.");
        var proxy = endpoint.CreateProxy<INodeV5Counter>(new() { WaitForReconnect = true });
        var pending = proxy.Service.Add(41, ct).AsTask();
        Check(!pending.IsCompleted, "A non-callable session ended a reconnect wait.");
        var second = await client.ConnectAsync("hub", ct);
        Check(await pending.WaitAsync(ct) == 42 && first.IsActive && endpoint.TryGetSession(out var selected) &&
            ReferenceEquals(selected, second), "The callable peer was not selected.");
    }

    [Test]
    public async Task TargetWithoutRequiredContractsStillNeedsAnInvocableDirection()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = guard.Token;
        var pipe = "n5-eligibility-" + Guid.NewGuid().ToString("N");
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).ListenPipe("disabled", pipe + "-out")
            .AllowAnonymous("api", "disabled").OutboundOnly("disabled")
            .OnPeerConnected(peer =>
            {
                if (peer.EndpointName == "disabled") connected.TrySetResult();
                return default;
            }).Build();
        await using var registration = await server.CreateServiceAsync<INodeV5Counter>(new Counter(2), Expose.On("api"), token);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).DialPipe("disabled", pipe + "-out")
            .AllowAnonymous("hub", "disabled").Build();
        await Task.WhenAll(server.StartAsync(token), client.StartAsync(token));
        await using var target = await client.CreateTargetAsync("target", new(["hub"]), token);
        await target.WaitForReadyAsync(TimeSpan.FromSeconds(5), token);
        var next = target.ReplaceAsync(new(["disabled"]), TimeSpan.FromSeconds(1), cancellationToken: token).AsTask();
        await connected.Task.WaitAsync(token);
        await ExpectAsync<RpcChangeException>(() => next, e => e.Code == RpcChangeCode.DeadlineExceeded);
        Check(target.Revision == 1 && target.Status.IsReady && await target.GetProxy<INodeV5Counter>().Add(40, token) == 42,
            "A receive-only replacement displaced the healthy target.");
    }

    [Test]
    public async Task AResolverIgnoringCancellationCannotExceedTheBudgetOrPublishALateResult()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = guard.Token;
        var clock = new ManualTimeProvider();
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(clock)).Build();
        await node.StartAsync(token);
        await using var target = await node.CreateTargetAsync("offline", new([]), token);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<NodeTargetResolution>(TaskCreationOptions.RunContinuationsAsynchronously);
        var refresh = target.RefreshAsync(ct =>
        {
            started.TrySetResult(ct);
            return new(release.Task);
        }, TimeSpan.FromMinutes(1), token).AsTask();
        try
        {
            var resolverToken = await started.Task.WaitAsync(token);
            clock.Advance(TimeSpan.FromMinutes(1));
            await ExpectAsync<RpcChangeException>(() => refresh.WaitAsync(token),
                e => e.Code == RpcChangeCode.DeadlineExceeded && resolverToken.IsCancellationRequested);
        }
        finally { release.TrySetResult(new(42, new([]))); }
        var receipt = await target.RefreshAsync(_ => ValueTask.FromResult(new NodeTargetResolution(1, new([]))),
            TimeSpan.FromSeconds(1), token);
        Check(receipt != null && target.Revision == 2, "Late resolution superseded a valid result.");
    }
}
