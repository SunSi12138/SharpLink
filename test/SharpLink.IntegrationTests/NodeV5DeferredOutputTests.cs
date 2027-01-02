using System.IO.Pipelines;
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
    public Task DetachedNextReadRetainsThePipelineUntilItExits()
        => VerifyDetachedReadBeforeSubmissionAsync(dispose: false);

    [Test]
    public Task DisposingReplacementWithdrawsDetachedNextBeforeSubmission()
        => VerifyDetachedReadBeforeSubmissionAsync(dispose: true);

    private static async Task VerifyDetachedReadBeforeSubmissionAsync(bool dispose)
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
                return Replacement();
            })], outbound: true);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var proxy = (await client.ConnectAsync("hub", ct)).GetProxy<INodeV5Counter>();
        ChangeReceipt change;
        try
        {
            await using var output = proxy.Count(1, caller.Token).GetAsyncEnumerator();
            Check(await output.MoveNextAsync().AsTask().WaitAsync(ct) == dispose, "Unexpected replacement output.");
            if (dispose) await output.DisposeAsync().AsTask().WaitAsync(ct);
            change = await client.ReplaceInterceptorsAsync([], outbound: true);
            Check(!change.Retirement.ReferencesReleased && change.Retirement.RemainingStreams == 1,
                "A detached read was still choosing a route when its pipeline retired.");
        }
        finally { clock.Resume(); }
        await ExpectAsync<OperationCanceledException>(() => detached!.WaitAsync(ct), e =>
            e.CancellationToken.IsCancellationRequested && !ct.IsCancellationRequested && !caller.IsCancellationRequested);
        await change.Retirement.WaitAsync(ct);
        Check(counter.Produced == 0 && change.Retirement.RemainingStreams == 0,
            "A detached read submitted after the replacement ended or retained the pipeline.");

        async IAsyncEnumerable<int> Replacement() { await Task.Yield(); if (dispose) yield return -1; }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task EndingReplacementCancelsAlreadySubmittedNext(bool dispose)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var incoming = new Pipe();
        var outgoing = new Pipe();
        await using var remote = new DrainPipe(outgoing, incoming);
        await using var node = SharpLinkNode.CreateBuilder()
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing))).AllowAnonymous("wire")
            .ConfigureRuntime(b => b.UseTimeProvider(new ManualTimeProvider())).Build();
        var submitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool>? detached = null;
        await node.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.Around<int, IAsyncEnumerable<int>>(
            async (value, _, next) =>
            {
                var source = await next.InvokeAsync(value);
                detached = ReadAsync(source);
                await submitted.Task.WaitAsync(ct);
                return Replacement();
            })], outbound: true);
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var proxy = peer.GetProxy<INodeV5Counter>();
        await using var output = proxy.Count(1, ct).GetAsyncEnumerator();
        var first = output.MoveNextAsync().AsTask();
        try
        {
            await wire.GrantAsync(0, 1, node.ResolveContract(typeof(INodeV5Counter)).Contract, 0x1000001);
            await wire.ReadAsync(4, 0, 1);
            (await wire.ReadAsync(9, 0, 1)).End([0, 0]);
            Check(!first.IsCompleted && peer.ReservedStreamBytes > 0, "Expected a submitted reader with credit.");
        }
        finally { submitted.TrySetResult(); }
        Check(await first.WaitAsync(ct) == dispose, "Unexpected replacement output.");
        if (dispose) await output.DisposeAsync().AsTask().WaitAsync(ct);
        await ExpectAsync<OperationCanceledException>(() => detached!.WaitAsync(ct),
            e => e.CancellationToken.IsCancellationRequested && !ct.IsCancellationRequested);
        (await wire.ReadAsync(6, 0, 1)).End([]);
        var change = await node.ReplaceInterceptorsAsync([], outbound: true);
        await change.Retirement.WaitAsync(ct);
        Check(peer.ReservedStreamBytes == 0 && peer.IsActive, "Abandonment leaked credit or closed the session.");
        var nextCall = proxy.Add(41, ct).AsTask();
        await wire.ReadAsync(4, 0, 2);
        await wire.WriteAsync(5, 0, 2, [.. new byte[8], .. I32(42)]);
        Check(await nextCall.WaitAsync(ct) == 42, "Cancelling a detached next damaged the next call.");

        static async Task<bool> ReadAsync(IAsyncEnumerable<int> source)
        {
            await using var reader = source.GetAsyncEnumerator();
            return await reader.MoveNextAsync();
        }

        async IAsyncEnumerable<int> Replacement() { await Task.Yield(); if (dispose) yield return -1; }
    }
}
