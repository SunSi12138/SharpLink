namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public async Task CandidateHealthSuspendsOnlyTheAffectedBindingAndOldSamplesCannotPolluteReset()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var pipe = "n5-health-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var registration = await server.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("api"), ct);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var candidate = new Counter(2)
        {
            Nested = (value, _) =>
            {
                if (value == 999) { entered.TrySetResult(); return new(release.Task); }
                if (value < 0) throw new InvalidOperationException("Candidate failed.");
                return ValueTask.FromResult(value);
            }
        };
        var rollout = await registration.StageServiceAsync(candidate, cancellationToken: ct);
        await rollout.UpdateHealthAsync(new(), cancellationToken: ct);
        var changed = await rollout.SetWeightAsync(100, cancellationToken: ct);
        var contract = changed.AffectedContracts.Single();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub").Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var session = await client.OpenSessionAsync("hub", ct);
        var proxy = session.GetProxy<INodeV5Counter>();
        var late = proxy.Add(997, ct).AsTask();
        try
        {
            await entered.Task.WaitAsync(ct);
            var binding = server.Peers.Sessions.Single().SessionId;
            await rollout.UpdateHealthAsync(new(), cancellationToken: ct);
            release.TrySetResult(999);
            Check(await late == 999 && rollout.GetHealth(binding, contract).Completed == 0, "Late attempt contaminated a reset.");
            var fresh = (await client.OpenSessionAsync("hub", ct)).GetProxy<INodeV5Counter>();
            Check(await fresh.Add(40, ct) == 42, "Second session missed the candidate.");
            for (var i = 0; i < 5; i++)
                await ExpectAsync<SharpLinkException>(() => proxy.Add(-10, ct).AsTask(), e => e.Code == SharpLinkErrorCode.RemoteError);
            for (var i = 0; i < 15; i++) Check(await proxy.Add(40, ct) == 42, "Suspended the candidate too early.");
            Check(rollout.GetHealth(binding, contract) == new RpcRolloutHealth(20, 5, true), "Threshold did not trip at 25%.");
            Check(await proxy.Add(40, ct) == 41, "New binding ignored the health decision.");
            Check(await fresh.Add(40, ct) == 42, "Local suspension affected an independent session.");
        }
        finally { release.TrySetResult(999); }
    }
}
