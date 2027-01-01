using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments("empty")]
    [Arguments("abandon")]
    [Arguments("cancel")]
    [Arguments("forward")]
    public async Task DeferredNextOutputBelongsToTheOriginalCall(string exit)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = new CancellationTokenSource();
        var ct = guard.Token;
        var pipe = "n5-deferred-" + Guid.NewGuid().ToString("N");
        var counter = new Counter(42);
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(counter, Expose.On("api"), ct);
        // Never advance the call clock. Expiry must not conceal an escaped first pull.
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub")
            .ConfigureRuntime(b => b.UseTimeProvider(new ManualTimeProvider())).Build();
        IAsyncEnumerable<int>? saved = null;
        IAsyncEnumerator<int>? claimed = null;
        await client.ReplaceInterceptorsAsync([
            SharpLinkInterceptorRegistration.Around<int, IAsyncEnumerable<int>>(async (value, _, next) =>
            {
                saved = await next.InvokeAsync(value);
                if (exit == "abandon") claimed = saved.GetAsyncEnumerator(ct);
                return Replacement(saved);
            }),
            SharpLinkInterceptorRegistration.Around<int, IAsyncEnumerable<int>>(
                static (value, _, next) => next.InvokeAsync(value))
        ], outbound: true);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var proxy = (await client.ConnectAsync("hub", ct)).GetProxy<INodeV5Counter>();
        ChangeReceipt change;
        await using (var output = proxy.Count(1, caller.Token).GetAsyncEnumerator())
        {
            var moved = await output.MoveNextAsync().AsTask().WaitAsync(ct);
            Check(exit == "empty" ? !moved : moved && output.Current == -1, "Unexpected replacement output.");
            change = await client.ReplaceInterceptorsAsync([], outbound: true);
            if (exit == "cancel") await caller.CancelAsync();
            if (exit == "forward")
            {
                Check(!change.Retirement.ReferencesReleased, "The active wrapper lost its original pipeline.");
                Check(await output.MoveNextAsync() && output.Current == 42 && !await output.MoveNextAsync(),
                    "A live wrapper could not pull its original stream after replacement.");
            }
        }
        await change.Retirement.WaitAsync(ct);
        Check(saved != null, "The interceptor did not capture next.");
        if (exit != "forward")
        {
            try
            {
                await using var reader = claimed ?? saved!.GetAsyncEnumerator(ct);
                await reader.MoveNextAsync().AsTask().WaitAsync(ct);
            }
            catch (InvalidOperationException) { }
            catch (OperationCanceledException) when (caller.IsCancellationRequested && !ct.IsCancellationRequested) { }
            Check(counter.Produced == 0, "A retained next started an RPC after the original pipeline retired.");
        }
        else Check(counter.Produced == 1, "A nested wrapper started more than one RPC.");

        async IAsyncEnumerable<int> Replacement(IAsyncEnumerable<int> source)
        {
            if (exit == "empty") yield break;
            yield return -1;
            if (exit == "forward")
                await foreach (var item in source) yield return item;
        }
    }

    [Test]
    public async Task DetachedNextReadRetainsThePipelineUntilItExits()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = new CancellationTokenSource();
        var ct = guard.Token;
        using var clock = new PausedSubmissionClock(ct);
        var pipe = "n5-detached-" + Guid.NewGuid().ToString("N");
        var counter = new Counter(42);
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(counter, Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub")
            .ConfigureRuntime(b => b.UseTimeProvider(clock)).Build();
        Task<bool>? detached = null;
        await client.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.Around<int, IAsyncEnumerable<int>>(
            async (value, _, next) =>
            {
                var source = await next.InvokeAsync(value);
                detached = Task.Run(async () =>
                {
                    await using var reader = source.GetAsyncEnumerator();
                    clock.Arm();
                    return await reader.MoveNextAsync();
                });
                await clock.Entered.Task.WaitAsync(ct);
                return Empty();
            })], outbound: true);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var proxy = (await client.ConnectAsync("hub", ct)).GetProxy<INodeV5Counter>();
        ChangeReceipt change;
        try
        {
            await using var output = proxy.Count(1, caller.Token).GetAsyncEnumerator();
            Check(!await output.MoveNextAsync().AsTask().WaitAsync(ct), "The empty replacement returned a value.");
            change = await client.ReplaceInterceptorsAsync([], outbound: true);
            Check(!change.Retirement.ReferencesReleased && change.Retirement.RemainingStreams == 1,
                "A detached read was still choosing a route when its pipeline retired.");
        }
        finally
        {
            await caller.CancelAsync();
            clock.Resume();
        }
        await ExpectAsync<OperationCanceledException>(() => detached!.WaitAsync(ct), _ => !ct.IsCancellationRequested);
        await change.Retirement.WaitAsync(ct);
        Check(counter.Produced == 0, "An abandoned read sent a request after cancellation.");

        static async IAsyncEnumerable<int> Empty() { await Task.Yield(); yield break; }
    }
}
