using System.Runtime.CompilerServices;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StopGraceInterruptsAnOutboundReplacementWithoutAWireCall(bool stream)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = new CancellationTokenSource();
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async ValueTask<int> WaitForStop(CancellationToken token)
        {
            entered.TrySetResult(token);
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { exited.TrySetResult(); }
            return 1;
        }

        async IAsyncEnumerable<int> Replaced([EnumeratorCancellation] CancellationToken token = default)
        {
            yield return await WaitForStop(token);
        }

        var pipe = "n5-stop-replacement-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub")
            .ConfigureRuntime(b => b.UseTimeProvider(clock)).UseLimits(new() { CallTimeout = TimeSpan.FromMinutes(1) }).Build();
        await client.ReplaceInterceptorsAsync([
            SharpLinkInterceptorRegistration.Around<int, int>((_, context, _) => WaitForStop(context.CancellationToken)),
            SharpLinkInterceptorRegistration.Around<int, IAsyncEnumerable<int>>((_, _, _) => ValueTask.FromResult(Replaced()))
        ], outbound: true);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var proxy = (await client.ConnectAsync("hub", ct)).GetProxy<INodeV5Counter>();
        using var samples = new FailureSamples();
        await using var reader = stream ? proxy.Count(2, caller.Token).GetAsyncEnumerator(caller.Token) : null;
        Task call = reader == null ? proxy.Add(1, caller.Token).AsTask() : reader.MoveNextAsync().AsTask();
        try
        {
            var stage = await entered.Task.WaitAsync(ct);
            var removed = await client.ReplaceInterceptorsAsync([], outbound: true);
            var grace = TimeSpan.FromSeconds(1);
            var stop = client.StopAsync(grace, ct);
            while (!clock.HasActiveTimerAt(grace.Ticks)) await Task.Delay(1, ct);
            clock.Advance(grace - TimeSpan.FromTicks(1));
            Check(!call.IsCompleted && !stage.IsCancellationRequested && !removed.Retirement.ReferencesReleased,
                "Retirement or draining stopped a replacement before the end of the grace period.");
            clock.Advance(TimeSpan.FromTicks(1));
            await stop.WaitAsync(ct);
            await ExpectAsync<SharpLinkException>(() => call.WaitAsync(ct), error => error.Code == SharpLinkErrorCode.Unavailable);
            await exited.Task.WaitAsync(ct);
            await removed.Retirement.WaitAsync(ct);
            Check(stage.IsCancellationRequested && !caller.IsCancellationRequested && samples.Attempts.Length == 0,
                "Stopping the old pipeline cancelled the caller or started a wire attempt.");
            CheckFailureEvent(samples.Calls.Single(), SharpLinkErrorCode.Unavailable, "Interceptor", "framework", false, 0, 0, false);
            await client.DisposeAsync().AsTask().WaitAsync(ct);
        }
        finally { await caller.CancelAsync(); }
    }
}
