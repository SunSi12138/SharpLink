namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task NestedCallbacksKeepIndependentMethodScopesOnOneSession(bool reverse)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var pipe = "n5-scopes-" + Guid.NewGuid().ToString("N");
        var accepted = new TaskCompletionSource<PeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Both endpoints see the same subject name. Each endpoint verifies its own caller.
        var east = RolloutIdentity("east", "add");
        var west = RolloutIdentity("west", "count");
        await using var listener = SharpLinkNode.CreateBuilder().ListenPipe("rpc", pipe)
            .Authenticate("rpc", reverse ? west : east)
            .OnPeerConnected(peer => { accepted.TrySetResult(peer); return default; }).Build();
        await using var dialer = SharpLinkNode.CreateBuilder().DialPipe("rpc", pipe)
            .Authenticate("rpc", reverse ? east : west).Build();

        var receiver = reverse ? dialer : listener;
        var caller = reverse ? listener : dialer;
        var exposure = Expose.On("rpc")
            .RequireMethodScope(nameof(INodeV5Counter.Add), "add")
            .RequireMethodScope(nameof(INodeV5Counter.Count), "count");
        int calls = 0, unexpected = 0;
        var service = new Counter(1);
        var callback = new Counter(20)
        {
            Nested = (value, _) =>
            {
                Interlocked.Increment(ref unexpected);
                return ValueTask.FromResult(value);
            }
        };
        await using var serviceRegistration = await receiver.CreateServiceAsync<INodeV5Counter>(_ => service,
            RpcLifetime.Singleton, exposure, ct);
        await using var callbackRegistration = await caller.CreateServiceAsync<INodeV5Counter>(_ => callback,
            RpcLifetime.Singleton, exposure, ct);
        await Task.WhenAll(listener.StartAsync(ct), dialer.StartAsync(ct));
        var outgoing = await dialer.OpenSessionAsync("rpc", ct);
        var incoming = await accepted.Task.WaitAsync(ct);
        var forward = reverse ? incoming : outgoing;
        var back = reverse ? outgoing : incoming;
        Check(forward.IsBidirectionalEnabled && back.IsBidirectionalEnabled && forward.PeerId == "peer" &&
            back.PeerId == "peer" && back.Authentication is { TenantId: "east" } add && add.Scopes.SetEquals(["add"]) &&
            forward.Authentication is { TenantId: "west" } count && count.Scopes.SetEquals(["count"]),
            "The two ends did not retain their independent identities.");
        var requestProxy = forward.GetProxy<INodeV5Counter>();
        var callbackProxy = back.GetProxy<INodeV5Counter>();
        service.Nested = async (value, token) =>
        {
            Interlocked.Increment(ref calls);
            // The outer caller may Add. Its callee may only Count on the return path.
            await ExpectAsync<SharpLinkException>(() => callbackProxy.Add(value, token).AsTask(),
                e => e.Code == SharpLinkErrorCode.AuthorizationDenied);
            await using var items = callbackProxy.Count(2, token).GetAsyncEnumerator(token);
            foreach (var expected in new[] { 20, 21 })
            {
                Check(await items.MoveNextAsync() && items.Current == expected, "The callback lost its own stream grant.");
                value += items.Current;
            }
            Check(!await items.MoveNextAsync(), "The callback returned an extra item.");
            return value;
        };

        for (var turn = 1; turn <= 2; ++turn)
        {
            await ExpectAsync<SharpLinkException>(async () =>
            {
                await using var denied = requestProxy.Count(1, ct).GetAsyncEnumerator(ct);
                _ = await denied.MoveNextAsync();
            }, e => e.Code == SharpLinkErrorCode.AuthorizationDenied);
            Check(await requestProxy.Add(0, ct) == 42, "A rejected method displaced an authorized call.");
            while (receiver.AdmissionSnapshot.Active != 0 || caller.AdmissionSnapshot.Active != 0 ||
                forward.ReservedStreamBytes != 0 || back.ReservedStreamBytes != 0) await Task.Delay(1, ct);
            Check(calls == turn && callback.Produced == 2 * turn && unexpected == 0 && service.Produced == 0 &&
                receiver.AdmissionSnapshot == default && caller.AdmissionSnapshot == default &&
                receiver.AdmissionRejections == default && caller.AdmissionRejections == default &&
                caller.Peers.Sessions.Single() == forward && receiver.Peers.Sessions.Single() == back,
                "A refusal reached a handler, consumed quota or changed the shared session.");
        }

        await Task.WhenAll(listener.StopAsync(TimeSpan.FromSeconds(5), ct), dialer.StopAsync(TimeSpan.FromSeconds(5), ct));
        await Task.WhenAll(forward.Completion, back.Completion).WaitAsync(ct);
        Check(listener.RegisteredSessionCount == 0 && dialer.RegisteredSessionCount == 0 &&
            serviceRegistration.LastChange.Retirement.ReferencesReleased &&
            callbackRegistration.LastChange.Retirement.ReferencesReleased &&
            service.Released == 1 && callback.Released == 1, "A directional binding retained the session or a singleton.");
    }
}
