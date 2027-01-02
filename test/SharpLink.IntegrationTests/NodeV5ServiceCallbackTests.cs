namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments(RpcLifetime.Call)]
    [Arguments(RpcLifetime.Session)]
    [Arguments(RpcLifetime.Singleton)]
    public async Task RetiredServiceKeepsItsRunningCancellationCallbackAfterReturningAdmission(RpcLifetime lifetime)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasedDuringCallback = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = new Counter(1);
        old.Nested = async (value, token) =>
        {
            // Leave the registration with the call token. Disposing it inside
            // the handler would itself wait for the callback before returning.
            token.Register(() =>
            {
                cancelling.TrySetResult();
                release.Wait(ct);
                releasedDuringCallback.TrySetResult(Volatile.Read(ref old.Released));
            });
            entered.TrySetResult();
            await cancelling.Task.WaitAsync(ct);
            token.ThrowIfCancellationRequested();
            return value;
        };

        var pipe = "n5-callback-retire-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await server.UpdateAdmissionAsync(new(1, 1, 1, 1), cancellationToken: ct);
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(_ => old, lifetime, Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub").Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.OpenSessionAsync("hub", ct);
        var pending = peer.GetProxy<INodeV5Counter>().Add(40, ct).AsTask();
        Retirement retired;
        Task disposing;
        try
        {
            await entered.Task.WaitAsync(ct);
            retired = (await service.ReplaceServiceAsync(new Counter(2), cancellationToken: ct)).Retirement;
            Check(!await retired.DrainAsync(TimeSpan.Zero, ct), "Grace expiry released a live handler.");
            await ExpectAsync<SharpLinkException>(() => pending.WaitAsync(ct), e => e.Code == SharpLinkErrorCode.Cancelled);
            while (server.AdmissionSnapshot.Active != 0) await Task.Delay(1, ct);
            Check(retired.RemainingCalls == 1 && !retired.WhenReleased.IsCompleted && old.Released == 0,
                "Returning admission released the instance under its running callback.");
            var next = await client.OpenSessionAsync("hub", ct);
            Check(await next.GetProxy<INodeV5Counter>().Add(40, ct) == 42, "The callback held the only permit.");
            await server.StopAsync(TimeSpan.Zero, ct);
            disposing = server.DisposeAsync().AsTask();
            Check(!retired.WhenReleased.IsCompleted && old.Released == 0 && !disposing.IsCompleted,
                "Shutdown detached from a live service.");
        }
        finally { release.Set(); }

        await retired.WaitAsync(ct);
        await disposing.WaitAsync(ct);
        Check(await releasedDuringCallback.Task.WaitAsync(ct) == 0 && retired.RemainingCalls == 0 &&
            retired.ReferencesReleased && old.Released == 1, "The instance must be disposed once after the callback.");
    }
}
