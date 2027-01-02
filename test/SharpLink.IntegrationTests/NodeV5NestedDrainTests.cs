namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public async Task SimultaneousStopDrainsANestedCallbackWithOnePermitPerNode()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var pipe = "n5-nested-drain-" + Guid.NewGuid().ToString("N");
        var accepted = new TaskCompletionSource<PeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe)
            .AllowAnonymous("api").UseLimits(new() { MaxCalls = 1 })
            .OnPeerConnected(peer => { accepted.TrySetResult(peer); return default; }).Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe)
            .AllowAnonymous("hub").UseLimits(new() { MaxCalls = 1 }).Build();
        var outer = new Counter(10);
        var inner = new Counter(20)
        {
            Nested = async (value, token) =>
            {
                entered.TrySetResult();
                await resume.Task.WaitAsync(token);
                return value;
            }
        };
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(outer, Expose.On("api"), ct);
        await using var callback = await client.CreateServiceAsync<INodeV5Counter>(inner, Expose.On("hub"), ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var forward = await client.OpenSessionAsync("hub", ct);
        var reverse = await accepted.Task.WaitAsync(ct);
        var request = forward.GetProxy<INodeV5Counter>();
        var reply = reverse.GetProxy<INodeV5Counter>();
        outer.Nested = async (value, token) => 1 + await reply.Add(value, token);

        var call = request.Add(11, ct).AsTask();
        Task stopServer, stopClient;
        try
        {
            if (await Task.WhenAny(entered.Task, call).WaitAsync(ct) == call)
                throw new InvalidOperationException($"Outer call returned {await call} without waiting for its callback.");
            Check(server.Peers.Sessions.Single() == reverse && client.Peers.Sessions.Single() == forward,
                "The nested calls did not share one session.");

            // Neither stop may finish before the callback and then its caller can reply.
            var grace = TimeSpan.FromSeconds(10);
            stopServer = server.StopAsync(grace, ct);
            stopClient = client.StopAsync(grace, ct);
            while (forward.State == PeerSessionState.Active || reverse.State == PeerSessionState.Active)
                await Task.Delay(1, ct);
            Check(forward.State == PeerSessionState.Draining && reverse.State == PeerSessionState.Draining &&
                server.Peers.Sessions.Count == 0 && client.Peers.Sessions.Count == 0 &&
                !stopServer.IsCompleted && !stopClient.IsCompleted && !call.IsCompleted &&
                server.AdmissionSnapshot is { Active: 1, Queued: 0 } &&
                client.AdmissionSnapshot is { Active: 1, Queued: 0 },
                "The drains dropped an admitted call or left a draining session selectable.");
        }
        finally { resume.TrySetResult(); }

        Check(await call.WaitAsync(ct) == 42, "The nested reply did not reach its caller during drain.");
        await Task.WhenAll(stopServer, stopClient, forward.Completion, reverse.Completion).WaitAsync(ct);
        Check(forward.State == PeerSessionState.Closed && reverse.State == PeerSessionState.Closed &&
            server.AdmissionSnapshot == default && client.AdmissionSnapshot == default &&
            server.RegisteredSessionCount == 0 && client.RegisteredSessionCount == 0,
            "A stopped node retained the session or a business permit.");
    }
}
