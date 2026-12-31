namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public async Task HandshakeRequiresBothContractViewsAndNeverPublishesAPartialSession()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var accepted = new TaskCompletionSource<PeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = SharpLinkNode.CreateBuilder().ListenTcp("tcp", IPAddress.Loopback, 0)
            .RequireContract<INodeV5Counter>("tcp").AllowAnonymous("tcp")
            .OnPeerConnected(peer => { accepted.TrySetResult(peer); return default; }).Build();
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("tcp"), ct);
        await server.StartAsync(ct);
        var port = ((IPEndPoint)server.GetLocalEndPoint("tcp")!).Port;
        await using var client = SharpLinkNode.CreateBuilder().DialTcp("hub", "127.0.0.1", port)
            .RequireContract<INodeV5Counter>("hub").AllowAnonymous("hub").Build();
        await client.StartAsync(ct);
        await ExpectAsync<SharpLinkException>(() => client.OpenSessionAsync("hub", ct), ex => ex.Code == SharpLinkErrorCode.NotFound);
        Check(!accepted.Task.IsCompleted && client.Peers.Sessions.Count == 0, "Published an incomplete contract set.");
        await using var callback = await client.CreateServiceAsync<INodeV5Counter>(new Counter(2), Expose.On("hub"), ct);
        var peer = await client.OpenSessionAsync("hub", ct);
        var other = await accepted.Task.WaitAsync(ct);
        Check(await peer.GetProxy<INodeV5Counter>().Add(41, ct) == 42, "Missing forward binding.");
        Check(await other.GetProxy<INodeV5Counter>().Add(40, ct) == 42, "Missing reverse binding.");
    }

    [Test]
    public async Task HandshakeRejectsBadCredentialsAndHiddenMethodsCannotBeDiscoveredOrBound()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var verifier = SharpLinkAuthenticator.CreateServer((request, _) => ValueTask.FromResult(
            request.Payload.Span.SequenceEqual(new byte[] { 7 })
                ? SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("user", "tenant", ["read"]))
                : SharpLinkAuthenticationResult.Reject()));
        await using var server = SharpLinkNode.CreateBuilder().ListenTcp("tcp", IPAddress.Loopback, 0)
            .Authenticate("tcp", verifier).AllowDiscovery("tcp").Build();
        var exposure = Expose.On("tcp").RequireMethodScope(nameof(INodeV5Counter.Add), "write").RequireScope("read");
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(new Counter(1), exposure, ct);
        await server.StartAsync(ct);
        var port = ((IPEndPoint)server.GetLocalEndPoint("tcp")!).Port;
        var value = new byte[] { 0 };
        var credentials = SharpLinkAuthenticator.CreateClient(_ => ValueTask.FromResult<ReadOnlyMemory<byte>>(value));
        await using var client = SharpLinkNode.CreateBuilder().DialTcp("hub", "127.0.0.1", port)
            .UseCredentials("hub", credentials).Build();
        await client.StartAsync(ct);
        await ExpectAsync<SharpLinkException>(() => client.OpenSessionAsync("hub", ct),
            error => error.Code == SharpLinkErrorCode.AuthenticationRejected);
        value[0] = 7;
        var session = await client.OpenSessionAsync("hub", ct);
        Check(!session.IsBidirectionalEnabled && !session.CanReceive && session.CanInvoke, "Credentials enabled unauthorized callbacks.");
        Check(session.Authentication == null, "Sending credentials granted the remote an identity.");
        Check((await session.ListSchemasAsync(ct)).Count == 0, "Unauthorized schema leaked.");
        await ExpectAsync<SharpLinkException>(() => session.GetProxy<INodeV5Counter>().Add(41, ct).AsTask(),
            ex => ex.Code == SharpLinkErrorCode.AuthorizationDenied);
        Check(server.AdmissionSnapshot.Active == 0, "Unauthorized method took an admission lease.");
        await using var allowed = session.GetProxy<INodeV5Counter>().Count(1, ct).GetAsyncEnumerator(ct);
        Check(await allowed.MoveNextAsync() && allowed.Current == 1, "An unrelated scope blocked an authorized method.");
    }
}
