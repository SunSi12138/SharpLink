namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test, MatrixDataSource]
    public async Task GraceReachesCallsCountedOnAnUnmatchedOutboundPipeline(
        [Matrix(false, true)] bool installed, [Matrix(false, true)] bool cancellable)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = new CancellationTokenSource();
        var ct = guard.Token;
        var pipe = "n5-grace-" + Guid.NewGuid().ToString("N");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var instance = new Counter(2)
        {
            Nested = async (number, token) =>
            {
                if (number == 42) return number;
                using var registration = token.Register(() => cancelled.TrySetResult());
                entered.SetResult();
                await resume.Task.WaitAsync(ct);
                return number;
            }
        };
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("dial", pipe).AllowAnonymous("dial").Build();
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(instance, Expose.On("api"), ct);
        if (installed)
            await client.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.RequestMessages<int>(
                static (_, _) => throw new InvalidOperationException("The scalar call has no input stream."))], outbound: true);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.OpenSessionAsync("dial", ct);
        var proxy = peer.GetProxy<INodeV5Counter>();
        var pending = proxy.Add(1, cancellable ? caller.Token : default).AsTask();
        try
        {
            await entered.Task.WaitAsync(ct);
            var retired = (await client.ReplaceInterceptorsAsync([], outbound: true)).Retirement;
            Check(retired is { RemainingCalls: 1, RemainingStreams: 0, ReferencesReleased: false },
                "The old chain lost a captured call.");
            await CancelChangeObserversAsync(retired, ct);
            Check(!cancelled.Task.IsCompleted && !pending.IsCompleted, "Observer cancellation reached the call.");
            Check(!await retired.DrainAsync(TimeSpan.Zero, ct), "An executing call was reported released.");
            await ExpectAsync<SharpLinkException>(() => pending.WaitAsync(ct),
                error => error.Code == SharpLinkErrorCode.Unavailable);
            await cancelled.Task.WaitAsync(ct);
            await retired.WaitAsync(ct);
            Check(retired.RemainingCalls == 0 && !caller.IsCancellationRequested &&
                await proxy.Add(40, ct) == 42 && peer.IsActive, "Grace expiry escaped the displaced pipeline.");
        }
        finally
        {
            resume.TrySetResult();
            try { await pending.WaitAsync(ct); }
            catch (Exception) when (pending.IsCompleted || ct.IsCancellationRequested) { }
        }
    }
}
