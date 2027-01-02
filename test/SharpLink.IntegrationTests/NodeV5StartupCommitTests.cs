namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task StopDuringStartupDecidesPreparedReplacementAtCommit(bool stopFirst)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        using var runtime = new SharpLinkRuntimeContextBuilder().Build();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<IServerTransportListener>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var node = SharpLinkNode.CreateBuilder().UseRuntimeContext(runtime)
            .Listen("in", async token =>
            {
                entered.SetResult();
                return await pending.Task.WaitAsync(token);
            }).AllowAnonymous("in").Build();
        var start = node.StartAsync(ct);
        await entered.Task.WaitAsync(ct);
        var joined = node.StartAsync(ct);
        var first = new Counter(1);
        var second = new Counter(2);
        await using var service = await node.CreateServiceAsync<INodeV5Counter>(first, Expose.On("in"), ct);
        var original = service.Primary.Values.Single();
        using var resume = new ManualResetEventSlim();
        var ready = new TaskCompletionSource<ServiceGeneration>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Pause the same builder used by ReplaceServiceAsync after it has retained the candidate graph.
        var replace = Task.Run(() => node.Change(service, 1, () =>
        {
            var candidate = node.Single<INodeV5Counter>(second);
            ready.SetResult(candidate.Values.Single());
            resume.Wait(ct);
            return candidate;
        }, ct));
        if (await Task.WhenAny(ready.Task, replace).WaitAsync(ct) == replace) await replace;
        var prepared = await ready.Task.WaitAsync(ct);
        Task dispose;
        try
        {
            Check(node.State == NodeState.Starting && service.Revision == 1 && service.Primary.Values.Single() == original &&
                prepared.Assets.Usage.Services > 0 && !prepared.Drain.Completion.Task.IsCompleted,
                "Preparation published a revision or released the candidate early.");
            if (!stopFirst)
            {
                resume.Set();
                var receipt = await replace.WaitAsync(ct);
                await receipt.Retirement.WaitAsync(ct);
                Check(receipt.Revision == 2 && service.Primary.Values.Single() == prepared &&
                    original.Drain.Completion.Task.IsCompletedSuccessfully, "The committed replacement did not retire its predecessor.");
            }

            await node.StopAsync(TimeSpan.FromSeconds(10), ct);
            dispose = node.DisposeAsync().AsTask();
            foreach (var waiter in new[] { start, joined })
                await ExpectAsync<OperationCanceledException>(() => waiter, _ => !ct.IsCancellationRequested);
            if (stopFirst)
                Check(!dispose.IsCompleted && !node.ProducersDrained.IsCompleted && EndpointLeases(runtime) == 1 &&
                    !prepared.Drain.Completion.Task.IsCompleted, "Disposal outran the unpublished replacement.");
        }
        finally { resume.Set(); }

        if (stopFirst)
            await ExpectAsync<RpcChangeException>(() => replace.WaitAsync(ct), e => e.Code == RpcChangeCode.InvalidState);
        await dispose.WaitAsync(ct);
        Check(service.Revision == (stopFirst ? 2 : 3) && service.Removed == service.LastChange &&
            service.LastChange.Retirement.ReferencesReleased && service.Primary.Count == 0 &&
            prepared.Drain.Completion.Task.IsCompletedSuccessfully && original.Drain.Completion.Task.IsCompletedSuccessfully &&
            prepared.Assets.Usage == default && original.Assets.Usage == default && first.Released == 0 && second.Released == 0 &&
            node.State == NodeState.Stopped && node.Fault == null && EndpointLeases(runtime) == 0,
            "A prepared or published generation survived shutdown or affected the wrong revision.");
    }
}
