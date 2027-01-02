namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments("inbound")]
    [Arguments("outbound")]
    [Arguments("cancel")]
    [Arguments("stop")]
    public async Task InterceptorReplacementChecksTheRevisionAndLifecycleAfterEnumeration(string concurrent)
        => await CheckInterceptorReplacementAsync(concurrent, outbound: false);

    [Test]
    [Arguments("inbound")]
    [Arguments("outbound")]
    [Arguments("cancel")]
    [Arguments("stop")]
    public async Task OutboundInterceptorReplacementChecksTheRevisionAndLifecycleAfterEnumeration(string concurrent)
        => await CheckInterceptorReplacementAsync(concurrent, outbound: true);

    private static async Task CheckInterceptorReplacementAsync(string concurrent, bool outbound)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var pipe = "n5-chain-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("dial", pipe).AllowAnonymous("dial").Build();
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("api"), ct);
        var owner = outbound ? client : server;
        var original = await owner.ReplaceInterceptorsAsync([
            SharpLinkInterceptorRegistration.Response<int>((value, _) => value + 1),
            SharpLinkInterceptorRegistration.ResponseMessages<int>((value, _) => value * 2)
        ], outbound: outbound, cancellationToken: ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var proxy = (await client.OpenSessionAsync("dial", ct)).GetProxy<INodeV5Counter>();
        Check(await proxy.Add(10, ct) == 12, "The initial chain did not run.");

        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async IAsyncEnumerable<int> Input([EnumeratorCancellation] CancellationToken token = default)
        {
            yield return 10;
            await second.Task.WaitAsync(token);
            yield return 20;
        }

        var replacingCapturedChain = concurrent == (outbound ? "outbound" : "inbound");
        await using var stream = replacingCapturedChain ? proxy.Map(Input(ct), ct).GetAsyncEnumerator(ct) : null;
        if (stream != null)
            Check(await stream.MoveNextAsync() && stream.Current == 22, "The stream did not capture its chain.");

        var enumerating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        IEnumerable<SharpLinkInterceptorRegistration> Delayed()
        {
            yield return SharpLinkInterceptorRegistration.Response<int>((value, _) => value + 100);
            enumerating.SetResult();
            release.Wait(ct);
        }

        using var observer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pending = Task.Run(() => owner.TryReplaceInterceptorsAsync(Delayed(), outbound: outbound,
            cancellationToken: observer.Token).AsTask(), ct);
        await enumerating.Task.WaitAsync(ct);
        ChangeReceipt? winner = null;
        try
        {
            if (concurrent == "cancel") await observer.CancelAsync();
            else if (concurrent == "stop") await owner.StopAsync(TimeSpan.FromSeconds(5), ct);
            else
            {
                // Inbound and outbound edits share a revision. An application
                // iterator paused outside the gate cannot prevent the other edit.
                using var writer = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var next = await owner.TryReplaceInterceptorsAsync(
                    [SharpLinkInterceptorRegistration.Response<int>((value, _) => value + 31)],
                    outbound: concurrent == "outbound", expectedRevision: original.Revision, cancellationToken: writer.Token);
                winner = next.Value ?? throw new InvalidOperationException("The concurrent update was rejected.");
                await writer.CancelAsync();
                Check(ReferenceEquals(owner.TryGetChange(winner.OperationId).Value, winner) &&
                    winner.Revision == original.Revision + 1, "Cancelling after commit lost the winning receipt.");
            }
        }
        finally { release.Set(); }

        if (concurrent == "cancel")
            await ExpectAsync<OperationCanceledException>(() => pending.WaitAsync(ct), e => e.CancellationToken == observer.Token);
        else
        {
            var refused = await pending.WaitAsync(ct);
            Check(!refused.Succeeded && refused.Value == null &&
                refused.Code == (concurrent == "stop" ? RpcChangeCode.InvalidState : RpcChangeCode.Conflict),
                "A stale replacement did not report the commit barrier.");
        }

        Check(owner.InterceptorRevisionStamp == (winner ?? original).RevisionStamp &&
            ReferenceEquals(owner.GetChange(original.OperationId), original), "A rejected chain changed the revision or history.");
        if (concurrent == "stop") return;
        Check(await proxy.Add(10, ct) == (stream == null ? 12 : 42), "A new call ran the wrong interceptor chain.");
        if (stream == null)
        {
            if (winner != null) await winner.Retirement.WaitAsync(ct);
            return;
        }
        Check(!winner!.Retirement.ReferencesReleased, "The old chain drained before its stream.");
        second.SetResult();
        Check(await stream.MoveNextAsync() && stream.Current == 42 && !await stream.MoveNextAsync(),
            "A live stream changed chains at publication.");
        await winner.Retirement.WaitAsync(ct);
    }
}
