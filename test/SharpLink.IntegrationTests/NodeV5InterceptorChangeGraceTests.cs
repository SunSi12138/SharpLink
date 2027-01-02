using System.Diagnostics.Metrics;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test, NotInParallel]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task InterceptorGraceCancelsOnlyTheDisplacedDirectionAndJoinsItsCallbacks(bool outbound, bool stream)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var caller = new CancellationTokenSource();
        using var releaseCallback = new ManualResetEventSlim();
        var ct = guard.Token;
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var signalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbacks = 0;
        var clock = new ManualTimeProvider();
        var limit = TimeSpan.FromSeconds(43);
        var accepted = new TaskCompletionSource<PeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pipe = "n5-chain-grace-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api")
            .ConfigureRuntime(b => b.UseTimeProvider(clock))
            .OnPeerConnected(peer => { accepted.TrySetResult(peer); return default; }).Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("dial", pipe).AllowAnonymous("dial")
            .ConfigureRuntime(b => b.UseTimeProvider(clock)).UseLimits(new() { CallTimeout = limit }).Build();
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(new Counter(0), Expose.On("api"), ct);
        await using var reverse = await client.CreateServiceAsync<INodeV5Counter>(new Counter(0), Expose.On("dial"), ct);
        var node = outbound ? client : server;

        async ValueTask<T> Hold<T>(int value, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<int, T> next)
        {
            var token = context.CancellationToken;
            // Leave the registration owned by the token. Disposing it here
            // would itself join the callback and conceal an early release.
            token.Register(() =>
            {
                signalled.TrySetResult();
                releaseCallback.Wait(ct);
                Interlocked.Increment(ref callbacks);
            });
            entered.TrySetResult(token);
            try
            {
                await resume.Task;
                token.ThrowIfCancellationRequested();
                return await next.InvokeAsync(value);
            }
            finally { exited.TrySetResult(); }
        }

        await node.ReplaceInterceptorsAsync(new InterceptorOffer(node, 10).Stages(), !outbound);
        await node.ReplaceInterceptorsAsync([
            SharpLinkInterceptorRegistration.Around<int, int>(Hold<int>),
            SharpLinkInterceptorRegistration.Around<int, IAsyncEnumerable<int>>(Hold<IAsyncEnumerable<int>>)
        ], outbound);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var forward = (await client.OpenSessionAsync("dial", ct)).GetProxy<INodeV5Counter>();
        var backward = (await accepted.Task.WaitAsync(ct)).GetProxy<INodeV5Counter>();
        long overdue = 0;
        using var meter = new MeterListener();
        meter.InstrumentPublished = static (instrument, owner) =>
        {
            if (instrument.Meter.Name == "SharpLink" && instrument.Name == "rpc.retirement.grace_exceeded")
                owner.EnableMeasurementEvents(instrument);
        };
        meter.SetMeasurementEventCallback<long>((_, count, _, _) => Interlocked.Add(ref overdue, count));
        meter.Start();
        await using var reader = stream ? forward.Count(2, caller.Token).GetAsyncEnumerator(caller.Token) : null;
        Task call = reader == null ? forward.Add(3, caller.Token).AsTask() : reader.MoveNextAsync().AsTask();
        Retirement retired;
        try
        {
            var token = await entered.Task.WaitAsync(ct);
            retired = (await node.ReplaceInterceptorsAsync(new InterceptorOffer(node, 100).Stages(), outbound)).Retirement;
            await CancelChangeObserversAsync(retired, ct);
            Check(!token.IsCancellationRequested && !call.IsCompleted && overdue == 0, "An observer cancelled the call.");
            if (stream)
            {
                var grace = TimeSpan.FromSeconds(2);
                var drain = retired.DrainAsync(grace, ct);
                Check(clock.HasActiveTimerAt(grace.Ticks), "The pipeline ignored its node clock.");
                clock.Advance(grace - TimeSpan.FromTicks(1));
                Check(!drain.IsCompleted && !token.IsCancellationRequested, "The grace period ended early.");
                clock.Advance(TimeSpan.FromTicks(1));
                Check(!await drain.WaitAsync(ct), "A held interceptor was reported released.");
            }
            Check(!await retired.DrainAsync(TimeSpan.Zero, ct) && !await retired.DrainAsync(TimeSpan.Zero, ct) &&
                token.IsCancellationRequested && !caller.IsCancellationRequested && Interlocked.Read(ref overdue) == 1,
                "Expiry did not signal exactly the retired call and report one overdue event.");
            await signalled.Task.WaitAsync(ct);
            Check(retired.RemainingCalls == 1 && retired.RemainingStreams == (stream ? 1 : 0) &&
                !retired.WhenReleased.IsCompleted, "Cancellation released a running interceptor.");
            Check(await forward.Add(3, ct) == 103 && await backward.Add(4, ct) == 14,
                "Expiry affected the replacement or the opposite direction.");
            resume.SetResult();
            await exited.Task.WaitAsync(ct);
            await ExpectAsync<SharpLinkException>(() => call.WaitAsync(ct), error =>
                error.Code == (outbound ? SharpLinkErrorCode.Unavailable : SharpLinkErrorCode.Cancelled));
            while (outbound ? clock.HasActiveTimerAt(limit.Ticks) : server.AdmissionSnapshot.Active != 0)
                await Task.Delay(1, ct);
            Check(!retired.WhenReleased.IsCompleted && callbacks == 0, "A live callback lost its pipeline.");
        }
        finally
        {
            resume.TrySetResult();
            releaseCallback.Set();
            if (!call.IsCompleted) await CancelFailedInterceptorCallAsync(call, caller, ct);
        }
        await retired.WaitAsync(ct);
        Check(callbacks == 1 && retired.ReferencesReleased && retired.RemainingCalls == 0 &&
            retired.RemainingStreams == 0 && await retired.DrainAsync(TimeSpan.Zero, ct),
            "Pipeline reclamation did not join the callback exactly once.");
    }

    [Test]
    public async Task OutboundInterceptorGraceIncludesACapturedCallStillCreatingItsTimer()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var clock = new InboundClock();
        var entered = 0;
        var pipe = "n5-chain-late-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("dial", pipe).AllowAnonymous("dial")
            .ConfigureRuntime(b => b.UseTimeProvider(clock)).Build();
        await client.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.Around<int, int>((value, _, _) =>
        {
            Interlocked.Increment(ref entered);
            return new(value);
        })], outbound: true);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var proxy = (await client.OpenSessionAsync("dial", ct)).GetProxy<INodeV5Counter>();
        Retirement? retired = null;
        Task<bool>? drain = null;
        clock.OnTimer = () =>
        {
            Check(!NodeChangeGate(client).IsHeldByCurrentThread, "The node locked the timer factory.");
            retired = client.ReplaceInterceptorsAsync([], outbound: true).GetAwaiter().GetResult().Retirement;
            Check(retired.RemainingCalls == 1, "The timer did not belong to the captured call.");
            drain = retired.DrainAsync(TimeSpan.Zero, ct);
        };
        await ExpectAsync<SharpLinkException>(() => proxy.Add(3, ct).AsTask().WaitAsync(ct),
            error => error.Code == SharpLinkErrorCode.Unavailable);
        Check(drain != null && !await drain.WaitAsync(ct), "The timer factory missed the retirement.");
        await retired!.WaitAsync(ct);
        Check(entered == 0 && retired.RemainingCalls == 0, "A late budget entered the retired chain.");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InterceptorGraceCountsAnUploadOnceUntilItsLastOwnerReturns(bool duplex)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var caller = new CancellationTokenSource();
        using var resume = new ManualResetEventSlim();
        var ct = guard.Token;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new MessageSourceProbe(step =>
        {
            if (step != "move") return;
            entered.TrySetResult();
            resume.Wait(ct);
        }, throwOnDispose: false);
        var pipe = "n5-chain-upload-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(new Counter(0), Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("dial", pipe).AllowAnonymous("dial").Build();
        await client.ReplaceInterceptorsAsync([
            SharpLinkInterceptorRegistration.RequestMessages<int>(static (item, _) => item + 1)
        ], outbound: true);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var proxy = (await client.OpenSessionAsync("dial", ct)).GetProxy<INodeV5Counter>();
        await using var reader = duplex ? proxy.Map(source, caller.Token).GetAsyncEnumerator(caller.Token) : null;
        Task call = reader == null ? proxy.Sum(source, new Counter(0).Count(0, ct), caller.Token).AsTask()
            : reader.MoveNextAsync().AsTask();
        ChangeReceipt receipt;
        try
        {
            await entered.Task.WaitAsync(ct);
            using var registration = source.Token.Register(() => cancelled.TrySetResult());
            receipt = await client.ReplaceInterceptorsAsync([], outbound: true);
            CheckInterceptorStream(receipt);
            Check(!await receipt.Retirement.DrainAsync(TimeSpan.Zero, ct), "Grace released a blocked upload.");
            await ExpectAsync<SharpLinkException>(() => call.WaitAsync(ct), e => e.Code == SharpLinkErrorCode.Unavailable);
            await cancelled.Task.WaitAsync(ct);
            CheckInterceptorStream(receipt);
            Check(!caller.IsCancellationRequested && source.Disposals == 0, "Cancellation escaped the old pipeline.");
        }
        finally
        {
            resume.Set();
            if (!call.IsCompleted) await CancelFailedInterceptorCallAsync(call, caller, ct);
        }
        await receipt.Retirement.WaitAsync(ct);
        CheckSingleRelease(receipt);
        Check(source.Disposals == 1 && source.Reads == 0, "A late upload read Current or skipped disposal.");
    }

    // Only on an earlier assertion failure. A stream reader cannot be
    // disposed while MoveNext is pending, which would mask that assertion.
    private static async Task CancelFailedInterceptorCallAsync(Task call, CancellationTokenSource caller, CancellationToken ct)
    {
        await caller.CancelAsync();
        await call.WaitAsync(ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
}
